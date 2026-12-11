using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.EntityFrameworkCore;
using OpenLethe.Data;
using OpenLethe.Plugins;
using OpenLethe.Server;
using OpenLethe.Server.Admin;
using OpenLethe.Server.Auth;
using OpenLethe.Server.Defaults;
using OpenLethe.Server.Extraction;
using OpenLethe.Server.Handlers;
using OpenLethe.Server.Locale;
using OpenLethe.Server.Login;

// Single-player, loopback-only server. No .env, no cloud config, no accounts to sign into:
// every path it needs is either a default under the content root or an optional environment
// variable (see LocalPaths). Startup must succeed with nothing set.

var earlyLog = (string message) => Console.WriteLine(message);

var builder = WebApplication.CreateBuilder(args);

// Rust: RequestBodyLimitLayer::new(2 * 1024 * 1024). Kestrel's own default is 30MB, which is a
// lot of memory to hand a caller: configurable so a large /custom/upload can be allowed.
var maxBodyBytes = builder.Configuration.GetValue("MAX_REQUEST_BODY_BYTES", 2 * 1024 * 1024);
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = maxBodyBytes);

// --- bind address -------------------------------------------------------------------------
// The framework starts this process with ASPNETCORE_URLS=http://127.0.0.1:<port>. Anything
// that is not a loopback host is refused unless the operator opted in, because this server has
// no authentication at all: exposing it to a network would expose the account editor too.
var allowNonLoopback = builder.Configuration.GetValue("AllowNonLoopback", false);
var urls = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
if (string.IsNullOrWhiteSpace(urls)) urls = builder.Configuration["urls"];
if (string.IsNullOrWhiteSpace(urls))
    urls = $"http://127.0.0.1:{builder.Configuration.GetValue("Port", 8080)}";

if (NonLoopbackAddress(urls) is { } offending && !allowNonLoopback)
{
    Console.Error.WriteLine(
        $"OpenLethe: refusing to start: requested binding '{offending}' is not loopback " +
        $"(URLs: {urls}). This server has no authentication and is meant for one local player. " +
        "Set AllowNonLoopback=true to override.");
    return 2;
}
builder.WebHost.UseUrls(urls);

// --- paths and database -------------------------------------------------------------------
var paths = LocalPaths.Resolve(builder.Configuration, builder.Environment);
builder.Services.AddSingleton(paths);

// Progress channel for the launcher's dashboard window (see StartupProgress): the window can
// only show one sentence per state, and the slowest part of startup happens before Kestrel
// binds, i.e. while /health cannot answer yet.
StartupProgress.Initialize(paths.StartupProgressPath);

var dbDirectory = Path.GetDirectoryName(paths.DbPath);
if (!string.IsNullOrEmpty(dbDirectory)) Directory.CreateDirectory(dbDirectory);

builder.Services.AddDbContextPool<AppDbContext>(o =>
    // Default Timeout = busy_timeout: writers queue instead of failing with SQLITE_BUSY.
    o.UseSqlite($"Data Source={paths.DbPath};Default Timeout=30;Pooling=True"));
builder.Services.AddScoped<AccountStore>();

// Rust: TimeoutLayer::new(Duration::from_secs(15)). Seconds rather than a TimeSpan so it can
// be turned down in tests, which is the only way to prove it fires.
var requestTimeout = TimeSpan.FromSeconds(
    builder.Configuration.GetValue("REQUEST_TIMEOUT_SECONDS", 15.0));
builder.Services.AddRequestTimeouts(o => o.DefaultPolicy = new RequestTimeoutPolicy
{
    Timeout = requestTimeout,
    TimeoutStatusCode = StatusCodes.Status504GatewayTimeout,
});

// --- identity -----------------------------------------------------------------------------
// One fixed local account; /auth/* keeps the shapes the client plugin calls. The secret only
// signs tokens nobody verifies, so a generated one per process is enough.
var jwtSecret = builder.Configuration["Auth:JwtSecret"]
    ?? Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
builder.Services.AddSingleton(new JwtService(jwtSecret));
builder.Services.AddSingleton(LocalUser.FromConfiguration(builder.Configuration));

// Session handoff slots, the MD catalog cache and the locale job store: all short-lived and
// per-process, which is what Rust's ExpiringMap was too.
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient();

// --- static data --------------------------------------------------------------------------
// Shipping the game's tables is not an option: they come from the player's own installation.
builder.Services.AddSingleton<IStaticDataExtractor>(StaticDataExtractors.Create());

// Decodes the save editor's artwork ahead of the first visit (see ArtPrewarm). Delayed and
// cancellable, so a server that starts does not become a server that spends a minute at 100% CPU.
builder.Services.AddHostedService<ArtPrewarm>();

// Fetches the catalog hash and the two patch manifests before the client asks for them (see
// AssetPrefetch). Each of those used to cost a CDN round trip on the "Starting Game" page; the
// game's first request comes ~90 s after the server is up, so this has a whole launch to spare.
builder.Services.AddHostedService<AssetPrefetch>();

// --- DLL plugins --------------------------------------------------------------------------
// Loaded BEFORE Build() so a plugin can register services; endpoints are mapped after Build().
var plugins = PluginLoader.Load(
    builder.Services, builder.Configuration, builder.Environment.ContentRootPath, earlyLog);
builder.Services.AddSingleton(plugins);

var app = builder.Build();

// Migrate on startup, always: SQLite is a local file, so there is no server to wait for. A
// failure is logged rather than fatal - /health must still answer, since the framework polls it
// to decide whether the launch worked, and a crash loop is worse than an empty database.
try
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.Migrate();

    // WAL is persistent in the database file: concurrent readers while one writer commits.
    var connection = db.Database.GetDbConnection();
    connection.Open();
    using (var pragma = connection.CreateCommand())
    {
        pragma.CommandText = "PRAGMA journal_mode=WAL;";
        pragma.ExecuteScalar();
    }
    connection.Close();

    // Guarantees every handler has an account to resolve, even before the first /auth call.
    var local = app.Services.GetRequiredService<LocalUser>();
    var store = scope.ServiceProvider.GetRequiredService<AccountStore>();
    var account = await store.GetOrCreateLocalAsync(local.Id);
    app.Logger.LogInformation("Local account: '{Name}' (ingame id {IngameId})",
        account?.Username, account?.IngameId);

    // Re-apply the rows the player locked in the account editor (the dashboard's 锁定 flag).
    // An uninitialized column - a fresh account, or a save from before locks existed - is
    // seeded with the shipped amounts and locked, which is also how a save that lost those
    // rows (anything that rewrote ItemList wholesale) repairs itself. Never fatal: /health
    // must still answer so the launcher can tell a broken pass from a broken launch.
    if (account is not null)
    {
        var uninitialized = account.ItemLocks is null;
        var locks = ItemLocks.Apply(account);
        if (locks.Warning is not null)
        {
            app.Logger.LogWarning("Item locks: {Warning}; left the account alone", locks.Warning);
        }
        else
        {
            if (locks.Changed)
            {
                account.UpdatedAt = DateTime.UtcNow;
                await store.SaveAsync();
            }

            app.Logger.LogInformation(
                "Item locks: {Count} locked ({Source}), restored: {Restored}",
                locks.Count,
                uninitialized ? "seeded the shipped defaults" : "from the account",
                locks.Summary.Length == 0 ? "nothing" : locks.Summary);
        }
    }
}
catch (Exception e)
{
    app.Logger.LogError(e, "Database startup failed at {DbPath}; /health will still answer, " +
        "but game routes will fail until it is fixed.", paths.DbPath);
}

// Static data: point the reader at the local directory, extracting from the Unity cache when
// it is empty. Never fatal - a missing checkout is logged with instructions and the server runs.
//
// The slow part of this call (rewriting every table after a game patch, 20-40 s and more with
// the game competing for the disk) happens BEFORE app.RunAsync(), i.e. while /health cannot
// answer yet. The bootstrap reports that phase itself (StartupProgress) - unconditionally
// labelling the whole call would make every single launch claim it was unpacking something,
// because the cheap part of it (scan, sync) runs every time.
StaticDataBootstrap.EnsureAvailable(
    paths, app.Services.GetRequiredService<IStaticDataExtractor>(), app.Logger);

// Must precede routing: collapses "//api//Foo" so it matches "/api/Foo".
app.UsePathSanitizer();

// Loopback-only guard on the account editor. It is a plain path + connection check, so it can run
// before routing - and it must, because the dashboard's static assets are served ahead of endpoint
// selection (see below) and AllowNonLoopback must not be able to fetch them.
app.UseLocalAdminOnly();

// The save-editor front end (wwwroot/dashboard). Ahead of UseRouting on purpose: once routing has
// picked the /dashboard/{*rest} fallback endpoint, the static-file middleware declines to serve
// and every asset request would be answered by the fallback instead.
app.UseDashboardAssets();

// WebApplication implicitly runs routing as the very first pipeline step unless UseRouting is
// called explicitly - without this, endpoint matching happens against the ORIGINAL (unsanitized)
// path before UsePathSanitizer ever runs, regardless of the source-order of app.Use() calls
// relative to Map* calls.
app.UseRouting();

app.UseRequestTimeouts();

// Identity (never rejects). It has to sit AFTER UseRouting: it only reads the request body's
// userAuth envelope when an endpoint was matched, so moving it in front of routing silently
// resolves every request to the local account.
app.UseLocalUser();

// A fresh MdCatalog slot per request, which HandlerContext.ResolveAsync fills with the account's
// uploaded MD content. Async so the slot is scoped to this request and never outlives it.
app.Use(async (ctx, next) =>
{
    OpenLethe.Server.MirrorDungeon.Data.MdCatalog.BeginRequest();
    await next(ctx);
});

// The framework polls this every 500ms while launching; it must not touch the database.
app.MapGet("/health", () => "ok");

app.MapModFiles();   // /Lethe.dll etc - LetheLauncher fetches these before launch
app.MapAssetProxy(); // /portablelethe/aa/* - the game's Addressables traffic, kept off the network
app.MapAuth();
app.MapAdmin();
app.MapLocale();
app.MapDashboard();
app.MapDashboardFrontend(); // GET /dashboard + SPA fallback; the JSON routes above stay POST-only
app.MapDashboardArtwork();  // GET /dashboard/art/{kind}/{id} - decoded from the game's own bundles
app.MapCustomUpload();
app.MapSignInAsSteam();
app.MapGetTermsOfUseStateAll(); // real handler: returns terms as accepted (excluded from StaticRoutes)
app.MapStaticPackets();
app.MapLoadUserDataAll();
app.MapFetchLatestSynchronousData();
app.MapBossRaid();
app.MapUpdateFormation();
app.MapUseCoupon();
app.MapUserCouponState();
app.MapExitStageBattle();
app.MapExitStory();
app.MapUpdateAnnouncerPreset();
app.MapGetDungeonSaveInfoAll();
app.MapRailway();
app.MapStoryDungeon();
app.MapMirrorDungeon();
app.MapMirrorDungeonShop();
app.MapMirrorDungeonMap();
app.MapMirrorDungeonEvents();
app.MapMirrorDungeonRewards();
app.MapStoryMirrorDungeon();
app.MapStoryMirrorDungeonShop();
app.MapChapter10Rpg();

// Plugin routes last, so a plugin cannot shadow a built-in route.
plugins.MapEndpoints(app);

app.Lifetime.ApplicationStopping.Register(plugins.Dispose);

await app.RunAsync();
return 0;

// Returns the first requested binding that is not loopback, or null when every binding is
// loopback-only. Unparseable entries (Kestrel's "http://*:5000", "http://+:5000" wildcards, or
// a unix socket path) are treated as non-loopback except for socket paths.
static string? NonLoopbackAddress(string urls)
{
    foreach (var raw in urls.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            // "unix:/tmp/x" style endpoints have no network exposure.
            if (raw.StartsWith("unix:", StringComparison.OrdinalIgnoreCase)
                || raw.StartsWith("http+unix:", StringComparison.OrdinalIgnoreCase))
                continue;
            return raw;
        }

        if (uri.Scheme is not ("http" or "https" or "ws" or "wss")) continue;

        var host = uri.Host;
        if (host is "*" or "+") return raw;
        if (!IsLoopbackHost(host)) return raw;
    }
    return null;
}

static bool IsLoopbackHost(string host) =>
    host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
    || host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
    || host.Equals("[::1]", StringComparison.OrdinalIgnoreCase)
    || host.Equals("::1", StringComparison.OrdinalIgnoreCase)
    // 127.0.0.0/8 - Kestrel resolves any of them to loopback.
    || System.Net.IPAddress.TryParse(host, out var ip) && System.Net.IPAddress.IsLoopback(ip);

// Exposed so WebApplicationFactory<Program> can find the entry point.
public partial class Program { }


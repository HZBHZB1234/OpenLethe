using Microsoft.Extensions.FileProviders;

namespace OpenLethe.Server.Handlers;

/// Serves the save-editor front end (wwwroot/dashboard) beside the JSON API it drives.
///
/// Two things are deliberate here.
///
/// 1. The route shape. Every /dashboard/* the SPA calls answers to POST, and the only GET route
///    upstream defines (/serverinfos) lives at the root, so a GET catch-all cannot shadow the API.
///    It hands out index.html for extension-less GETs only: a request for a missing .js must stay a
///    404, because a browser handed HTML for a script reports a syntax error instead of the real
///    problem.
///
/// 2. The file provider. The host only sets WebRootPath when it finds wwwroot *next to the content
///    root*, which is not the layout this app runs in when the published dll is started from an
///    arbitrary directory, and is not the layout of a package install either. Resolving the
///    directory ourselves (host root, content root, or app base) makes the panel independent of how
///    the process was launched.
public static class DashboardFrontend
{
    private const string RelativeIndex = "dashboard/index.html";
    private const string LogCategory = "OpenLethe.Dashboard";

    public static IEndpointRouteBuilder MapDashboardFrontend(this IEndpointRouteBuilder app)
    {
        /* "127.0.0.1:5180/" is what a player types when they know the panel lives on this port but
         * not under which path. Answering 404 there made the panel look absent; a redirect is one
         * line and leaves every real route alone (no route is "/" today). */
        app.MapGet("/", () => Results.Redirect("/dashboard", permanent: false));

        app.MapGet("/dashboard", (HttpContext ctx) => Index(ctx));
        app.MapGet("/dashboard/{*rest}", (HttpContext ctx, string? rest) =>
            Path.HasExtension(rest ?? "") ? Results.NotFound() : Index(ctx));

        return app;
    }

    /// Static files for the page. Nothing is cached hard on purpose: these files are not
    /// content-hashed, the payload is ~45 KB over loopback, and a stale app.js after a server
    /// upgrade is a far worse outcome than re-reading two files.
    public static IApplicationBuilder UseDashboardAssets(this IApplicationBuilder app)
    {
        var services = app.ApplicationServices;
        var env = services.GetRequiredService<IWebHostEnvironment>();
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(LogCategory);

        var root = ResolveWebRoot(env);
        if (root is null)
        {
            logger.LogWarning(
                "Dashboard front end not mounted: no wwwroot found under '{WebRoot}', '{ContentRoot}' " +
                "or '{BaseDir}'. /dashboard will answer 503 until it is published.",
                env.WebRootPath, env.ContentRootPath, AppContext.BaseDirectory);
            return app;
        }

        logger.LogInformation("Dashboard front end: {Root}", root);

        return app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(root),
            OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "public, max-age=3600",
        });
    }

    /// Refuses /dashboard from a non-loopback address. Everything is loopback by default (the
    /// listener is; see Program's bind guard), but AllowNonLoopback=true exists, and the save
    /// editor must not become reachable just because the game port is.
    /// A null RemoteIpAddress is the in-process test server; treat it as local.
    public static IApplicationBuilder UseLocalDashboardOnly(this IApplicationBuilder app) =>
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.StartsWithSegments("/dashboard", StringComparison.OrdinalIgnoreCase)
                && !IsLoopback(ctx.Connection.RemoteIpAddress))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsync("The save editor is loopback-only.");
                return;
            }
            await next(ctx);
        });

    private static bool IsLoopback(System.Net.IPAddress? address) =>
        address is null || System.Net.IPAddress.IsLoopback(address);

    private static IResult Index(HttpContext ctx)
    {
        var env = ctx.RequestServices.GetRequiredService<IWebHostEnvironment>();
        var root = ResolveWebRoot(env);
        var index = root is null ? null : Path.Combine(root, RelativeIndex);
        if (index is null || !File.Exists(index))
        {
            return Results.Text(
                "The dashboard front end is missing from this build: wwwroot/dashboard/index.html " +
                "was not published.",
                "text/plain; charset=utf-8",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        ctx.Response.Headers.CacheControl = "no-cache";
        return Results.Text(WithAssetStamp(File.ReadAllText(index), Path.GetDirectoryName(index)), "text/html; charset=utf-8");
    }

    /// Stamps the asset URLs in the served shell with the newest write time under dashboard/.
    ///
    /// The assets are not content-hashed, so without this a browser happily runs last release's
    /// app.js against this release's API - which looks like a broken panel, not like a stale cache.
    /// Deriving the stamp from the files themselves means no manual version to forget: touching an
    /// asset gives it a new URL, and an untouched install keeps its cache.
    private static string WithAssetStamp(string html, string? directory)
    {
        if (directory is null || !Directory.Exists(directory)) return html;

        var stamp = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Select(file => File.GetLastWriteTimeUtc(file).Ticks)
            .DefaultIfEmpty(0)
            .Max();

        return html
            .Replace("assets/app.css\"", $"assets/app.css?v={stamp}\"", StringComparison.Ordinal)
            .Replace("assets/app.js\"", $"assets/app.js?v={stamp}\"", StringComparison.Ordinal);
    }

    /// The first existing wwwroot, in the order the layouts actually occur: a host-provided web
    /// root, then one beside the content root (source checkout / published output), then one beside
    /// the executable (launched with a different working directory).
    private static string? ResolveWebRoot(IWebHostEnvironment env)
    {
        var candidates = new[]
        {
            env.WebRootPath,
            Path.Combine(env.ContentRootPath ?? "", "wwwroot"),
            Path.Combine(AppContext.BaseDirectory, "wwwroot"),
        };

        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrEmpty(candidate) && Directory.Exists(candidate)) return candidate;
        }

        return null;
    }
}

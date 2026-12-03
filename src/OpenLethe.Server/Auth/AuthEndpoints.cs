using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using OpenLethe.Data;

namespace OpenLethe.Server.Auth;

/// The /auth/* surface the closed-source client plugin (Lethe.dll) and its launcher call.
///
/// Upstream these routes ran Discord OAuth, handed a JWT between the browser and the polling
/// launcher, and gated on a captcha. This server is a single-player process on loopback with
/// exactly one account, so every route keeps its SHAPE and succeeds immediately:
///
///   GET  /auth/login?session_id=...      park + return a JWT (JSON; HTML for the launcher page)
///   POST /auth/login                     { token }                    (legacy username login)
///   POST /auth/login/submit              { success, message }         (token handoff ack)
///   POST /auth/token/submit              { success, message }         (upstream name)
///   POST /auth/token/poll                { token }                    (launcher collects it)
///
/// None of them validate anything, none of them can reject a request, and none of them need
/// configuration to work.
public static class AuthEndpoints
{
    /// Rust: ExpiringMap(Duration::from_secs(10)) on the handoff. Ten minutes here: a launcher
    /// that polls a little late must still get its token, and the cache is process-local.
    private static readonly TimeSpan HandoffTtl = TimeSpan.FromMinutes(10);

    public sealed class LoginRequest { public string username { get; set; } = ""; }
    public sealed class LoginResponse { public string token { get; set; } = ""; }
    public sealed class SessionIdRequest { public string? session_id { get; set; } }

    public static IEndpointRouteBuilder MapAuth(this IEndpointRouteBuilder app)
    {
        // Step 1: the launcher (or the legacy frontend) opens this. Upstream planted a cookie
        // and bounced to Discord; here the token is ready before the browser is even painted.
        app.MapGet("/auth/login", async (
            HttpContext ctx, IMemoryCache cache, AccountStore store, JwtService jwt, LocalUser local) =>
        {
            var sessionId = ctx.Request.Query["session_id"].ToString();
            if (string.IsNullOrEmpty(sessionId)) sessionId = Guid.NewGuid().ToString("N");

            var account = await LocalAccountAsync(store, local);
            var token = jwt.MintProfile(account?.Username ?? local.Id, local.Name, local.Avatar);

            ctx.Response.Cookies.Append("session_id", sessionId,
                new CookieOptions { Path = "/", HttpOnly = true });
            Park(cache, sessionId, token);

            var launcher = ctx.Request.Query["launcher"].ToString()
                .Equals("true", StringComparison.OrdinalIgnoreCase);
            if (launcher) return Results.Content(LoggedInPage, "text/html; charset=utf-8");

            return Results.Json(new
            {
                token,
                session_id = sessionId,
                name = local.Name,
                avatar = local.Avatar,
                userid = account?.IngameId ?? 0,
            });
        });

        // Legacy username login. The name is ignored: there is one account. Kept because the
        // frontend shape posted here, and a missing/blank name must not fail.
        app.MapPost("/auth/login", (HttpContext ctx, AccountStore store, JwtService jwt, LocalUser local) =>
            MintTokenAsync(store, jwt, local));

        // The frontend hands the token back to the launcher's session.
        app.MapPost("/auth/login/submit", (HttpContext ctx, IMemoryCache cache, AccountStore store,
            JwtService jwt, LocalUser local) => AckAsync(ctx, cache, store, jwt, local));

        // Upstream's name for the same handoff.
        app.MapPost("/auth/token/submit", (HttpContext ctx, IMemoryCache cache, AccountStore store,
            JwtService jwt, LocalUser local) => AckAsync(ctx, cache, store, jwt, local));

        // The launcher polls until a token appears. Upstream 404'd until the browser leg had
        // stored one; here the token exists as soon as the process does, and a poll for an
        // unknown session mints one rather than failing (the launcher does not retry 404s).
        app.MapPost("/auth/token/poll", async (
            HttpContext ctx, IMemoryCache cache, AccountStore store, JwtService jwt, LocalUser local) =>
        {
            var sessionId = await ReadSessionIdAsync(ctx);
            if (string.IsNullOrEmpty(sessionId)) sessionId = ctx.Request.Cookies["session_id"];

            if (!string.IsNullOrEmpty(sessionId) && cache.TryGetValue<string>(Key(sessionId), out var parked)
                && parked is not null)
            {
                cache.Remove(Key(sessionId));
                return Results.Json(new { token = parked });
            }

            var account = await LocalAccountAsync(store, local);
            return Results.Json(new { token = jwt.MintProfile(account?.Username ?? local.Id, local.Name, local.Avatar) });
        });

        // Upstream's Discord callback. Nothing to exchange now, but a launcher build that still
        // follows the OAuth redirect chain expects a token here, so answer with one.
        app.MapGet("/auth/authorized", async (AccountStore store, JwtService jwt, LocalUser local) =>
        {
            var account = await LocalAccountAsync(store, local);
            return Results.Json(new
            {
                token = jwt.MintProfile(account?.Username ?? local.Id, local.Name, local.Avatar),
                name = local.Name,
                avatar = local.Avatar,
            });
        });

        return app;
    }

    private static async Task<IResult> MintTokenAsync(
        AccountStore store, JwtService jwt, LocalUser local)
    {
        var account = await LocalAccountAsync(store, local);
        return Results.Json(new LoginResponse
        {
            token = jwt.MintProfile(account?.Username ?? local.Id, local.Name, local.Avatar),
        });
    }

    /// Stores a freshly minted token for the caller's session (if it has one) and acknowledges.
    /// A body is optional and never inspected for credentials: an unparseable one is still OK.
    private static async Task<IResult> AckAsync(
        HttpContext ctx, IMemoryCache cache, AccountStore store, JwtService jwt, LocalUser local)
    {
        var sessionId = await ReadSessionIdAsync(ctx);
        if (string.IsNullOrEmpty(sessionId)) sessionId = ctx.Request.Cookies["session_id"];

        var account = await LocalAccountAsync(store, local);
        var token = jwt.MintProfile(account?.Username ?? local.Id, local.Name, local.Avatar);
        if (!string.IsNullOrEmpty(sessionId)) Park(cache, sessionId, token);

        return Results.Json(new { success = true, message = "Token stored successfully" });
    }

    /// Reads { "session_id": "..." } tolerantly: no body, a non-JSON body or another shape all
    /// yield null. Never throws.
    private static async Task<string?> ReadSessionIdAsync(HttpContext ctx)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            foreach (var name in new[] { "session_id", "sessionId", "sessionid" })
            {
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty(name, out var v)
                    && v.ValueKind == JsonValueKind.String)
                {
                    return v.GetString();
                }
            }
        }
        catch (JsonException) { }
        catch (BadHttpRequestException) { }
        return null;
    }

    /// The local account, or null if the database is unavailable for a moment. Login must
    /// still hand back a usable token in that case: the token is a client-side identity hint.
    private static async Task<Account?> LocalAccountAsync(AccountStore store, LocalUser local)
    {
        try { return await store.GetOrCreateLocalAsync(local.Id); }
        catch (Exception) { return null; }
    }

    private static void Park(IMemoryCache cache, string sessionId, string token) =>
        cache.Set(Key(sessionId), token, HandoffTtl);

    private static string Key(string sessionId) => "auth-handoff:" + sessionId;

    // --- launcher landing page ------------------------------------------------

    private const string LoggedInPage =
        "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>Lethe — Logged In</title>"
        + "<style>body { background: #1a1a2e; color: #e0e0e0; font-family: system-ui; display: flex;"
        + " align-items: center; justify-content: center; height: 100vh; margin: 0; }"
        + " .card { text-align: center; padding: 2rem; } h1 { color: #7c8cf8; }</style></head>"
        + "<body><div class=\"card\"><h1>&#10003; Logged in!</h1>"
        + "<p>You can close this window and return to the launcher.</p></div></body></html>";
}

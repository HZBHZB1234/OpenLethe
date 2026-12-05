using System.Text.Json;

namespace OpenLethe.Server.Auth;

/// Replaces JwtAuthMiddleware. There is no authentication on a loopback-only single-player
/// server, so this NEVER rejects anything: it only
///
///   1. picks the identity for the request - the `sub` of a token the client sent in its
///      userAuth envelope when that token is JWT-shaped (so a token minted for an account
///      keeps resolving to it), otherwise the fixed local account; and
///   2. parses the envelope body once and stashes its `parameters`, so handlers do not parse
///      it a second time (the body is buffered and rewound, so they still can).
///
/// A body that is missing, unparseable or not JSON is left alone: the handler answers it.
public sealed class LocalUserMiddleware(RequestDelegate next)
{
    public async Task Invoke(HttpContext ctx, LocalUser local)
    {
        ctx.Items["sub"] = local.Id;

        if (ctx.GetEndpoint() is not null && !IsExempt(ctx.Request.Path))
        {
            var (sub, parameters) = await TryReadEnvelopeAsync(ctx.Request);
            if (sub is not null) ctx.Items["sub"] = sub;
            if (parameters is { } p) ctx.Items[Handlers.HandlerContext.ParamsItemKey] = p;
        }

        await next(ctx);
    }

    /// Reads userAuth.authCode's subject and the `parameters` subtree, then rewinds the body.
    /// Anything unexpected yields (null, null) and the request continues untouched.
    private static async Task<(string? Sub, JsonElement? Parameters)> TryReadEnvelopeAsync(HttpRequest req)
    {
        if (req.ContentLength == 0) return (null, null);
        // HasJsonContentType also accepts application/*+json and rejects look-alikes such as
        // text/jsonp, which became envelopes under the old substring test.
        if (!req.HasJsonContentType()) return (null, null);

        req.EnableBuffering();
        try
        {
            var env = await JsonSerializer.DeserializeAsync<global::RequestPacket<JsonElement>>(
                req.Body, global::PacketJson.Options);
            if (env is null) return (null, null);

            var sub = JwtService.TryReadSubjectUnverified(env.userAuth?.auth_code ?? "", out var s) ? s : null;
            return (sub, env.parameters);
        }
        catch (JsonException) { return (null, null); }
        catch (BadHttpRequestException) { return (null, null); }
        catch (IOException) { return (null, null); }
        finally
        {
            if (req.Body.CanSeek) req.Body.Position = 0;
        }
    }

    // Bodies these routes read themselves, or have no envelope at all.
    private static bool IsExempt(PathString path)
    {
        var s = path.Value ?? "";
        return s.StartsWith("/login/", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("/auth/", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("/dashboard/", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("/admin", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("/misc/", StringComparison.OrdinalIgnoreCase)
            || s.Equals("/serverinfos", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            || s.Equals("/limbus-manifest.txt", StringComparison.OrdinalIgnoreCase)
            || s.Equals("/noticeMeta.json", StringComparison.OrdinalIgnoreCase)
            || s.Equals("/health", StringComparison.OrdinalIgnoreCase);
    }
}

public static class LocalUserMiddlewareExtensions
{
    public static IApplicationBuilder UseLocalUser(this IApplicationBuilder app) =>
        app.UseMiddleware<LocalUserMiddleware>();
}

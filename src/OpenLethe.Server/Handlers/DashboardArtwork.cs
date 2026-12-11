using System.Collections.Concurrent;
using OpenLethe.Server.Extraction;

namespace OpenLethe.Server.Handlers;

/// <summary>
/// Serves the artwork the save editor shows, decoded from the game's own sprite bundles.
///
/// GET /dashboard/art/{kind}/{id}?variant=normal|gacksung[&amp;refresh=1] -> image/png
///
/// The first request for a picture costs one bundle open plus a texture decode (measured after the
/// encoder was made fast: ~0.2 s for a 1024x1024 E.G.O CG, ~0.1 s for an identity card), so the PNG
/// is written to &lt;data&gt;/art/ and every later request is a file read. <see cref="ArtPrewarm"/>
/// fills that cache in the background so the very first visit is a file read too; the freshness of
/// the cached files themselves is decided by <see cref="ArtCache.EnsureFresh"/>.
///
/// 404 means "not available locally": an id the client has no picture for, or a bundle this machine
/// never downloaded. The panel falls back to its mirror in that case.
/// </summary>
public static class DashboardArtwork
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Two decodes at a time: each one holds a bundle reader and a decoded RGBA buffer, and the
    /// browser asks for a screenful at once.
    /// </summary>
    private static readonly SemaphoreSlim DecodeSlots = new(2, 2);

    /// <summary>
    /// How many artwork requests are in flight right now. <see cref="ArtPrewarm"/> reads it to step
    /// aside: its own work is the only thing here that may be late without anyone noticing.
    /// </summary>
    private static int _pending;

    internal static bool UserWaiting => Volatile.Read(ref _pending) > 0;

    public static void MapDashboardArtwork(this WebApplication app)
    {
        app.MapGet("/dashboard/art/{kind}/{id:long}", async (string kind, long id, HttpContext ctx) =>
        {
            kind = kind.ToLowerInvariant();
            var paths = ctx.RequestServices.GetRequiredService<LocalPaths>();
            var logger = ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("artwork");
            if (kind is not ("identities" or "egos" or "identity" or "ego"))
                return Results.NotFound(new { error = "unknown artwork kind" });
            if (id <= 0)
                return Results.NotFound(new { error = "invalid id" });

            // Once per process: wipe the cache when the game content behind it changed.
            ArtCache.EnsureFresh(paths, logger);

            var normalizedKind = kind.StartsWith("ego", StringComparison.Ordinal) ? "egos" : "identities";
            var variant = NormalizeVariant(ctx.Request.Query["variant"]);
            var refresh = ctx.Request.Query["refresh"] == "1";

            var cachePath = ArtCache.FileFor(paths, normalizedKind, id, variant);

            // A deliberate retry has to reach the resolver even when the prewarm already recorded
            // this picture as "not on this machine".
            if (refresh) ArtCache.ForgetMiss(paths, normalizedKind, id, variant);

            Interlocked.Increment(ref _pending);
            try
            {
                if (!refresh && File.Exists(cachePath))
                    return await ServeFile(ctx, cachePath);

                var gate = Gates.GetOrAdd(cachePath, _ => new SemaphoreSlim(1, 1));
                await gate.WaitAsync(ctx.RequestAborted);
                try
                {
                    // The second waiter finds the first one's file.
                    if (!refresh && File.Exists(cachePath))
                        return await ServeFile(ctx, cachePath);

                    await DecodeSlots.WaitAsync(ctx.RequestAborted);
                    ArtworkResult? result;
                    try
                    {
                        result = await Task.Run(
                            () => ArtworkExtractor.Extract(paths, normalizedKind, id, variant,
                                message => logger.LogInformation("{Message}", message)),
                            ctx.RequestAborted);
                    }
                    finally
                    {
                        DecodeSlots.Release();
                    }

                    if (result is null) return Results.NotFound(new { error = "no artwork for this id in the local game data" });

                    // The cache is an optimisation, not a dependency: a full disk must still show
                    // the picture (and just cost the next visit its decode again).
                    TryCache(logger, paths, normalizedKind, id, variant, result.Png);

                    return Results.File(result.Png, "image/png", lastModified: SafeLastWriteTime(cachePath));
                }
                finally
                {
                    gate.Release();
                    if (gate.CurrentCount == 1) Gates.TryRemove(cachePath, out _);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _pending);
            }
        });
    }

    private static async Task<IResult> ServeFile(HttpContext ctx, string path)
    {
        var info = new FileInfo(path);
        var etag = $"\"{info.Length:x}-{info.LastWriteTimeUtc.Ticks:x}\"";
        if (ctx.Request.Headers.IfNoneMatch == etag)
            return Results.StatusCode(StatusCodes.Status304NotModified);

        ctx.Response.Headers.ETag = etag;
        var bytes = await File.ReadAllBytesAsync(path, ctx.RequestAborted);
        return Results.File(bytes, "image/png", lastModified: info.LastWriteTimeUtc, enableRangeProcessing: false);
    }

    private static void TryCache(ILogger logger, LocalPaths paths, string kind, long id, string variant, byte[] png)
    {
        try
        {
            ArtCache.Write(paths, kind, id, variant, png);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A full disk: the picture goes out anyway, it just gets decoded again next time.
            logger.LogWarning("artwork cache: cannot store {Kind}/{Id}: {Message}", kind, id, ex.Message);
        }
    }

    private static DateTime? SafeLastWriteTime(string path)
    {
        try
        {
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static string NormalizeVariant(string? variant) =>
        string.Equals(variant, "gacksung", StringComparison.OrdinalIgnoreCase) ? "gacksung" : "normal";
}

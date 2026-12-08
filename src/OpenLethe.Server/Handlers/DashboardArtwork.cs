using System.Collections.Concurrent;
using OpenLethe.Server.Extraction;

namespace OpenLethe.Server.Handlers;

/// <summary>
/// Serves the artwork the save editor shows, decoded from the game's own sprite bundles.
///
/// GET /dashboard/art/{kind}/{id}?variant=normal|gacksung[&amp;refresh=1] -> image/png
///
/// The first request for a picture costs one bundle open plus a texture decode (measured: ~0.4 s to
/// open the 167 MB unit-sprite bundle, then 90-550 ms per picture), so the PNG is written to
/// &lt;data&gt;/art/ and every later request is a file read. Game files are only ever read.
///
/// 404 means "not available locally": an id the client has no picture for, or a bundle this machine
/// never downloaded. The panel falls back to its mirror in that case.
/// </summary>
public static class DashboardArtwork
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);

    /// Two decodes at a time: each one holds a bundle reader and a decoded RGBA buffer, and the
    /// browser asks for a screenful at once.
    private static readonly SemaphoreSlim DecodeSlots = new(2, 2);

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

            var normalizedKind = kind.StartsWith("ego", StringComparison.Ordinal) ? "egos" : "identities";
            var variant = NormalizeVariant(ctx.Request.Query["variant"]);
            var refresh = ctx.Request.Query["refresh"] == "1";

            var cachePath = Path.Combine(ArtCacheDir(paths), normalizedKind, $"{id}_{variant}.png");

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
                        () => ArtworkExtractor.Extract(paths.GameDir, normalizedKind, id, variant,
                            message => logger.LogInformation("{Message}", message)),
                        ctx.RequestAborted);
                }
                finally
                {
                    DecodeSlots.Release();
                }

                if (result is null) return Results.NotFound(new { error = "no artwork for this id in the local game data" });

                WriteAtomically(cachePath, result.Png);
                return Results.File(result.Png, "image/png", lastModified: File.GetLastWriteTimeUtc(cachePath));
            }
            finally
            {
                gate.Release();
                if (gate.CurrentCount == 1) Gates.TryRemove(cachePath, out _);
            }
        });
    }

    /// Where decoded pictures are kept: next to the save database, because that is the one
    /// writable directory the server owns in a real installation.
    private static string ArtCacheDir(LocalPaths paths)
    {
        var dataDir = Path.GetDirectoryName(paths.DbPath);
        var root = string.IsNullOrEmpty(dataDir) ? paths.ContentRoot : dataDir;
        return Path.Combine(root, "art");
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

    private static void WriteAtomically(string path, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        // Write-then-rename: a half-written PNG would be served forever otherwise.
        var temp = path + ".tmp-" + Environment.CurrentManagedThreadId;
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);
    }

    private static string NormalizeVariant(string? variant) =>
        string.Equals(variant, "gacksung", StringComparison.OrdinalIgnoreCase) ? "gacksung" : "normal";
}


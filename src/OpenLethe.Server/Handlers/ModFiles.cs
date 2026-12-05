using Microsoft.AspNetCore.StaticFiles;

namespace OpenLethe.Server.Handlers;

/// The files LetheLauncher downloads from the server root before starting the game, plus the
/// two documents the client fetches itself.
///
/// They are served from MOD_FILES_DIR and nothing else: the framework sets that to the game's
/// BepInEx/plugins, so the same copies the mod loader uses are the ones the launcher downloads.
/// Nothing is fetched from the internet and nothing is bundled with the server - a missing file
/// is a 404 that names the directory, which is what an operator can act on.
public static class ModFiles
{
    /// Fixed list rather than a catch-all route: it cannot shadow /health or /serverinfos, and
    /// no part of any filename comes from the request, so path traversal is not expressible.
    private static readonly string[] Served =
    [
        "Lethe.dll",
        "ModularSkillScripts.dll",
        "motions.dll",
        "limbus-manifest.txt",
        "noticeMeta.json",
    ];

    public static IEndpointRouteBuilder MapModFiles(this IEndpointRouteBuilder app)
    {
        var root = app.ServiceProvider.GetRequiredService<LocalPaths>().ModFilesDir;

        foreach (var name in Served)
        {
            var path = Path.Combine(root, name);

            app.MapGet("/" + name, () =>
                {
                    if (File.Exists(path)) return Results.File(path, ContentType(name), name);

                    // noticeMeta.json has no file behind it upstream either: it is a fixed
                    // "show no notices" document, small enough to keep in the binary.
                    if (name == "noticeMeta.json") return Results.Text(NoticeMeta, "application/json");

                    return Results.Text(
                        $"{name} not found. Put it in {root} (MOD_FILES_DIR, the game's "
                        + "BepInEx/plugins when launched by the framework).",
                        "text/plain", statusCode: StatusCodes.Status404NotFound);
                })
                // Exempt from the global request timeout: these stream multi-megabyte files,
                // and 15s is a handler budget, not a download budget.
                .DisableRequestTimeout();
        }

        return app;
    }

    // The framework's table covers .json (application/json) and .txt (text/plain); everything
    // else - the three .dll files included - is served as a byte stream, as before.
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    private static string ContentType(string name) =>
        ContentTypes.TryGetContentType(name, out var type) ? type : "application/octet-stream";

    /// Verbatim from Rust's handle_meta. The dates are the client's "show no notices"
    /// window, not anything we generate.
    private const string NoticeMeta = """
        {
          "latestUpdateDate": "Wed Mar 11 2026 06:24:32 GMT+0000 (Coordinated Universal Time)",
          "noticeDetailList": [
            {
              "id": 200001,
              "startDate": "2023-01-01T00:00:00.000Z",
              "endDate": "2098-12-31T21:00:00.000Z",
              "fileName_KR": "noticeDetail_200001_KR_219.json",
              "fileName_EN": "noticeDetail_200001_EN_219.json",
              "fileName_JP": "noticeDetail_200001_JP_219.json"
            }
          ]
        }
        """;
}

using Microsoft.AspNetCore.Hosting;

/// Per-host SQLite files for WebApplicationFactory tests that only need the app to boot.
///
/// Those tests do not care about account state, but every host runs the startup migration and
/// seeds the one local account, so they must not all point at the content root's default
/// data/openlethe.db (parallel hosts would contend on one file, and the repository would grow
/// a database directory). Tests that DO assert account state use DbWebAppFactory with their
/// own isolated path already.
internal static class TestHost
{
    private static readonly string Root = Path.Combine(
        Path.GetTempPath(), "openlethe-hosts-" + Guid.NewGuid().ToString("N"));

    private static int _counter;

    /// A database path no other host uses.
    public static string NewDbPath()
    {
        Directory.CreateDirectory(Root);
        return Path.Combine(Root, $"db-{Interlocked.Increment(ref _counter)}.db");
    }

    /// Points a host at its own database. Call from ConfigureWebHost.
    public static void UseIsolatedDb(IWebHostBuilder builder) => builder.UseSetting("DbPath", NewDbPath());
}

using System.Runtime.CompilerServices;

// Keeps the suite hermetic. Runs before any test or WebApplicationFactory host is built, so
// Program.cs sees the test environment and not the developer's machine.
internal static class TestEnvironment
{
    // MD_STARLIGHT=off: the server pins owned starlight to 99999 by default; the replay goldens
    // and round-trip tests compare against the captures' real 383.
    [ModuleInitializer]
    internal static void Init()
    {
        // The server no longer loads .env (it has no cloud config); the flag is kept harmless
        // for any straggler and tells the app this is a test host.
        Environment.SetEnvironmentVariable("OPENLETHE_NO_DOTENV", "1");
        Environment.SetEnvironmentVariable("MD_STARLIGHT", "off");

        // Static data is read from the local machine now. The repo's OpenLethe.Resources
        // directory is laid out exactly like STATIC_DATA_DIR (StaticData/ + Localize/), so the
        // development tables stand in for the player's extracted ones.
        Environment.SetEnvironmentVariable("STATIC_DATA_DIR", RepoResourcesDir());

        // A non-loopback value here would make every host refuse to start (Program's bind
        // guard). Tests use the in-process test server, which binds nothing.
        Environment.SetEnvironmentVariable("ASPNETCORE_URLS", null);
        Environment.SetEnvironmentVariable("urls", null);

        // Never extract during tests: the fixture ships its own tables.
        Environment.SetEnvironmentVariable("LIMBUS_GAME_DIR", null);

        // The artwork prewarm decodes every identity and E.G.O this machine has (~320 pictures); a
        // negative delay disables it outright, which is what a hermetic suite wants.
        Environment.SetEnvironmentVariable("ArtPrewarmDelaySeconds", "-1");

        // Same for the asset prefetch: it would reach for the CDN at startup. Tests that exercise
        // the proxy configure their own upstream and turn it on explicitly if they need to.
        Environment.SetEnvironmentVariable("AssetPrefetch", "off");
    }

    /// Walks up from the test binary to the solution root, then into the resources project.
    private static string RepoResourcesDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "OpenLethe.sln")))
            dir = dir.Parent;

        var root = dir?.FullName ?? AppContext.BaseDirectory;
        return Path.Combine(root, "src", "OpenLethe.Resources");
    }
}

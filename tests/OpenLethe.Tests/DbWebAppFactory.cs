using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

// Boots the real app against a SQLite file. Each test that mutates the one local account should
// pass its own database path (SqliteFixture.NewDbPath) so tests cannot see each other's edits.
// Extra settings land on top for tests that flip config switches (paths, plugin loading, ...).
public class DbWebAppFactory(string dbPath, params (string Key, string Value)[] settings)
    : WebApplicationFactory<Program>
{
    public const string TestSecret = "integration-test-secret-integration-test-secret";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("DbPath", dbPath);
        builder.UseSetting("Auth:JwtSecret", TestSecret);
        // No plugin directory in the test host; keep the log clean and loading deterministic.
        builder.UseSetting("Plugins:Enabled", "false");
        foreach (var (key, value) in settings) builder.UseSetting(key, value);
    }
}

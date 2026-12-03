using Microsoft.EntityFrameworkCore;
using OpenLethe.Data;

// Shared SQLite for all DB-backed tests. No external service, no container: a temp directory
// of database files, one shared by the collection and a fresh one per web-host test that needs
// isolation.
[CollectionDefinition("db")]
public sealed class DbCollection : ICollectionFixture<SqliteFixture> { }

public sealed class SqliteFixture : IAsyncLifetime
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "openlethe-tests-" + Guid.NewGuid().ToString("N"));
    private int _counter;

    /// The collection's database file, for tests that only exercise the data layer.
    public string DbPath { get; private set; } = "";

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        DbPath = NewDbPath();
        using var ctx = NewContext(DbPath);
        ctx.Database.Migrate();
        return Task.CompletedTask;
    }

    /// A database nobody else has touched. Tests that boot the web host use this: the local
    /// account is a singleton, so two of them sharing a file would edit each other's row.
    public string NewDbPath() =>
        Path.Combine(_root, $"db-{Interlocked.Increment(ref _counter)}.db");

    public AppDbContext NewContext() => NewContext(DbPath);

    public static AppDbContext NewContext(string dbPath) =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=30")
            .Options);

    /// Kept so existing tests read the same. SQLite needs nothing started, so this is a no-op.
    public void RequireDb()
    {
    }

    public Task DisposeAsync()
    {
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return Task.CompletedTask;
    }
}

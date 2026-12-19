using Microsoft.EntityFrameworkCore;
using OpenLethe.Data;

// One account, one machine. These cover the store's local-account helpers that replaced the
// Discord/username claim paths: the row is created once, its name is presentation rather than
// identity, and the in-game id stays unique across concurrent writers now that SQLite has no
// identity column for it.
[Collection("db")]
public class LocalAccountTests(SqliteFixture db)
{
    [SkippableFact]
    public async Task GetOrCreateLocal_CreatesExactlyOneRow()
    {
        db.RequireDb();
        var path = await NewDatabaseAsync(db);
        await using var ctx = SqliteFixture.NewContext(path);
        var store = new AccountStore(ctx);

        var first = await store.GetOrCreateLocalAsync("local");
        var second = await store.GetOrCreateLocalAsync("local");

        Assert.NotNull(first);
        Assert.Equal(first.Id, second!.Id);
        await using var check = SqliteFixture.NewContext(path);
        Assert.Equal(1, await check.Accounts.CountAsync());
    }

    // A rename from the save editor must not orphan the row: every handler resolves "the
    // account", and only a database with no account at all creates a new one.
    [SkippableFact]
    public async Task GetOrCreateLocal_KeepsTheAccountAfterARename()
    {
        db.RequireDb();
        var path = await NewDatabaseAsync(db);
        await using var ctx = SqliteFixture.NewContext(path);
        var store = new AccountStore(ctx);

        var account = (await store.GetOrCreateLocalAsync("local"))!;
        account.Username = "Renamed";
        await store.SaveAsync();

        var again = await store.GetOrCreateLocalAsync("local");
        Assert.Equal(account.Id, again!.Id);
        Assert.Equal("Renamed", again.Username);
    }

    [SkippableFact]
    public async Task GetOrCreateByUsername_IsIdempotent()
    {
        db.RequireDb();
        await using var ctx = db.NewContext();
        var store = new AccountStore(ctx);
        var name = $"u_{Guid.NewGuid():N}";

        var first = (await store.GetOrCreateByUsernameAsync(name))!;
        var second = (await store.GetOrCreateByUsernameAsync(name))!;

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(first.IngameId, second.IngameId);
    }

    [SkippableFact]
    public async Task Find_ReturnsNull_ForUnknownUsername()
    {
        db.RequireDb();
        await using var ctx = db.NewContext();
        Assert.Null(await new AccountStore(ctx).FindByUsernameAsync($"missing_{Guid.NewGuid():N}"));
    }

    [SkippableFact]
    public async Task GetOrCreate_AssignsDistinctIngameIds()
    {
        db.RequireDb();
        await using var ctx = db.NewContext();
        var store = new AccountStore(ctx);

        var a = (await store.GetOrCreateByUsernameAsync($"a_{Guid.NewGuid():N}"))!;
        var b = (await store.GetOrCreateByUsernameAsync($"b_{Guid.NewGuid():N}"))!;

        Assert.NotEqual(a.IngameId, b.IngameId);
    }

    /// A fresh database with the schema applied.
    private static async Task<string> NewDatabaseAsync(SqliteFixture db)
    {
        var path = db.NewDbPath();
        await using var ctx = SqliteFixture.NewContext(path);
        await ctx.Database.MigrateAsync();
        return path;
    }
    private const int Writers = 8;

    // SQLite has no identity column outside the primary key, so IngameId is app-assigned
    // (max+1, retried on a unique violation). Concurrent first logins must still not collide.
    [SkippableFact]
    public async Task ParallelSignups_DistinctNames_AllSucceedWithUniqueIngameIds()
    {
        db.RequireDb();
        var path = await NewDatabaseAsync(db);
        var stamp = Guid.NewGuid().ToString("N");

        var tasks = Enumerable.Range(0, Writers).Select(async i =>
        {
            await using var ctx = SqliteFixture.NewContext(path);
            return await new AccountStore(ctx).GetOrCreateByUsernameAsync($"conc_{stamp}_{i}");
        }).ToArray();
        var accounts = await Task.WhenAll(tasks);

        Assert.All(accounts, a => Assert.NotNull(a));
        Assert.Equal(Writers, accounts.Select(a => a!.IngameId).Distinct().Count());
    }

    [SkippableFact]
    public async Task ParallelSignups_SameName_ConvergeOnOneAccount()
    {
        db.RequireDb();
        var path = await NewDatabaseAsync(db);
        var name = $"conc_same_{Guid.NewGuid():N}";

        var tasks = Enumerable.Range(0, Writers).Select(async _ =>
        {
            await using var ctx = SqliteFixture.NewContext(path);
            return await new AccountStore(ctx).GetOrCreateByUsernameAsync(name);
        }).ToArray();
        var accounts = await Task.WhenAll(tasks);

        Assert.All(accounts, a => Assert.NotNull(a));
        Assert.Single(accounts.Select(a => a!.Id).Distinct());

        await using var check = SqliteFixture.NewContext(path);
        Assert.Single(check.Accounts, a => a.Username == name);
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenLethe.Data;
using OpenLethe.Server;
using OpenLethe.Server.Defaults;
using OpenLethe.Server.Wire;

// The save editor's account/inventory API (the old server-rendered /admin fallback page is gone).
// No token, loopback-only, and it must be able to read AND write every field the model carries:
// name, level, EXP, stamina and the currency/cosmetic item rows, plus the bulk actions.
[Collection("db")]
public class DashboardAccountTests(SqliteFixture db)
{
    private static DbWebAppFactory NewFactory(SqliteFixture db) => new(db.NewDbPath());

    private static async Task<Account> ReloadAsync(DbWebAppFactory f)
    {
        using var scope = f.Services.CreateScope();
        return (await new AccountStore(scope.ServiceProvider.GetRequiredService<AppDbContext>())
            .GetOrCreateLocalAsync("local"))!;
    }

    private static UserInfo Info(Account account) =>
        AccountFields.Get<UserInfo>(account.UserInfo) ?? new UserInfo();

    [SkippableFact]
    public async Task Account_ReadsAndWritesTheSameFields()
    {
        db.RequireDb();
        await using var f = NewFactory(db);
        var client = f.CreateClient();

        var write = await client.PostAsJsonAsync("/dashboard/account/update", new
        {
            name = "Json Name",
            level = 12,
            exp = 34,
            stamina = 56,
            items = new[] { new { item_id = 2L, num = 5000L } },
        });
        Assert.Equal(HttpStatusCode.OK, write.StatusCode);

        using var written = JsonDocument.Parse(await write.Content.ReadAsStringAsync());
        Assert.Equal("Json Name", written.RootElement.GetProperty("name").GetString());
        Assert.Equal(12, written.RootElement.GetProperty("level").GetInt64());

        var account = await ReloadAsync(f);
        Assert.Equal("Json Name", account.Username);
        var info = Info(account);
        Assert.Equal(12, info.level);
        Assert.Equal(34, info.exp);
        Assert.Equal(56, info.stamina);
        Assert.Equal(5000, AccountFields.Get<List<AcquiredFromLostGlobalPieces>>(account.ItemList)!
            .Single(i => i.item_id == 2).num);

        var read = await client.PostAsJsonAsync("/dashboard/account", new { });
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        using var doc = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        Assert.Equal(56, doc.RootElement.GetProperty("stamina").GetInt64());
        Assert.Equal(5000, doc.RootElement.GetProperty("items")[0].GetProperty("num").GetInt64());
    }

    // The dashboard sends the lock flag per row. An absent flag means "not locked": a save
    // replaces the whole list, so silence must not inherit the previous lock.
    [SkippableFact]
    public async Task AccountUpdate_ReadsAndWritesTheLockFlag()
    {
        db.RequireDb();
        await using var f = NewFactory(db);
        var client = f.CreateClient();

        var write = await client.PostAsJsonAsync("/dashboard/account/update", new
        {
            items = new object[]
            {
                new { item_id = 11L, num = 99999L, locked = true },
                new { item_id = 20051L, num = 3L },
            },
        });
        Assert.Equal(HttpStatusCode.OK, write.StatusCode);

        var account = await ReloadAsync(f);
        var locks = ItemLocks.Read(account.ItemLocks)!;
        Assert.Single(locks);
        Assert.Equal(11, locks[0].item_id);
        Assert.Equal(99999, locks[0].num);

        using var doc = JsonDocument.Parse(await write.Content.ReadAsStringAsync());
        var rows = doc.RootElement.GetProperty("items");
        Assert.True(rows.EnumerateArray().Single(r => r.GetProperty("item_id").GetInt64() == 11)
            .GetProperty("locked").GetBoolean());
        Assert.False(rows.EnumerateArray().Single(r => r.GetProperty("item_id").GetInt64() == 20051)
            .GetProperty("locked").GetBoolean());
    }

    // The pass Program runs at every start: a locked row lost to a wholesale ItemList rewrite
    // (a plugin granting its own reward) comes back, and the grant itself is kept.
    [SkippableFact]
    public async Task StartupPass_RestoresALockedRowAfterAWholesaleRewrite()
    {
        db.RequireDb();
        await using var f = NewFactory(db);
        var client = f.CreateClient();

        await client.PostAsJsonAsync("/dashboard/account/update", new
        {
            items = new object[] { new { item_id = 11L, num = 99999L, locked = true } },
        });

        // A plugin that grants by replacing the list, exactly like limto-schemacraft does.
        using (var scope = f.Services.CreateScope())
        {
            var store = new AccountStore(scope.ServiceProvider.GetRequiredService<AppDbContext>());
            var account = (await store.GetOrCreateLocalAsync("local"))!;
            account.ItemList = AccountFields.Set(new List<AcquiredFromLostGlobalPieces>
            {
                new() { item_id = 20051, num = 3 },
            });
            await store.SaveAsync();
        }

        // What Program does before the account is served.
        using (var scope = f.Services.CreateScope())
        {
            var store = new AccountStore(scope.ServiceProvider.GetRequiredService<AppDbContext>());
            var account = (await store.GetOrCreateLocalAsync("local"))!;
            Assert.True(ItemLocks.Apply(account).Changed);
            await store.SaveAsync();
        }

        var items = AccountFields.Get<List<AcquiredFromLostGlobalPieces>>((await ReloadAsync(f)).ItemList)!;
        Assert.Equal(99999, items.Single(i => i.item_id == 11).num);
        Assert.Equal(3, items.Single(i => i.item_id == 20051).num);
    }

    [SkippableFact]
    public async Task MaxLevel_LevelsTheAccountAndEveryIdentity()
    {
        db.RequireDb();
        await using var f = NewFactory(db);
        var client = f.CreateClient();

        var resp = await client.PostAsJsonAsync("/dashboard/actions/max-level", new { });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var account = await ReloadAsync(f);
        Assert.Equal(200, Info(account).level);
        Assert.Equal(0, Info(account).exp);

        var personalities = AccountFields.Get<List<ResultPersonality>>(account.Personalities)!;
        Assert.NotEmpty(personalities);
        Assert.All(personalities, p => Assert.Equal(60, p.level));
    }

    [SkippableFact]
    public async Task UnlockAll_OwnsEveryEgoAndIdentity()
    {
        db.RequireDb();
        await using var f = NewFactory(db);
        var client = f.CreateClient();

        var resp = await client.PostAsJsonAsync("/dashboard/actions/unlock-all", new { });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var account = await ReloadAsync(f);

        var egos = AccountFields.Get<List<Ego>>(account.Egos)!;
        Assert.True(egos.Count > 50);
        Assert.All(egos, e => Assert.Equal(4, e.gacksung));

        var personalities = AccountFields.Get<List<ResultPersonality>>(account.Personalities)!;
        Assert.True(personalities.Count > 50);
        Assert.All(personalities, p =>
        {
            Assert.Equal(4, p.gacksung);
            Assert.Equal(60, p.level);
        });
    }

    [SkippableFact]
    public async Task AccountUpdate_RejectsANonObjectBody()
    {
        db.RequireDb();
        await using var f = NewFactory(db);

        var resp = await f.CreateClient().PostAsync("/dashboard/account/update",
            new StringContent("[1,2,3]", System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    // The plain HTML fallback page is gone; nothing may keep answering at its old addresses.
    [SkippableFact]
    public async Task AdminFallbackRoutes_AreGone()
    {
        db.RequireDb();
        await using var f = NewFactory(db);
        var client = f.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/admin")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.PostAsync("/admin/update", new FormUrlEncodedContent([]))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.PostAsJsonAsync("/admin/account.json", new { })).StatusCode);
    }
}

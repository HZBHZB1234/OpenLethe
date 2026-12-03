using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenLethe.Data;
using OpenLethe.Server;
using OpenLethe.Server.Wire;

// The local account-editing panel. No token, loopback-only, and it must be able to read AND
// write every field the model carries: name, level, EXP, stamina and the currency/cosmetic
// item rows, plus the bulk actions.
[Collection("db")]
public class AdminPanelTests(SqliteFixture db)
{
    private static DbWebAppFactory NewFactory(SqliteFixture db) => new(db.NewDbPath());

    private static HttpClient Raw(DbWebAppFactory f) =>
        f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

    private static async Task<Account> ReloadAsync(DbWebAppFactory f)
    {
        using var scope = f.Services.CreateScope();
        return (await new AccountStore(scope.ServiceProvider.GetRequiredService<AppDbContext>())
            .GetOrCreateLocalAsync("local"))!;
    }

    private static UserInfo Info(Account account) =>
        AccountFields.Get<UserInfo>(account.UserInfo) ?? new UserInfo();

    [SkippableFact]
    public async Task Page_ShowsTheAccountAndItsEditableFields()
    {
        db.RequireDb();
        await using var f = NewFactory(db);

        var resp = await f.CreateClient().GetAsync("/admin");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("text/html", resp.Content.Headers.ContentType?.MediaType);
        var html = await resp.Content.ReadAsStringAsync();
        foreach (var field in new[] { "name", "level", "exp", "stamina", "item_id_0", "Max level", "Unlock all" })
            Assert.Contains(field, html);
    }

    // The page is a form post, so exercise exactly what the browser sends.
    [SkippableFact]
    public async Task Update_WritesEveryFormField()
    {
        db.RequireDb();
        await using var f = NewFactory(db);

        var resp = await Raw(f).PostAsync("/admin/update", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["name"] = "Local Player",
                ["level"] = "42",
                ["exp"] = "777",
                ["stamina"] = "88",
                ["item_id_0"] = "2",
                ["item_num_0"] = "12345",
                ["item_id_1"] = "11",
                ["item_num_1"] = "99",
                ["item_id_2"] = "",
                ["item_num_2"] = "0",
            }));

        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        Assert.Equal("/admin?saved=1", resp.Headers.Location?.OriginalString);

        var account = await ReloadAsync(f);
        Assert.Equal("Local Player", account.Username);

        var info = Info(account);
        Assert.Equal(42, info.level);
        Assert.Equal(777, info.exp);
        Assert.Equal(88, info.stamina);

        var items = AccountFields.Get<List<AcquiredFromLostGlobalPieces>>(account.ItemList)!;
        Assert.Equal(2, items.Count);
        Assert.Equal(12345, items.Single(i => i.item_id == 2).num);
        Assert.Equal(99, items.Single(i => i.item_id == 11).num);
    }

    [SkippableFact]
    public async Task MaxLevel_LevelsTheAccountAndEveryIdentity()
    {
        db.RequireDb();
        await using var f = NewFactory(db);

        var resp = await Raw(f).PostAsync("/admin/action/max-level", new FormUrlEncodedContent([]));

        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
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

        var resp = await Raw(f).PostAsync("/admin/action/unlock-all", new FormUrlEncodedContent([]));

        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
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
    public async Task JsonApi_ReadsAndWritesTheSameFields()
    {
        db.RequireDb();
        await using var f = NewFactory(db);
        var client = f.CreateClient();

        var write = await client.PostAsJsonAsync("/admin/account.json", new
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

        var read = await client.GetAsync("/admin/account.json");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        using var doc = JsonDocument.Parse(await read.Content.ReadAsStringAsync());
        Assert.Equal(56, doc.RootElement.GetProperty("stamina").GetInt64());
        Assert.Equal(5000, doc.RootElement.GetProperty("items")[0].GetProperty("num").GetInt64());
    }

    [SkippableFact]
    public async Task JsonApi_RejectsANonObjectBody()
    {
        db.RequireDb();
        await using var f = NewFactory(db);

        var resp = await f.CreateClient().PostAsync("/admin/account.json",
            new StringContent("[1,2,3]", System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    // The name is stored in the database and rendered back; it must not inject markup.
    [SkippableFact]
    public async Task Name_IsHtmlEscapedOnThePage()
    {
        db.RequireDb();
        await using var f = NewFactory(db);

        await Raw(f).PostAsync("/admin/update", new FormUrlEncodedContent(
            new Dictionary<string, string> { ["name"] = "<script>alert(1)</script>" }));

        var html = await (await f.CreateClient().GetAsync("/admin")).Content.ReadAsStringAsync();

        Assert.DoesNotContain("<script>alert(1)</script>", html);
        Assert.Contains("&lt;script&gt;", html);
    }
}

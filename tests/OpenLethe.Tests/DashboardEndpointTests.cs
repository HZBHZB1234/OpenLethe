using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenLethe.Data;
using OpenLethe.Server;
using OpenLethe.Server.Auth;
using OpenLethe.Server.Wire;

/// Covers the /dashboard/* port of lethe-server/server/src/dashboard.rs. These routes carry no
/// game envelope and need no token: there is one local account, and a body `token` is only a
/// hint for WHICH account (tests use it to reach a row they created).
///
/// Each test gets its own database: the account is a singleton, so a shared one would leak the
/// egos/personalities one test merged into the next.
[Collection("db")]
public class DashboardEndpointTests(SqliteFixture db)
{
    private sealed class Client : IAsyncDisposable
    {
        public DbWebAppFactory Factory { get; init; } = null!;
        public HttpClient Http { get; init; } = null!;
        public string Jwt { get; init; } = "";

        public async ValueTask DisposeAsync() => await Factory.DisposeAsync();
    }

    private static Task<Client> NewClientAsync(SqliteFixture db)
    {
        var factory = new DbWebAppFactory(db.NewDbPath());
        using var scope = factory.Services.CreateScope();
        var jwt = scope.ServiceProvider.GetRequiredService<JwtService>().Mint("local");
        return Task.FromResult(new Client { Factory = factory, Http = factory.CreateClient(), Jwt = jwt });
    }

    private static async Task<Account> ReloadAsync(DbWebAppFactory f)
    {
        using var scope = f.Services.CreateScope();
        return (await new AccountStore(scope.ServiceProvider.GetRequiredService<AppDbContext>())
            .GetOrCreateLocalAsync("local"))!;
    }

    private static async Task<JsonElement> PostAsync(HttpClient c, string path, object body)
    {
        var resp = await c.PostAsJsonAsync(path, body);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    [SkippableFact]
    public async Task Egos_UpdateMergesByIdAndGetReturnsWrappedList()
    {
        db.RequireDb();
        await using var c = await NewClientAsync(db);

        // Base is the shipped default list (Rust seeds it at account creation).
        var baseline = (await PostAsync(c.Http, "/dashboard/egos", new { token = c.Jwt }))
            .GetProperty("list").GetArrayLength();
        Assert.True(baseline > 0);

        await PostAsync(c.Http, "/dashboard/egos/update", new
        {
            token = c.Jwt,
            list = new[] { new { ego_id = 1L, gacksung = 1L, acquire_time = "t1" } },
        });
        // Second call: one new id, one existing id with a changed field.
        var updated = await PostAsync(c.Http, "/dashboard/egos/update", new
        {
            token = c.Jwt,
            list = new[]
            {
                new { ego_id = 1L, gacksung = 4L, acquire_time = "t1" },
                new { ego_id = 2L, gacksung = 1L, acquire_time = "t2" },
            },
        });
        Assert.Equal(baseline + 2, updated.GetProperty("list").GetArrayLength());

        var got = await PostAsync(c.Http, "/dashboard/egos", new { token = c.Jwt });
        var egos = got.GetProperty("list").Deserialize<List<Ego>>(global::PacketJson.Options)!;
        Assert.Equal(baseline + 2, egos.Count);
        Assert.Equal(4, egos.Single(e => e.ego_id == 1).gacksung);

        var stored = AccountFields.Get<List<Ego>>((await ReloadAsync(c.Factory)).Egos)!;
        Assert.Equal(baseline + 2, stored.Count);
    }

    [SkippableFact]
    public async Task GetsReturnShippedDefaultsForAFreshAccount()
    {
        db.RequireDb();
        await using var c = await NewClientAsync(db);

        // Rust seeds both columns at account creation; OpenLethe fills them lazily, so
        // these routes must derive the defaults or the frontend sees an empty list.
        var egos = await PostAsync(c.Http, "/dashboard/egos", new { token = c.Jwt });
        Assert.True(egos.GetProperty("list").GetArrayLength() > 0);

        var personalities = await PostAsync(c.Http, "/dashboard/personalities", new { token = c.Jwt });
        Assert.True(personalities.GetProperty("list").GetArrayLength() > 0);
    }

    [SkippableFact]
    public async Task Personalities_UpdateMergesById()
    {
        db.RequireDb();
        await using var c = await NewClientAsync(db);

        var baseline = (await PostAsync(c.Http, "/dashboard/personalities", new { token = c.Jwt }))
            .GetProperty("list").GetArrayLength();
        Assert.True(baseline > 0);

        await PostAsync(c.Http, "/dashboard/personalities/update", new
        {
            token = c.Jwt,
            list = new[] { new { personality_id = 10101L, level = 1L } },
        });
        await PostAsync(c.Http, "/dashboard/personalities/update", new
        {
            token = c.Jwt,
            list = new[] { new { personality_id = 10101L, level = 45L } },
        });

        var got = await PostAsync(c.Http, "/dashboard/personalities", new { token = c.Jwt });
        var list = got.GetProperty("list").Deserialize<List<ResultPersonality>>(global::PacketJson.Options)!;
        // 10101 is a shipped id, so the edit merges in place rather than appending.
        Assert.Equal(baseline, list.Count);
        Assert.Equal(45, list.Single(p => p.personality_id == 10101L).level);
    }

    [SkippableFact]
    public async Task UserInfo_RoundTripsUnwrapped()
    {
        db.RequireDb();
        await using var c = await NewClientAsync(db);

        var updated = await PostAsync(c.Http, "/dashboard/userinfo/update", new
        {
            token = c.Jwt,
            userInfo = new { uid = 7L, level = 3L, exp = 900L, stamina = 20L },
        });
        Assert.Equal(7, updated.GetProperty("uid").GetInt64());

        var got = await PostAsync(c.Http, "/dashboard/userinfo", new { token = c.Jwt });
        Assert.Equal(3, got.GetProperty("level").GetInt64());
    }

    [SkippableFact]
    public async Task StoryDungeonAndStoryMd_RoundTripUnderDataField()
    {
        db.RequireDb();
        await using var c = await NewClientAsync(db);

        await PostAsync(c.Http, "/dashboard/storydungeon/update",
            new { token = c.Jwt, data = new { dungeonid = 11L } });
        var story = await PostAsync(c.Http, "/dashboard/storydungeon/get", new { token = c.Jwt });
        Assert.Equal(11, story.GetProperty("dungeonid").GetInt64());

        await PostAsync(c.Http, "/dashboard/storymirrordungeon/update",
            new { token = c.Jwt, data = new { dungeonid = 22L } });
        var smd = await PostAsync(c.Http, "/dashboard/storymirrordungeon/get", new { token = c.Jwt });
        Assert.Equal(22, smd.GetProperty("dungeonid").GetInt64());
    }

    [SkippableFact]
    public async Task MdReset_ClearsEveryDungeonColumnToSentinels()
    {
        db.RequireDb();
        await using var c = await NewClientAsync(db);

        await PostAsync(c.Http, "/dashboard/md/update",
            new { token = c.Jwt, saveInfo = new { dungeonId = 5L, idx = 2L } });
        await PostAsync(c.Http, "/dashboard/storydungeon/update",
            new { token = c.Jwt, data = new { dungeonid = 11L } });
        var beforeReset = await PostAsync(c.Http, "/dashboard/md/get", new { token = c.Jwt });
        Assert.Equal(5, beforeReset.GetProperty("dungeonId").GetInt64());

        var resp = await c.Http.PostAsJsonAsync("/dashboard/md/reset", new { token = c.Jwt });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var md = await PostAsync(c.Http, "/dashboard/md/get", new { token = c.Jwt });
        Assert.Equal(-1, md.GetProperty("dungeonId").GetInt64());
        Assert.Equal(-1, md.GetProperty("idx").GetInt64());
        Assert.Equal(-1, md.GetProperty("currentInfo").GetProperty("eid").GetInt64());

        var story = await PostAsync(c.Http, "/dashboard/storydungeon/get", new { token = c.Jwt });
        Assert.Equal(0, story.GetProperty("dungeonid").GetInt64());
        var smd = await PostAsync(c.Http, "/dashboard/storymirrordungeon/get", new { token = c.Jwt });
        Assert.Equal(-1, smd.GetProperty("dungeonid").GetInt64());

        Assert.Equal("{}", (await ReloadAsync(c.Factory)).RailwaySaveInfo);
    }

    [SkippableFact]
    public async Task IngameId_RoundTrips()
    {
        db.RequireDb();
        await using var c = await NewClientAsync(db);

        var updated = await PostAsync(c.Http, "/dashboard/ingameid/update", new { token = c.Jwt, ingameId = 4242 });
        Assert.Equal(4242, updated.GetProperty("ingameId").GetInt32());

        var got = await PostAsync(c.Http, "/dashboard/ingameid", new { token = c.Jwt });
        Assert.Equal(4242, got.GetProperty("ingameId").GetInt32());
        Assert.Equal(4242, (await ReloadAsync(c.Factory)).IngameId);
    }

    [SkippableFact]
    public async Task ChapterState_ResetIsUnclearedAndCompleteIsCleared()
    {
        db.RequireDb();
        await using var c = await NewClientAsync(db);

        await c.Http.PostAsJsonAsync("/dashboard/chapterstate/complete", new { token = c.Jwt });
        var done = AccountFields.Get<List<MainChapterState>>((await ReloadAsync(c.Factory)).ChapterState)!;
        Assert.NotEmpty(done);
        Assert.All(done.SelectMany(x => x.subcss).SelectMany(s => s.nss), n => Assert.Equal(2, n.ct));

        await c.Http.PostAsJsonAsync("/dashboard/chapterstate/reset", new { token = c.Jwt });
        var fresh = AccountFields.Get<List<MainChapterState>>((await ReloadAsync(c.Factory)).ChapterState)!;
        Assert.Equal(done.Count, fresh.Count);
        Assert.All(fresh.SelectMany(x => x.subcss).SelectMany(s => s.nss), n =>
        {
            Assert.Equal(0, n.ct);
            Assert.Equal(0, n.cn);
        });
    }

    [SkippableFact]
    public async Task PersonalitiesLocalize_ReturnsIdentitiesSortedWithSinnerId()
    {
        db.RequireDb();
        await using var c = await NewClientAsync(db);

        var resp = await c.Http.PostAsJsonAsync("/dashboard/personalities/localize", new { token = c.Jwt });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var list = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;

        Assert.True(list.GetArrayLength() > 100);
        var ids = list.EnumerateArray().Select(x => x.GetProperty("id").GetInt64()).ToList();
        Assert.Equal(ids.OrderBy(x => x), ids);

        var yiSang = list.EnumerateArray().First(x => x.GetProperty("id").GetInt64() == 10101);
        Assert.Equal("Yi Sang", yiSang.GetProperty("name").GetString());
        Assert.Equal(1, yiSang.GetProperty("sinner_id").GetInt64());
        Assert.False(yiSang.GetProperty("custom").GetBoolean());
    }

    // Upstream minted a short-lived token here and refused to mint one from another. There is
    // nothing to refresh now: any call returns the local account's token, with or without a body.
    [SkippableFact]
    public async Task EgosLocalize_CoversEveryOwnedEgo_WithItsSinner()
    {
        db.RequireDb();
        await using var c = await NewClientAsync(db);

        var owned = (await PostAsync(c.Http, "/dashboard/egos", new { token = c.Jwt }))
            .GetProperty("list").EnumerateArray()
            .Select(x => x.GetProperty("ego_id").GetInt64())
            .OrderBy(id => id)
            .ToList();

        var resp = await c.Http.PostAsJsonAsync("/dashboard/egos/localize", new { token = c.Jwt });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var rows = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;

        // One row per owned E.G.O, id-ordered - not one per localisation-table entry, which left the
        // ids no table names without a sinner and therefore ungroupable in the editor.
        Assert.Equal(owned, rows.EnumerateArray().Select(x => x.GetProperty("id").GetInt64()));
        Assert.All(rows.EnumerateArray(), row =>
        {
            var sinner = row.GetProperty("sinner_id").GetInt64();
            Assert.InRange(sinner, 1, 12);
        });
    }

    [SkippableFact]
    public async Task EgosLocalize_ReportsPerEgoMaxSyncLevelFromStaticData()
    {
        db.RequireDb();
        await using var c = await NewClientAsync(db);

        var resp = await c.Http.PostAsJsonAsync("/dashboard/egos/localize", new { token = c.Jwt });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var caps = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement
            .EnumerateArray()
            .ToDictionary(
                row => row.GetProperty("id").GetInt64(),
                row => row.GetProperty("max_gacksung").GetInt32());

        // A few early E.G.O rows carry maxEgoSyncLevel: 5 in the static ego table; the rest use
        // common-data's commonMaxEgoSyncLevel (4).
        Assert.Equal(5, caps[20102]); // Yi Sang - 4th Match Flame
        Assert.Equal(4, caps[20101]); // Yi Sang - base E.G.O
        Assert.All(caps.Values, cap => Assert.InRange(cap, 4, 5));
    }

    // A translation pack routinely lags a banner behind, and the panel used to print the newest
    // identities as bare ids. The merged table takes them from the official English one.
    [SkippableFact]
    public async Task PersonalitiesLocalize_NamesEveryOwnedIdentity()
    {
        db.RequireDb();
        await using var c = await NewClientAsync(db);

        var owned = (await PostAsync(c.Http, "/dashboard/personalities", new { token = c.Jwt }))
            .GetProperty("list").EnumerateArray()
            .Select(x => x.GetProperty("personality_id").GetInt64())
            .ToList();

        var resp = await c.Http.PostAsJsonAsync("/dashboard/personalities/localize", new { token = c.Jwt });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var named = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement
            .EnumerateArray()
            .Where(x => (x.GetProperty("title").GetString() ?? "").Length > 0)
            .Select(x => x.GetProperty("id").GetInt64())
            .ToHashSet();

        Assert.All(owned, id => Assert.Contains(id, named));
    }

    [SkippableFact]
    public async Task Languages_ReportTheUiDefaultAndWhereItCameFrom()
    {
        db.RequireDb();
        await using var c = await NewClientAsync(db);

        var body = await PostAsync(c.Http, "/dashboard/languages", new { token = c.Jwt });

        Assert.Contains(body.GetProperty("uiDefault").GetString(), new[] { "zh", "en" });
        Assert.Contains(body.GetProperty("uiDefaultSource").GetString(),
            new[] { "launcher", "auto", "system" });
        Assert.Contains(body.GetProperty("defaultSource").GetString(),
            new[] { "config", "english", "first", "none" });
        // The picker the front end builds still comes from these two lists.
        Assert.True(body.GetProperty("text").GetArrayLength() > 0);
        Assert.Equal(2, body.GetProperty("ui").GetArrayLength());
    }

    // Upstream minted a short-lived token here and refused to mint one from another. There is
    // nothing to refresh now: any call returns the local account's token, with or without a body.
    [SkippableFact]
    public async Task AuthToken_ReturnsALocalToken_ForAnyBody()    {
        db.RequireDb();
        await using var c = await NewClientAsync(db);

        foreach (var body in new object[] { new { }, new { token = c.Jwt }, new { token = "not.a.jwt" } })
        {
            var minted = await PostAsync(c.Http, "/dashboard/auth/token", body);
            var token = minted.GetProperty("token").GetString()!;
            Assert.False(string.IsNullOrEmpty(token));
            Assert.True(JwtService.TryReadSubjectUnverified(token, out _));
        }
    }

    // The token is optional: with none at all the route operates on the local account.
    [SkippableFact]
    public async Task WithoutAToken_TheLocalAccountIsUsed()
    {
        db.RequireDb();
        await using var c = await NewClientAsync(db);

        var got = await PostAsync(c.Http, "/dashboard/userinfo", new { });

        Assert.True(got.TryGetProperty("level", out _));
    }

    [SkippableFact]
    public async Task MalformedBody_Is400()
    {
        db.RequireDb();
        await using var c = await NewClientAsync(db);

        var malformed = await c.Http.PostAsync("/dashboard/egos",
            new StringContent("{", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
    }

    [SkippableFact]
    public async Task ServerInfos_IsServedWithoutAuth()
    {
        db.RequireDb();
        await using var c = await NewClientAsync(db);

        var resp = await c.Http.GetAsync("/serverinfos");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var list = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("windows", list[0].GetProperty("platform").GetString());
        Assert.True(list[0].GetProperty("enablePacketCrypt").GetBoolean());
    }
}

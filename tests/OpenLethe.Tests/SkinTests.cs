using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using OpenLethe.Resources;
using OpenLethe.Server.Defaults;

[Collection("db")]
public class SkinTests(SqliteFixture db)
{
    private static async Task<JsonElement> Post(HttpClient client, string op, object parameters)
    {
        using var response = await client.PostAsJsonAsync("/api/" + op, new { parameters });
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static int[] SkinIds(JsonElement updated, string key) =>
        updated.GetProperty(key).EnumerateArray().Select(row =>
        {
            Assert.Equal(2, row.EnumerateObject().Count());
            Assert.Equal(DefaultData.AcquireTime, row.GetProperty("regdate").GetString());
            return row.GetProperty("id").GetInt32();
        }).ToArray();

    [Fact]
    public async Task Login_GrantsEveryObtainableSkin_AndOnlyOwnableThemes()
    {
        await using var host = new DbWebAppFactory(db.NewDbPath());
        using var client = host.CreateClient();
        var updated = (await Post(client, "LoadUserDataAll", new { })).GetProperty("updated");
        var ids = SkinIds(updated, "personalitySkinList");
        var themes = SkinIds(updated, "userUISkinList");
        Assert.Contains(40501, ids); // event skin with no matching identity
        Assert.DoesNotContain(30501, ids); // combat-only transformation
        Assert.Contains(10001, themes);
        Assert.DoesNotContain(1, themes);
        Assert.Equal(StaticData.GetList<JsonElement>("static-data/skin/")
            .Where(r => !r.TryGetProperty("isAcquirable", out var v) || v.GetBoolean())
            .Select(r => r.GetProperty("skinId").GetInt32()).Where(id => id > 0).Distinct().Order(), ids);
        Assert.Equal(StaticData.GetList<JsonElement>("static-data/ui-skin/")
            .Where(r => r.TryGetProperty("isPossessable", out var v) && v.GetBoolean())
            .Select(r => r.GetProperty("id").GetInt32()).Where(id => id > 0).Distinct().Order(), themes);
    }

    [Fact]
    public async Task CraftRetry_IsIdempotent_AndDoesNotConsumeInventory()
    {
        await using var host = new DbWebAppFactory(db.NewDbPath());
        using var client = host.CreateClient();
        var before = (await Post(client, "LoadUserDataAll", new { })).GetProperty("updated");
        var items = before.GetProperty("itemList");
        var request = new { skinId = 10501, consumeItems = new[] { new { item_id = items[0].GetProperty("item_id").GetInt32(), num = 1 } } };
        for (var i = 0; i < 2; i++)
        {
            var reply = await Post(client, "CreatePersonalitySkin", request);
            Assert.Equal(10501, Assert.Single(SkinIds(reply.GetProperty("updated"), "personalitySkinList")));
        }
        using var invalid = await client.PostAsJsonAsync("/api/CreatePersonalitySkin", new { parameters = new { skinId = 30501 } });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var after = (await Post(client, "LoadUserDataAll", new { })).GetProperty("updated");
        Assert.Equal(items.GetRawText(), after.GetProperty("itemList").GetRawText());
        Assert.Equal(SkinIds(before, "personalitySkinList"), SkinIds(after, "personalitySkinList"));
    }

    [Fact]
    public async Task Formation_EchoesAndReloadsTheChosenSkin_AfterRestart()
    {
        var path = db.NewDbPath();
        static int Selected(JsonElement packet) => packet.GetProperty("updated").GetProperty("formationList")[0]
            .GetProperty("formationDetails")[0].GetProperty("skinId").GetInt32();
        await using (var host = new DbWebAppFactory(path))
        {
            using var client = host.CreateClient();
            var detail = new { personalityId = 10508, egos = new[] { 20501 }, isParticipated = true, participationOrder = 1, skinId = 40501 };
            var formation = new { id = 5, formationDetails = new[] { detail }, formationNameFormat = Array.Empty<object>() };
            Assert.Equal(40501, Selected(await Post(client, "UpdateFormation", new { formation })));
        }
        await using var reopened = new DbWebAppFactory(path);
        using var next = reopened.CreateClient();
        var login = await Post(next, "LoadUserDataAll", new { });
        Assert.Equal(40501, Selected(login));
        Assert.Contains(40501, SkinIds(login.GetProperty("updated"), "personalitySkinList"));
    }

    [Fact]
    public async Task MirrorDungeon_ChangesJustTheRequestedSkins_AndPersistsReset()
    {
        await using var host = new DbWebAppFactory(db.NewDbPath());
        using var client = host.CreateClient();
        static object Slot(int pid, int skinId, int pervPersonalityId = -1) =>
            new { pervPersonalityId, nextPersonalityId = pid, skinId, egos = Array.Empty<object>() };
        static JsonElement Current(JsonElement r) => r.GetProperty("result").GetProperty("saveInfo").GetProperty("currentInfo");
        static int[] Skins(JsonElement units) => units.EnumerateArray().Select(u => u.GetProperty("sid").GetInt32()).ToArray();
        await Post(client, "EnterMirrorDungeon", new { dungeonid = 8, idx = 0 });
        var start = Current(await Post(client, "SelectFormationMirrorDungeon",
            new { formation = new[] { Slot(10508, 40501), Slot(10102, 10101) } }));
        Assert.Equal(new[] { 40501, 10101 }, Skins(start.GetProperty("dul")));

        const string change = "ChangeFormationSkinMirrorDungeon";
        var reply = await Post(client, change, new { formation = new[] { Slot(10508, 0) } });
        Assert.Equal(new[] { 0, 10101 }, Skins(reply.GetProperty("result").GetProperty("dungeonUnitList")));
        Assert.Empty(SkinIds(reply.GetProperty("updated"), "personalitySkinList"));
        using var invalid = await client.PostAsJsonAsync("/api/" + change,
            new { parameters = new { formation = new[] { Slot(10508, 40501), Slot(10102, 40501) } } });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var resume = Current(await Post(client, "ReEnterMirrorDungeon", new { }));
        Assert.Equal(new[] { 0, 10101 }, Skins(resume.GetProperty("dul")));
        Assert.Equal(start.GetProperty("cost").GetInt64(), resume.GetProperty("cost").GetInt64());
        Assert.Equal(start.GetProperty("shop").GetRawText(), resume.GetProperty("shop").GetRawText());

        var batch = await Post(client, change, new { formation = new[] { Slot(10102, 0), Slot(10508, 10501) } });
        Assert.Equal(new[] { 10501, 0 }, Skins(batch.GetProperty("result").GetProperty("dungeonUnitList")));

        var swap = await Post(client, "PurchaseFormationMirrorDungeon",
            new { formation = new[] { Slot(10502, 40501, 10508) } });
        Assert.Equal(new[] { 40501, 0 }, Skins(swap.GetProperty("result").GetProperty("dungeonUnitList")));
    }
}

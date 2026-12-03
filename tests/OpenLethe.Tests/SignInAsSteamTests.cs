using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenLethe.Data;

// /login/SignInAsSteam is the game's own login packet. It used to verify the token it was
// handed; now it resolves the fixed local account and echoes the token back as the auth code.
// Nothing it is sent can reject the client, because rejecting strands the game on its login
// screen and there is no second account to fall back to.
[Collection("db")]
public class SignInAsSteamTests(SqliteFixture db)
{
    private static string HexEncode(string s) =>
        Convert.ToHexString(Encoding.UTF8.GetBytes(s)).ToLowerInvariant();

    private static object Body(string? steamToken) => new
    {
        userAuth = new { uid = 0, dbid = 0, authCode = "", version = "1", synchronousDataVersion = 0 },
        parameters = new
        {
            steamToken = steamToken ?? "",
            version = "1",
            deviceModel = "pc",
            deviceLanguage = "en",
        },
    };

    [SkippableFact]
    public async Task SignInAsSteam_ReturnsTheLocalAccountUid_AndTheAuthCode()
    {
        db.RequireDb();
        await using var factory = new DbWebAppFactory(db.NewDbPath());
        var client = factory.CreateClient();

        var token = "opaque-token-from-the-client";
        int ingameId;
        using (var scope = factory.Services.CreateScope())
        {
            var account = await new AccountStore(scope.ServiceProvider.GetRequiredService<AppDbContext>())
                .GetOrCreateLocalAsync("local");
            ingameId = account!.IngameId;
        }

        var resp = await client.PostAsJsonAsync("/login/SignInAsSteam", Body(HexEncode(token)));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var result = doc.RootElement.GetProperty("result");
        Assert.Equal(token, result.GetProperty("userAuth").GetProperty("auth_code").GetString());
        Assert.Equal(ingameId, result.GetProperty("userAuth").GetProperty("uid").GetInt64());
    }

    // A token the server did not mint, or one that is not hex, used to be a 400. It is accepted
    // now (the account is decided locally); a usable auth code is minted when the token is junk.
    [SkippableFact]
    public async Task SignInAsSteam_AcceptsANonHexToken()
    {
        db.RequireDb();
        await using var factory = new DbWebAppFactory(db.NewDbPath());

        var resp = await factory.CreateClient()
            .PostAsJsonAsync("/login/SignInAsSteam", Body("zzzz-not-hex"));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var authCode = doc.RootElement.GetProperty("result")
            .GetProperty("userAuth").GetProperty("auth_code").GetString();
        Assert.False(string.IsNullOrEmpty(authCode));
    }

    [SkippableFact]
    public async Task SignInAsSteam_WithoutAParametersEnvelope_StillSucceeds()
    {
        db.RequireDb();
        await using var factory = new DbWebAppFactory(db.NewDbPath());

        var resp = await factory.CreateClient().PostAsJsonAsync("/login/SignInAsSteam", Body(null));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [SkippableFact]
    public async Task StaticLoginRoute_IsRegistered()
    {
        db.RequireDb();
        await using var factory = new DbWebAppFactory(db.NewDbPath());

        var body = new
        {
            userAuth = new { uid = 0, dbid = 0, authCode = "", version = "1", synchronousDataVersion = 0 },
            parameters = new { },
        };
        var resp = await factory.CreateClient().PostAsJsonAsync("/login/CheckClientVersion", body);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenLethe.Server.Auth;

/// The artwork source setting: where the panel fetches its pictures from.
///
/// It round-trips through the server (data/settings.json beside the save database) so the choice
/// survives a browser profile, unlike the UI language, which stays browser-local.
[Collection("db")]
public class DashboardSettingsTests(SqliteFixture db)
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

    private static async Task<JsonElement> PostAsync(HttpClient client, string path, object body)
    {
        var resp = await client.PostAsJsonAsync(path, body);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    [Fact]
    public async Task Settings_DefaultToAuto()
    {
        await using var client = await NewClientAsync(db);

        var body = await PostAsync(client.Http, "/dashboard/settings", new { token = client.Jwt });

        Assert.Equal("auto", body.GetProperty("artSource").GetString());
        Assert.False(body.GetProperty("artSourcePinned").GetBoolean());
    }

    [Fact]
    public async Task Settings_RoundTripThroughTheUpdateRoute()
    {
        await using var client = await NewClientAsync(db);

        foreach (var value in new[] { "local", "mirror", "off", "auto" })
        {
            var updated = await PostAsync(client.Http, "/dashboard/settings/update",
                new { token = client.Jwt, artSource = value });
            Assert.Equal(value, updated.GetProperty("artSource").GetString());

            var current = await PostAsync(client.Http, "/dashboard/settings", new { token = client.Jwt });
            Assert.Equal(value, current.GetProperty("artSource").GetString());
        }
    }

    [Fact]
    public async Task Settings_RejectAnUnknownValue_AndFallBackToAuto()
    {
        await using var client = await NewClientAsync(db);
        await PostAsync(client.Http, "/dashboard/settings/update", new { token = client.Jwt, artSource = "local" });

        var body = await PostAsync(client.Http, "/dashboard/settings/update",
            new { token = client.Jwt, artSource = "nonsense" });

        Assert.Equal("auto", body.GetProperty("artSource").GetString());
    }
}

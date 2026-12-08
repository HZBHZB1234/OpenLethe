using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

// Authentication is gone, not just disabled: no request may be rejected for a missing, expired,
// foreign or malformed token, and nothing is rate limited. These replace the old middleware and
// auth-hardening tests.
public class NoAuthTests : IClassFixture<NoAuthTests.Factory>
{
    public sealed class Factory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder b)
        {
            TestHost.UseIsolatedDb(b);
            b.UseSetting("Auth:JwtSecret", "no-auth-test-secret-no-auth-test-secret-1234");
        }
    }

    private readonly Factory _f;
    public NoAuthTests(Factory f) => _f = f;

    private static object Body(string authCode) => new
    {
        userAuth = new { uid = 1, dbid = 1, authCode, version = "1", synchronousDataVersion = 0 },
        parameters = new { },
    };

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("a.b.c")]
    public async Task ProtectedApiRoute_AcceptsAnyOrNoToken(string authCode)
    {
        var resp = await _f.CreateClient().PostAsJsonAsync("/api/AcquireAttendanceReward", Body(authCode));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    // Even an envelope-less request reaches the route: the game client always sends one, but a
    // curl smoke test does not, and the old middleware 400'd it.
    [Fact]
    public async Task GameRoute_WithoutAnEnvelope_IsNotRejected()
    {
        var resp = await _f.CreateClient().PostAsync("/api/AcquireAttendanceReward",
            new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    // The route itself still validates its input: this is the handler's 400, not the auth layer's.
    [Fact]
    public async Task GameRoute_WithUnparseableBody_Is400()
    {
        var resp = await _f.CreateClient().PostAsync("/api/AcquireAttendanceReward",
            new StringContent("{not json", System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    // An unrouted path is a routing 404 - never a 400 "malformed packet" from a middleware.
    // "/" is not in this list: it redirects to the save editor (MapDashboardFrontend), which is
    // the one intentional non-404 at the root.
    [Theory]
    [InlineData("/api/NoSuchEndpoint")]
    [InlineData("/definitely/not/a/route")]
    public async Task UnroutedPaths_Are404(string path)
    {
        Assert.Equal(HttpStatusCode.NotFound, (await _f.CreateClient().GetAsync(path)).StatusCode);
    }

    // "127.0.0.1:<port>/" is what a player types to find the save editor; it must land on it.
    [Fact]
    public async Task RootPath_RedirectsToTheSaveEditor()
    {
        var client = _f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });

        var resp = await client.GetAsync("/");

        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        Assert.Equal("/dashboard", resp.Headers.Location?.ToString());
    }

    [Fact]
    public async Task LoginRoutes_NeedNoToken()
    {
        var resp = await _f.CreateClient().PostAsJsonAsync("/login/CheckClientVersion", Body(""));

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    // The limiter that rejected the 601st /auth call in a minute is gone with the deployment.
    [Fact]
    public async Task AuthRoutes_AreNotRateLimited()
    {
        var client = _f.CreateClient();

        for (var i = 0; i < 25; i++)
        {
            var resp = await client.PostAsJsonAsync("/auth/login", new { username = "" });
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
    }

    // No token required anywhere: the dashboard picks the local account when none is given.
    [Fact]
    public async Task Dashboard_NeedsNoToken()
    {
        var resp = await _f.CreateClient().PostAsJsonAsync("/dashboard/auth/token", new { });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("token").GetString()));
    }

    [Fact]
    public async Task Health_IsPlainOk()
    {
        Assert.Equal("ok", await _f.CreateClient().GetStringAsync("/health"));
    }
}


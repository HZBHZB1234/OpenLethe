using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenLethe.Server.Auth;

// The /auth/* surface is shape-compatible with the closed-source client plugin and its
// launcher, but every route now succeeds immediately: there is no Discord, no captcha, no
// session validation and no rejection path. These pin the shapes the plugin calls.
[Collection("db")]
public class AuthEndpointsTests(SqliteFixture db)
{
    private DbWebAppFactory NewFactory() => new(db.NewDbPath());

    private static string? Location(HttpResponseMessage r) =>
        r.Headers.TryGetValues("Location", out var v) ? v.Single() : null;

    [SkippableFact]
    public async Task GetLogin_WithSessionId_ReturnsToken_AndPlantsTheCookie()
    {
        db.RequireDb();
        await using var f = NewFactory();
        var client = f.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });
        var session = Guid.NewGuid().ToString("N");

        var resp = await client.GetAsync($"/auth/login?session_id={session}");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var token = doc.RootElement.GetProperty("token").GetString();
        Assert.False(string.IsNullOrEmpty(token));
        Assert.Equal(session, doc.RootElement.GetProperty("session_id").GetString());

        // The token names the fixed local account.
        Assert.True(JwtService.TryReadSubjectUnverified(token!, out var sub));
        Assert.Equal(f.Services.GetRequiredService<LocalUser>().Id, sub);

        Assert.Contains(resp.Headers.GetValues("Set-Cookie"),
            c => c.StartsWith($"session_id={session}") && c.Contains("httponly", StringComparison.OrdinalIgnoreCase));
    }

    // The launcher opens this in a browser and keeps polling; showing JSON there would work but
    // look broken, so the launcher leg still gets the page upstream showed.
    [SkippableFact]
    public async Task GetLogin_LauncherFlow_ReturnsTheLandingPage()
    {
        db.RequireDb();
        await using var f = NewFactory();
        var client = f.CreateClient();

        var resp = await client.GetAsync($"/auth/login?session_id={Guid.NewGuid():N}&launcher=true");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("text/html", resp.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Logged in", await resp.Content.ReadAsStringAsync());
    }

    // A missing session_id used to redirect to the (now gone) frontend; it must still answer.
    [SkippableFact]
    public async Task GetLogin_WithoutSessionId_StillReturnsAToken()
    {
        db.RequireDb();
        await using var f = NewFactory();

        var resp = await f.CreateClient().GetAsync("/auth/login");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("token").GetString()));
    }

    // Upstream validated the session id (ASCII, 20..60 chars) and 400'd otherwise. A short or
    // non-ASCII one must now work: the launcher is the only caller and it must not be rejected.
    [Theory]
    [InlineData("short")]
    [InlineData("0123456789012345678901234567890123456789012345678901234567890123")]
    [InlineData("nonascii-\u00e9\u00e9\u00e9\u00e9")]
    public async Task GetLogin_AnySessionId_IsAccepted(string session)
    {
        await using var f = NewFactory();

        var resp = await f.CreateClient()
            .GetAsync($"/auth/login?session_id={Uri.EscapeDataString(session)}");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [SkippableFact]
    public async Task PostLogin_IgnoredUsername_ReturnsToken()
    {
        db.RequireDb();
        await using var f = NewFactory();
        var client = f.CreateClient();

        foreach (var body in new object[] { new { username = "someone" }, new { username = "" } })
        {
            var resp = await client.PostAsJsonAsync("/auth/login", body);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("token").GetString()));
        }
    }

    // The submit legs acknowledge a handoff. Upstream 400'd without a session cookie.
    [SkippableFact]
    public async Task SubmitLegs_Acknowledge_WithoutACookieOrBody()
    {
        db.RequireDb();
        await using var f = NewFactory();
        var client = f.CreateClient();

        foreach (var path in new[] { "/auth/login/submit", "/auth/token/submit" })
        {
            var resp = await client.PostAsync(path, JsonContent.Create(new { token = "whatever" }));
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
        }
    }

    // The launcher's poll: it must never 404 (upstream's answer until the browser leg finished),
    // because the launcher treats that as a fatal login failure.
    [SkippableFact]
    public async Task TokenPoll_UnknownSession_MintsAToken_RatherThan404()
    {
        db.RequireDb();
        await using var f = NewFactory();

        var resp = await f.CreateClient()
            .PostAsJsonAsync("/auth/token/poll", new { session_id = Guid.NewGuid().ToString("N") });

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("token").GetString()));
    }

    [SkippableFact]
    public async Task TokenPoll_ReturnsTheTokenParkedByTheLoginLeg()
    {
        db.RequireDb();
        await using var f = NewFactory();
        var client = f.CreateClient();
        var session = Guid.NewGuid().ToString("N");

        var login = await client.GetAsync($"/auth/login?session_id={session}");
        using var loginDoc = JsonDocument.Parse(await login.Content.ReadAsStringAsync());
        var parked = loginDoc.RootElement.GetProperty("token").GetString();

        var poll = await client.PostAsJsonAsync("/auth/token/poll", new { session_id = session });

        Assert.Equal(HttpStatusCode.OK, poll.StatusCode);
        using var pollDoc = JsonDocument.Parse(await poll.Content.ReadAsStringAsync());
        Assert.Equal(parked, pollDoc.RootElement.GetProperty("token").GetString());
    }

    [SkippableFact]
    public async Task Authorized_ReturnsAToken_WithoutAnyOAuthCode()
    {
        db.RequireDb();
        await using var f = NewFactory();

        var resp = await f.CreateClient().GetAsync("/auth/authorized?code=none&state=none");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("token").GetString()));
    }

    // Discord OAuth is gone rather than stubbed: nothing links to it any more.
    [SkippableFact]
    public async Task DiscordRoutes_AreGone()
    {
        db.RequireDb();
        await using var f = NewFactory();

        Assert.Equal(HttpStatusCode.NotFound, (await f.CreateClient().GetAsync("/auth/discord")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await f.CreateClient().PostAsJsonAsync("/auth/captcha", new { token = "x" })).StatusCode);
    }

    // /misc/avatar used to call Discord with the token. It is gone; the client never calls it.
    [SkippableFact]
    public async Task AvatarRoute_IsGone()
    {
        db.RequireDb();
        await using var f = NewFactory();

        var resp = await f.CreateClient().PostAsJsonAsync("/misc/avatar", new { token = "x" });

        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
    }
}

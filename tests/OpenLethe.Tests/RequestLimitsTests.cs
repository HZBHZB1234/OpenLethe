using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

// Rust wraps the whole app in TimeoutLayer(15s). The launcher-payload routes opt out because
// they stream multi-megabyte files, and a 15s handler budget is not a download budget.
//
// The upstream-facing half of this file (Discord stub + hung-upstream 504) went away with the
// Discord integration: there is no outbound call on the request path any more to hang.
public class RequestLimitsTests
{
    private sealed class Factory(double timeoutSeconds) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder b)
        {
            TestHost.UseIsolatedDb(b);
            b.UseSetting("Auth:JwtSecret", "limits-test-secret-limits-test-secret-limits!");
            b.UseSetting("REQUEST_TIMEOUT_SECONDS", timeoutSeconds.ToString());
        }
    }

    [Fact]
    public async Task ModFileRoutes_AreExemptFromTheTimeout()
    {
        using var f = new Factory(timeoutSeconds: 1);

        // noticeMeta.json needs no file on disk and no upstream call, so a 504 here
        // could only come from the timeout policy applying where it should not.
        var resp = await f.CreateClient().GetAsync("/noticeMeta.json");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task OrdinaryRequests_AreUnaffected()
    {
        using var f = new Factory(timeoutSeconds: 15);

        Assert.Equal("ok", await f.CreateClient().GetStringAsync("/health"));
    }
}

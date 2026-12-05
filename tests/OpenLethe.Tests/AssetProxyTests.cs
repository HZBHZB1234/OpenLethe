using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

// The asset proxy hands a live upstream body to the framework, which writes it after the handler
// has returned: nothing the proxy owns may be released before the copy finishes, and everything
// must be released afterwards. There was no test for /portablelethe/aa at all, and the upstream is
// faked so this stays offline.
public class AssetProxyTests
{
    private static readonly byte[] Payload = "bundle-bytes"u8.ToArray();

    private sealed class UpstreamHandler : HttpMessageHandler
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// Completes once the upstream response (and the connection it holds) is disposed.
        public Task Released => _released.Task;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = new TrackingStream(Payload, () => _released.TrySetResult());
            var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) };
            res.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return Task.FromResult(res);
        }
    }

    private sealed class TrackingStream(byte[] payload, Action onDispose) : MemoryStream(payload, writable: false)
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing) onDispose();
            base.Dispose(disposing);
        }
    }

    private sealed class Factory(UpstreamHandler upstream) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder b)
        {
            TestHost.UseIsolatedDb(b);
            b.UseSetting("Auth:JwtSecret", "asset-proxy-test-secret-asset-proxy-test-secret");
            b.ConfigureTestServices(s =>
                s.AddHttpClient("AssetProxy").ConfigurePrimaryHttpMessageHandler(() => upstream));
        }
    }

    [Fact]
    public async Task ProxiedBody_IsCopied_ThenTheUpstreamIsReleased()
    {
        var upstream = new UpstreamHandler();
        using var f = new Factory(upstream);
        using var client = f.CreateClient();

        var resp = await client.GetAsync("/portablelethe/aa/download.limbuscompanycdn.org/bundles/aa.bundle");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("application/octet-stream", resp.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Payload, await resp.Content.ReadAsByteArrayAsync());
        // Disposal happens at the end of the framework's write, which can trail the client's read.
        await upstream.Released.WaitAsync(TimeSpan.FromSeconds(10));
    }
}

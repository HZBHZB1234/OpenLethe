using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using OpenLethe.Server.Handlers;

// The catalog hash and the two patch manifests are asked for on every launch, and each request used
// to cost a CDN round trip (measured 1.2-3.3 s; the catalog bin 7.3 s). They are now cached with a
// freshness window. These pin the four answers that matter: fresh cache, expired cache, upstream
// down, and the size limit that used to drop the 6 MB catalog bin on the floor.
public class AssetProxyCacheTests : IDisposable
{
    private readonly string _cacheDir = Path.Combine(
        Path.GetTempPath(), "ol-aacache-" + Guid.NewGuid().ToString("N")[..8]);

    public AssetProxyCacheTests() => Directory.CreateDirectory(_cacheDir);

    public void Dispose()
    {
        AssetFiles.ResetForTests(_cacheDir);
        try
        {
            if (Directory.Exists(_cacheDir)) Directory.Delete(_cacheDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class CountingUpstream : HttpMessageHandler
    {
        public int Calls;
        public bool Failing;
        public byte[] Body = "upstream-bytes"u8.ToArray();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (Failing) throw new HttpRequestException("upstream is down");

            var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Body) };
            res.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return Task.FromResult(res);
        }
    }

    private sealed class Factory(
        CountingUpstream upstream,
        string cacheDir,
        string ttlSeconds,
        string prefetch = "off",
        string? gameDir = null) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder b)
        {
            TestHost.UseIsolatedDb(b);
            b.UseSetting("Auth:JwtSecret", "asset-cache-test-secret-asset-cache-test-secret");
            b.UseSetting("AssetCacheDir", cacheDir);
            b.UseSetting("AssetCacheTtlSeconds", ttlSeconds);
            b.UseSetting("AssetPrefetch", prefetch);
            if (gameDir is not null) b.UseSetting("LIMBUS_GAME_DIR", gameDir);
            b.ConfigureTestServices(s =>
                s.AddHttpClient("AssetProxy").ConfigurePrimaryHttpMessageHandler(() => upstream));
        }
    }

    private const string HashUrl = "/portablelethe/aa/s20260101_build/catalog_S1.hash";
    private const string FmodUrl = "/portablelethe/aa/f20260101_build/Assets/Sound/FmodPatchInfo.json";

    [Fact]
    public async Task FreshCache_IsServedWithoutAskingTheCdnAgain()
    {
        var upstream = new CountingUpstream();
        using var f = new Factory(upstream, _cacheDir, "600");
        using var client = f.CreateClient();

        var first = await client.GetAsync(HashUrl);
        var second = await client.GetAsync(HashUrl);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(await first.Content.ReadAsByteArrayAsync(), await second.Content.ReadAsByteArrayAsync());
        Assert.Equal(1, upstream.Calls);
    }

    [Fact]
    public async Task ZeroTtl_RestoresFetchingEveryTime()
    {
        var upstream = new CountingUpstream();
        using var f = new Factory(upstream, _cacheDir, "0");
        using var client = f.CreateClient();

        await client.GetAsync(HashUrl);
        await client.GetAsync(HashUrl);

        Assert.Equal(2, upstream.Calls);
    }

    [Fact]
    public async Task CopyFetchedEarlierThisLaunch_SurvivesTheTtl()
    {
        // The launch can be slow: the prefetch arms the cache at server start, the player may only
        // reach the login page minutes later. A one-second window makes the TTL run out while the
        // request still belongs to the same launch - which is exactly the 2026-12-12 incident.
        var upstream = new CountingUpstream();
        using var f = new Factory(upstream, _cacheDir, "1");
        using var client = f.CreateClient();

        await client.GetAsync(HashUrl);
        await Task.Delay(1500);
        var second = await client.GetAsync(HashUrl);

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        // Before the launch rule this was 2, and the login page paid a CDN round trip for a file
        // this very process had already fetched.
        Assert.Equal(1, upstream.Calls);
    }

    [Fact]
    public void WrittenByThisLaunch_SeparatesAnOlderCopy_AndTheTtlStillBoundsIt()
    {
        var root = Path.Combine(_cacheDir, "files", "launch-check");
        Directory.CreateDirectory(root);

        var armed = Path.Combine(root, "armed.bin");
        File.WriteAllBytes(armed, [1, 2, 3]);
        Assert.True(AssetFiles.WrittenByThisLaunch(armed));

        var older = Path.Combine(root, "older.bin");
        File.WriteAllBytes(older, [1, 2, 3]);
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddDays(-2));
        Assert.False(AssetFiles.WrittenByThisLaunch(older));

        // A 1 ms window: the launch copy answers anyway, the copy an earlier process left behind
        // does not - that asymmetry is the whole change.
        Assert.True(AssetFiles.IsFresh(armed, TimeSpan.FromMilliseconds(1)));
        Assert.False(AssetFiles.IsFresh(older, TimeSpan.FromMilliseconds(1)));
    }

    [Fact]
    public async Task ExpiredCache_IsReplayed_WhenTheUpstreamIsDown()
    {
        var upstream = new CountingUpstream();
        using var f = new Factory(upstream, _cacheDir, "0");
        using var client = f.CreateClient();

        var warm = await client.GetAsync(FmodUrl);
        Assert.Equal(HttpStatusCode.OK, warm.StatusCode);
        var original = await warm.Content.ReadAsByteArrayAsync();

        upstream.Failing = true;
        var offline = await client.GetAsync(FmodUrl);

        // The TTL is off, so the proxy does try the CDN - and answers with the copy it kept rather
        // than a 502. This is the fully-offline second launch.
        Assert.Equal(HttpStatusCode.OK, offline.StatusCode);
        Assert.Equal(original, await offline.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task CatalogBin_LargerThanTheSmallFileLimit_IsStillCached()
    {
        var upstream = new CountingUpstream { Body = new byte[6 * 1024 * 1024] };
        using var f = new Factory(upstream, _cacheDir, "600");
        using var client = f.CreateClient();

        const string binUrl = "/portablelethe/aa/s20260101_build/catalog_S1.bin";
        var first = await client.GetAsync(binUrl);
        var second = await client.GetAsync(binUrl);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(6 * 1024 * 1024, (await second.Content.ReadAsByteArrayAsync()).Length);
        // With the old 4 MB limit the copy was never stored, so this was 2.
        Assert.Equal(1, upstream.Calls);
    }

    [Fact]
    public async Task PatchManifests_AreRecorded_SoTheNextLaunchCanWarmThem()
    {
        var upstream = new CountingUpstream();
        using var f = new Factory(upstream, _cacheDir, "600");
        using var client = f.CreateClient();

        await client.GetAsync(FmodUrl);

        var seen = AssetFiles.Seen(_cacheDir, "fmod");
        Assert.NotNull(seen);
        Assert.Equal("f20260101_build/Assets/Sound/FmodPatchInfo.json", seen!.Value.Rel);
        Assert.Equal("https://download.limbuscompanycdn.org", seen.Value.Origin);
    }

    [Fact]
    public async Task Prefetch_WarmsWhatTheLastLaunchAskedFor()
    {
        // A previous launch asked for the FMOD manifest; that is the record the prefetcher replays.
        AssetFiles.Record(_cacheDir, "fmod", "f20260101_build/Assets/Sound/FmodPatchInfo.json",
            "https://downloadfmod.limbuscompanycdn.org");

        var upstream = new CountingUpstream();
        using var f = new Factory(upstream, _cacheDir, "600", prefetch: "on");
        using var client = f.CreateClient();
        await client.GetAsync("/health");

        var cacheRoot = Path.Combine(_cacheDir, "files", "f20260101_build", "Assets", "Sound", "FmodPatchInfo.json");
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && !File.Exists(cacheRoot))
            await Task.Delay(100);

        Assert.True(File.Exists(cacheRoot), "the prefetcher should have written the manifest into the cache");
        Assert.True(upstream.Calls >= 1);
    }
}

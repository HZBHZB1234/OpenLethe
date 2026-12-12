using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenLethe.Server.Handlers;

// The community distribution promises one thing about this server: with AssetFetchMode=private it
// never reaches Project Moon. The old code could not keep that promise, because its fallback built
// `https://{host}` out of the request path - which is exactly the two patch-manifest buckets
// (downloadfmod / downloadcommon) that the community mirror does not carry.
//
// So these pin the three properties the promise needs:
//   - every bucket resolves to the configured mirror, never to an official host;
//   - a misconfigured private session refuses to start instead of silently running as `cdn`;
//   - the info endpoint reports what was resolved (the client checks it before letting the game run).
public class AssetUpstreamPrivateModeTests : IDisposable
{
    private readonly string _cacheDir = Path.Combine(
        Path.GetTempPath(), "ol-private-" + Guid.NewGuid().ToString("N")[..8]);

    public AssetUpstreamPrivateModeTests() => Directory.CreateDirectory(_cacheDir);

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

    private sealed class RecordingUpstream : HttpMessageHandler
    {
        private readonly List<string> _urls = new();

        public IReadOnlyList<string> Urls
        {
            get { lock (_urls) return _urls.ToArray(); }
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (_urls) _urls.Add(request.RequestUri!.ToString());

            var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("bytes"u8.ToArray()) };
            res.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return Task.FromResult(res);
        }
    }

    private sealed class Factory(RecordingUpstream upstream, string cacheDir, params (string Key, string Value)[] settings)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder b)
        {
            TestHost.UseIsolatedDb(b);
            b.UseSetting("Auth:JwtSecret", "asset-private-test-secret-asset-private-test-secret");
            b.UseSetting("AssetCacheDir", cacheDir);
            b.UseSetting("AssetCacheTtlSeconds", "0");
            b.UseSetting("AssetPrefetch", "off");
            foreach (var (key, value) in settings) b.UseSetting(key, value);

            b.ConfigureTestServices(s =>
                s.AddHttpClient("AssetProxy").ConfigurePrimaryHttpMessageHandler(() => upstream));
        }
    }

    private const string FmodUrl =
        "/portablelethe/aa/downloadfmod.limbuscompanycdn.org/f20260101_build/Assets/Sound/FmodPatchInfo.json";

    private const string MainUrl = "/portablelethe/aa/download.limbuscompanycdn.org/s20260101_build/catalog_S1.hash";

    private static (string, string)[] Private() =>
    [
        ("AssetFetchMode", "private"),
        ("AssetCdnBase", "https://assets.example.test"),
    ];

    [Fact]
    public async Task PrivateMode_SendsAnUnmappedBucketToTheConfiguredBase_NotToTheOfficialHost()
    {
        var upstream = new RecordingUpstream();
        using var f = new Factory(upstream, _cacheDir, Private());
        using var client = f.CreateClient();

        var resp = await client.GetAsync(FmodUrl);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var url = Assert.Single(upstream.Urls);
        Assert.StartsWith("https://assets.example.test/f20260101_build/", url);
        Assert.DoesNotContain("limbuscompanycdn.org", url);
    }

    [Fact]
    public async Task PrivateMode_UsesTheBucketMap_WhenOneIsConfigured()
    {
        var upstream = new RecordingUpstream();
        using var f = new Factory(upstream, _cacheDir,
        [
            .. Private(),
            ("AssetCdnMap", "downloadfmod.limbuscompanycdn.org=https://fmod.example.test"),
        ]);
        using var client = f.CreateClient();

        await client.GetAsync(FmodUrl);
        await client.GetAsync(MainUrl);

        // The mapped bucket goes to its own mirror, the rest to the base - and neither to the CDN.
        Assert.Equal(2, upstream.Urls.Count);
        Assert.StartsWith("https://fmod.example.test/f20260101_build/", upstream.Urls[0]);
        Assert.StartsWith("https://assets.example.test/s20260101_build/", upstream.Urls[1]);
        Assert.All(upstream.Urls, url => Assert.DoesNotContain("limbuscompanycdn.org", url));
    }

    [Fact]
    public async Task CdnMode_KeepsTheOfficialBucketHost_ForTheFrameworkBuild()
    {
        // The framework's behaviour must not change: an explicit bucket host stays the bucket host.
        var upstream = new RecordingUpstream();
        using var f = new Factory(upstream, _cacheDir, ("AssetFetchMode", "cdn"));
        using var client = f.CreateClient();

        await client.GetAsync(FmodUrl);

        Assert.StartsWith("https://downloadfmod.limbuscompanycdn.org/f20260101_build/",
            Assert.Single(upstream.Urls));
    }

    [Fact]
    public async Task PrivateMode_RefusesToStart_WhenTheUpstreamIsTheOfficialCdn()
    {
        var upstream = new RecordingUpstream();
        using var f = new Factory(upstream, _cacheDir,
        [
            ("AssetFetchMode", "private"),
            ("AssetCdnBase", "https://download.limbuscompanycdn.org"),
        ]);

        var error = await Assert.ThrowsAnyAsync<Exception>(() => Task.Run(() => f.CreateClient()));
        Assert.Contains("官方 CDN", Flatten(error));
    }

    [Fact]
    public async Task PrivateMode_RefusesToStart_WithoutAnUpstream()
    {
        var upstream = new RecordingUpstream();
        using var f = new Factory(upstream, _cacheDir, ("AssetFetchMode", "private"));

        var error = await Assert.ThrowsAnyAsync<Exception>(() => Task.Run(() => f.CreateClient()));
        Assert.Contains("没有配置上游", Flatten(error));
    }

    [Fact]
    public async Task UnknownMode_RefusesToStart_InsteadOfQuietlyBecomingCdn()
    {
        var upstream = new RecordingUpstream();
        using var f = new Factory(upstream, _cacheDir, ("AssetFetchMode", "privat")); // typo

        var error = await Assert.ThrowsAnyAsync<Exception>(() => Task.Run(() => f.CreateClient()));
        Assert.Contains("不认识", Flatten(error));
    }

    [Fact]
    public async Task Info_ReportsWhatTheServerResolved_SoTheClientCanCheckIt()
    {
        var upstream = new RecordingUpstream();
        using var f = new Factory(upstream, _cacheDir, Private());
        using var client = f.CreateClient();

        using var doc = System.Text.Json.JsonDocument.Parse(
            await client.GetStringAsync("/portablelethe/info"));
        var root = doc.RootElement;

        Assert.Equal("private", root.GetProperty("assetMode").GetString());
        Assert.Equal("https://assets.example.test", root.GetProperty("assetUpstream").GetString());
        Assert.False(root.GetProperty("officialFallback").GetBoolean());
    }

    [Fact]
    public async Task Prefetch_SkipsOriginsThePrivateModeDoesNotAllow()
    {
        // A record left by an earlier launch that ran in `cdn` mode: its origin is an official host.
        AssetFiles.Record(_cacheDir, "fmod", "f20260101_build/Assets/Sound/FmodPatchInfo.json",
            "https://downloadfmod.limbuscompanycdn.org");

        var upstream = new RecordingUpstream();
        using var f = new Factory(upstream, _cacheDir,
        [
            .. Private(),
            ("AssetPrefetch", "on"),
            ("AssetPrefetchDelaySeconds", "0"),
            ("AssetCacheTtlSeconds", "600"),
        ]);
        using var client = f.CreateClient();
        await client.GetAsync("/health");

        await Task.Delay(1500);
        Assert.Empty(upstream.Urls);
    }

    private static string Flatten(Exception e)
    {
        var text = new System.Text.StringBuilder();
        for (var current = e; current is not null; current = current.InnerException)
            text.Append(current.Message).Append('\n');
        return text.ToString();
    }

    [Fact]
    public void IsOfficialHost_MatchesEveryBucketAndTheCloudfrontSpelling()
    {
        Assert.True(AssetUpstream.IsOfficialHost("download.limbuscompanycdn.org"));
        Assert.True(AssetUpstream.IsOfficialHost("downloadfmod.limbuscompanycdn.org"));
        Assert.True(AssetUpstream.IsOfficialHost("https://downloadcommon.limbuscompanycdn.org/x"));
        Assert.True(AssetUpstream.IsOfficialHost("d7g8h56xas73g.cloudfront.net"));
        Assert.False(AssetUpstream.IsOfficialHost("assets.lethelc.site"));
        Assert.False(AssetUpstream.IsOfficialHost(null));
    }

    [Fact]
    public void MapOf_ParsesTheSemicolonList_AndIgnoresGarbage()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AssetCdnMap"] = "downloadfmod.limbuscompanycdn.org=https://a.test/;broken;downloadcommon.limbuscompanycdn.org=https://b.test",
            })
            .Build();

        var map = AssetUpstream.MapOf(config);

        Assert.Equal(2, map.Count);
        Assert.Equal("https://a.test", map["downloadfmod.limbuscompanycdn.org"]);
        Assert.Equal("https://b.test", map["downloadcommon.limbuscompanycdn.org"]);
    }
}

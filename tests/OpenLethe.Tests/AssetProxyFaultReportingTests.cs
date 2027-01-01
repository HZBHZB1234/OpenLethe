using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenLethe.Server.Extraction;
using OpenLethe.Server.Handlers;

// The three ways this layer used to look like a network fault instead of a diagnosis:
//
//  1. AssetTrace's shared HashSet threw InvalidOperationException under the client's parallel
//     requests, so some 404s arrived as 500s and the log lost its own counter.
//  2. A 404 from upstream logged one warning per request - 33 identical lines for 8 files in the
//     reported incident, which reads like an unstable connection rather than "the catalog names
//     files the CDN no longer has".
//  3. AssetCatalogSource=bundled was accepted silently, even though it is what makes the client
//     invent a content update.
//
// These pin the behaviour that replaced it: no exceptions, one line per distinct path, one
// summary that names the fix, and a startup warning for the bundled catalog.
public class AssetProxyFaultReportingTests : IDisposable
{
    private readonly string _cacheDir = Path.Combine(
        Path.GetTempPath(), "ol-aa-faults-" + Guid.NewGuid().ToString("N")[..8]);

    private readonly string _gameDir = Path.Combine(
        Path.GetTempPath(), "ol-aa-game-" + Guid.NewGuid().ToString("N")[..8]);

    public AssetProxyFaultReportingTests()
    {
        Directory.CreateDirectory(_cacheDir);
        Directory.CreateDirectory(Path.Combine(_gameDir, "LimbusCompany_Data", "StreamingAssets", "aa"));
    }

    public void Dispose()
    {
        AssetFiles.ResetForTests(_cacheDir);
        foreach (var dir in new[] { _cacheDir, _gameDir })
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private sealed class Upstream(HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public int Calls;
        public byte[] Body = "bundle-bytes"u8.ToArray();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);

            var res = new HttpResponseMessage(status);
            if (status == HttpStatusCode.OK)
                res.Content = new ByteArrayContent(Body);
            return Task.FromResult(res);
        }
    }

    /// Collects everything the server logs, so the tests can assert on the lines a supporter
    /// would grep for instead of on internal counters.
    private sealed class Capture : ILoggerProvider, ILogger
    {
        public readonly ConcurrentQueue<(LogLevel Level, string Message)> Lines = new();

        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex,
            Func<TState, Exception?, string> fmt) => Lines.Enqueue((level, fmt(state, ex)));

        public List<string> Warnings(string contains) => Lines
            .Where(l => l.Level == LogLevel.Warning && l.Message.Contains(contains))
            .Select(l => l.Message)
            .ToList();
    }

    private sealed class Factory(
        Upstream upstream,
        string cacheDir,
        string gameDir,
        string? fetchMode = null,
        string? catalogSource = null,
        Capture? capture = null) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder b)
        {
            TestHost.UseIsolatedDb(b);
            b.UseSetting("Auth:JwtSecret", "asset-fault-test-secret-asset-fault-test-secret");
            b.UseSetting("AssetCacheDir", cacheDir);
            b.UseSetting("AssetPrefetch", "off");
            b.UseSetting("LIMBUS_GAME_DIR", gameDir); // documented alias; LocalPaths also reads "GameDir"
            b.UseSetting("GameDir", gameDir);
            if (fetchMode is not null) b.UseSetting("AssetFetchMode", fetchMode);
            if (catalogSource is not null) b.UseSetting("AssetCatalogSource", catalogSource);
            if (capture is not null) b.ConfigureLogging(lb => { lb.ClearProviders(); lb.AddProvider(capture); });
            b.ConfigureTestServices(s =>
            {
                // The fake GameDir is for proxy tests. Never unpack the machine's Unity
                // cache over the checked-in tables that all test hosts share.
                s.AddSingleton<IStaticDataExtractor, NullStaticDataExtractor>();
                s.AddHttpClient("AssetProxy").ConfigurePrimaryHttpMessageHandler(() => upstream);
            });
        }
    }

    /// A bundle name no cache on this machine can hold, so the request always reaches the layer
    /// under test instead of being answered from the developer's own Unity cache.
    private static string BundleUrl() =>
        $"/portablelethe/aa/s20261210_build/p{Guid.NewGuid():N}9_assets_all_{Guid.NewGuid():N}.bundle";

    private const string HashUrl = "/portablelethe/aa/s20261210_build/catalog_S1.hash";

    [Fact]
    public async Task ConcurrentRequests_AllSucceed_AndNoExceptionEscapesTheHandler()
    {
        // The client fires these in parallel. Before the lock, two of them racing on the shared
        // HashSet threw InvalidOperationException out of the request delegate, which Kestrel
        // answered with a 500 - indistinguishable, on the client side, from a broken connection.
        var upstream = new Upstream();
        using var f = new Factory(upstream, _cacheDir, _gameDir);
        using var client = f.CreateClient();

        var urls = Enumerable.Range(0, 40).Select(_ => BundleUrl()).ToArray();
        var responses = await Task.WhenAll(urls.Select(u => client.GetAsync(u)));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(urls.Length, upstream.Calls);
    }

    [Fact]
    public async Task Upstream404_IsLoggedOncePerDistinctPath_NotOncePerRequest()
    {
        var capture = new Capture();
        var upstream = new Upstream(HttpStatusCode.NotFound);
        using var f = new Factory(upstream, _cacheDir, _gameDir, capture: capture);
        using var client = f.CreateClient();

        var url = BundleUrl();
        for (var i = 0; i < 3; i++) await client.GetAsync(url);

        // Three requests, one line: repeats mean "the client retried", not "three problems".
        Assert.Single(capture.Warnings("upstream 404"));
    }

    [Fact]
    public async Task Upstream404_ReachesASummaryThatNamesTheCause()
    {
        var capture = new Capture();
        var upstream = new Upstream(HttpStatusCode.NotFound);
        using var f = new Factory(upstream, _cacheDir, _gameDir, capture: capture);
        using var client = f.CreateClient();

        for (var i = 0; i < 8; i++) await client.GetAsync(BundleUrl());

        var summary = capture.Warnings("上游已不存在");
        var line = Assert.Single(summary);
        Assert.Contains("catalog 与内容不配套", line);
        Assert.Contains("AssetCatalogSource", line);
    }

    [Fact]
    public async Task LocalModeMiss_IsLoggedOncePerPath_AndSummarised()
    {
        var capture = new Capture();
        var upstream = new Upstream();
        using var f = new Factory(upstream, _cacheDir, _gameDir, fetchMode: "local", capture: capture);
        using var client = f.CreateClient();

        var url = BundleUrl();
        for (var i = 0; i < 3; i++)
        {
            var res = await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }

        // The per-path line is kept (support greps "is not in the local cache") but now carries a
        // counter, and repeats of the same path do not add lines.
        Assert.Single(capture.Lines, l => l.Message.Contains("is not in the local cache"));

        for (var i = 0; i < 8; i++) await client.GetAsync(BundleUrl());

        var summary = Assert.Single(capture.Warnings("AssetFetchMode=local 下本机缺少"));
        Assert.Contains("绝不联网", summary);
    }

    [Fact]
    public async Task BundledCatalogSource_WarnsAtStartup_AboutThePhantomUpdate()
    {
        var capture = new Capture();
        var upstream = new Upstream();
        using var f = new Factory(upstream, _cacheDir, _gameDir, catalogSource: "bundled", capture: capture);

        // Touching the server at all is enough: the warning is emitted while the endpoints are
        // mapped, before any asset request arrives.
        using var client = f.CreateClient();
        await client.GetAsync(HashUrl);

        var warning = Assert.Single(capture.Warnings("AssetCatalogSource=bundled"));
        Assert.Contains("每次启动都要求下载", warning);
        Assert.Contains("改成 cdn", warning);
    }

    [Fact]
    public async Task BundledCatalog_ServingTheInstallCopy_IsAnnounced()
    {
        var capture = new Capture();
        var upstream = new Upstream();
        File.WriteAllText(
            Path.Combine(_gameDir, "LimbusCompany_Data", "StreamingAssets", "aa", "catalog.hash"),
            "0123456789abcdef0123456789abcdef");

        using var f = new Factory(upstream, _cacheDir, _gameDir, catalogSource: "bundled", capture: capture);
        using var client = f.CreateClient();

        var res = await client.GetAsync(HashUrl);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Single(capture.Warnings("用游戏安装目录的"));
    }
}

using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

// LetheLauncher GETs these from the server root before the user has logged in, so they must
// serve without a token and 404 informatively when the operator has not supplied a file yet.
// Everything comes from MOD_FILES_DIR now: the Discord release-channel tiers are gone, because
// a local single-player server never downloads anything.
public class ModFilesTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "openlethe-modfiles-" + Guid.NewGuid().ToString("N"));

    private readonly Factory _f;

    public ModFilesTests()
    {
        Directory.CreateDirectory(_dir);
        _f = new Factory(_dir);
    }

    public void Dispose()
    {
        _f.Dispose();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    public sealed class Factory(string dir) : WebApplicationFactory<Program>
    {
        /// Settings applied on top of the defaults, per test.
        public Dictionary<string, string> Settings { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder b)
        {
            TestHost.UseIsolatedDb(b);
            b.UseSetting("Auth:JwtSecret", "modfiles-test-secret-modfiles-test-secret");
            b.UseSetting("ModFilesDir", dir);
            foreach (var (k, v) in Settings) b.UseSetting(k, v);
        }
    }

    [Theory]
    [InlineData("Lethe.dll")]
    [InlineData("ModularSkillScripts.dll")]
    [InlineData("motions.dll")]
    [InlineData("limbus-manifest.txt")]
    [InlineData("noticeMeta.json")]
    public async Task ServesTheFile_WhenPresent(string name)
    {
        var payload = new byte[] { 0x4D, 0x5A, 0x90, 0x00, (byte)name.Length };
        await File.WriteAllBytesAsync(Path.Combine(_dir, name), payload);

        var resp = await _f.CreateClient().GetAsync("/" + name);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal(payload, await resp.Content.ReadAsByteArrayAsync());
    }

    // The launcher has no token at this point, so a 401 would break it outright.
    [Fact]
    public async Task NeedsNoAuth()
    {
        await File.WriteAllBytesAsync(Path.Combine(_dir, "Lethe.dll"), [1, 2, 3]);

        var resp = await _f.CreateClient().GetAsync("/Lethe.dll");

        Assert.NotEqual(HttpStatusCode.Unauthorized, resp.StatusCode);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task Missing_Is404_AndSaysWhereToPutIt()
    {
        var resp = await _f.CreateClient().GetAsync("/motions.dll");

        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.Contains("motions.dll", body);
        Assert.Contains(_dir, body);          // tells the operator the directory
        Assert.Contains("MOD_FILES_DIR", body);
    }

    [Fact]
    public async Task DllsAreServedAsBinary_MetadataByItsOwnType()
    {
        foreach (var name in new[] { "Lethe.dll", "noticeMeta.json", "limbus-manifest.txt" })
            await File.WriteAllBytesAsync(Path.Combine(_dir, name), [0]);

        var client = _f.CreateClient();

        Assert.Equal("application/octet-stream",
            (await client.GetAsync("/Lethe.dll")).Content.Headers.ContentType?.MediaType);
        Assert.Equal("application/json",
            (await client.GetAsync("/noticeMeta.json")).Content.Headers.ContentType?.MediaType);
        Assert.Equal("text/plain",
            (await client.GetAsync("/limbus-manifest.txt")).Content.Headers.ContentType?.MediaType);
    }

    // Only the five known names are routed, so nothing else in the directory is
    // reachable and no request-supplied path ever reaches the filesystem.
    [Fact]
    public async Task DoesNotServeArbitraryFilesFromTheDirectory()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "secrets.env"), "CLIENT_SECRET=nope");

        var resp = await _f.CreateClient().GetAsync("/secrets.env");

        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        Assert.DoesNotContain("nope", await resp.Content.ReadAsStringAsync());
    }

    // A fresh clone has no modfiles/ at all. A missing directory must be a 404, not a crash.
    [Fact]
    public async Task MissingDirectory_Is404_NotAnError()
    {
        var absent = Path.Combine(Path.GetTempPath(), "openlethe-absent-" + Guid.NewGuid().ToString("N"));
        Assert.False(Directory.Exists(absent));

        using var f = new Factory(absent);
        var resp = await f.CreateClient().GetAsync("/Lethe.dll");

        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        // noticeMeta.json needs no file on disk, so it must still answer.
        Assert.Equal(HttpStatusCode.OK, (await f.CreateClient().GetAsync("/noticeMeta.json")).StatusCode);
    }

    [Fact]
    public async Task NoticeMeta_HasABuiltInDocument()
    {
        var resp = await _f.CreateClient().GetAsync("/noticeMeta.json");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.Equal(200001,
            doc.RootElement.GetProperty("noticeDetailList")[0].GetProperty("id").GetInt32());
    }

    // Without a local file the manifest used to redirect to files.lethelc.site. Nothing is
    // downloaded now: the operator must provide it (the framework's plugin dir does).
    [Fact]
    public async Task LimbusManifest_WithoutAFile_Is404()
    {
        var resp = await _f.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false })
            .GetAsync("/limbus-manifest.txt");

        Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        Assert.Contains("MOD_FILES_DIR", await resp.Content.ReadAsStringAsync());
    }

    // The route list must not shadow endpoints that already exist at the root.
    [Fact]
    public async Task DoesNotShadowExistingRootRoutes()
    {
        var client = _f.CreateClient();

        Assert.Equal("ok", await client.GetStringAsync("/health"));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/serverinfos")).StatusCode);
    }
}

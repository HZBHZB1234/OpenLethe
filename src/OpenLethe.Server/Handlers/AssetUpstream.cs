namespace OpenLethe.Server.Handlers;

/// What the asset proxy is allowed to talk to.
///
/// Three modes, and only the third one is new (2026-12-12, community distribution):
///
///   cdn     the upstream is Project Moon's official CDN, or `AssetCdnBase` when it is set to a
///           mirror of it. This is the framework's default and stays the default.
///   local   no upstream at all: a request the machine cannot answer is a 404.
///   private the upstream is **only** what the operator configured (`AssetCdnBase` and the
///           optional per-bucket `AssetCdnMap`). A bucket nobody configured is a 404 - it never
///           becomes `https://{official host}`, which is exactly what the old code did in its
///           fallback branch.
///
/// Why a runtime mode rather than a second build: the server package is fetched and updated
/// automatically from one release line, so a community build would be a second line the updater
/// does not know about (and `ServerUpdater` compares version numbers only). The client therefore
/// passes `AssetFetchMode=private` and verifies the answer through `/portablelethe/info` - see
/// docs/10-社区版.md. An old server package that does not know this value fails that check and the
/// client refuses to launch, which is the only safe outcome: the old code would have fallen back
/// to the official CDN for the two patch-manifest buckets.
internal enum AssetMode
{
    /// <summary>Official CDN (or a configured mirror of it).</summary>
    Cdn,

    /// <summary>Never touch the network.</summary>
    Local,

    /// <summary>Only the configured private upstream; no official fallback.</summary>
    Private,
}

internal static class AssetUpstream
{
    /// <summary>The host part of the official CDN family (main, fmod and localize buckets).</summary>
    private const string OfficialCdnSuffix = ".limbuscompanycdn.org";

    /// <summary>The other spelling the client uses for the same content (see the redirect plugin).</summary>
    private const string OfficialCloudfrontSuffix = ".cloudfront.net";

    /// <summary>The official base `cdn` mode falls back to when `AssetCdnBase` is not set.</summary>
    internal const string CdnModeDefaultBase = AssetFiles.DefaultCdnBase;

    /// <summary>Reads `AssetFetchMode`; an unrecognised value is a configuration error, not "cdn".</summary>
    internal static AssetMode ModeOf(IConfiguration cfg)
    {
        var raw = (cfg["AssetFetchMode"] ?? "").Trim();

        if (raw.Length == 0 || raw.Equals("cdn", StringComparison.OrdinalIgnoreCase)) return AssetMode.Cdn;
        if (raw.Equals("local", StringComparison.OrdinalIgnoreCase)) return AssetMode.Local;
        if (raw.Equals("private", StringComparison.OrdinalIgnoreCase)) return AssetMode.Private;

        // Silently treating a typo as "cdn" is how a machine ends up asking the official CDN while
        // its operator believes it does not. Refuse to start instead.
        throw new InvalidOperationException(
            $"AssetFetchMode=\"{raw}\" 不认识。可用值：cdn（官方 CDN / 镜像）、local（绝不联网）、"
            + "private（只用 AssetCdnBase / AssetCdnMap，不回退官方）。");
    }

    /// <summary>`private` | `local` | `cdn`, for the info endpoint and the startup banner.</summary>
    internal static string NameOf(AssetMode mode) => mode switch
    {
        AssetMode.Private => "private",
        AssetMode.Local => "local",
        _ => "cdn",
    };

    /// <summary>
    /// `AssetCdnMap`: `host=base;host=base`. Keys are the official bucket hosts the redirect
    /// plugin puts in front of the path; values are where that bucket really lives. Only used in
    /// `private` mode, where it is the escape hatch for a bucket the mirror does not carry (the
    /// community CDN currently mirrors the Addressables bucket only - see docs/10).
    /// </summary>
    internal static Dictionary<string, string> MapOf(IConfiguration cfg)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var raw = (cfg["AssetCdnMap"] ?? "").Trim();
        if (raw.Length == 0) return map;

        foreach (var pair in raw.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = pair.IndexOf('=');
            if (equals <= 0 || equals == pair.Length - 1) continue;

            var host = pair[..equals].Trim();
            var baseUrl = pair[(equals + 1)..].Trim().TrimEnd('/');
            if (host.Length == 0 || baseUrl.Length == 0) continue;

            map[host] = baseUrl;
        }

        return map;
    }

    /// <summary>True for every host the client reaches the official CDN family through.</summary>
    internal static bool IsOfficialHost(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;

        var text = value.Trim();
        var host = text;
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri)) host = uri.Host;

        foreach (var suffix in new[] { OfficialCdnSuffix, OfficialCloudfrontSuffix })
        {
            if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    /// <summary>
    /// The base a request is replayed against, or null when there is none.
    ///
    /// `private` deliberately never builds a URL from the incoming host: that branch is what made
    /// the two patch-manifest buckets reach `downloadfmod.limbuscompanycdn.org` even when the main
    /// bucket was pointed at a mirror.
    /// </summary>
    internal static string? Resolve(
        AssetMode mode, string? originHost, string cdnBase, IReadOnlyDictionary<string, string> map)
    {
        switch (mode)
        {
            case AssetMode.Local:
                return null;

            case AssetMode.Private:
                if (!string.IsNullOrEmpty(originHost) && map.TryGetValue(originHost, out var mapped))
                    return mapped;
                return string.IsNullOrEmpty(cdnBase) ? null : cdnBase;

            default:
                if (string.IsNullOrEmpty(originHost)) return cdnBase;
                if (originHost.Equals("download.limbuscompanycdn.org", StringComparison.OrdinalIgnoreCase))
                    return cdnBase;
                return $"https://{originHost}";
        }
    }

    /// <summary>
    /// Refuses a `private` configuration that cannot keep its promise: no upstream, an official
    /// upstream, or a map value that points back at Project Moon. Called once at startup, before
    /// the first request, so the failure is a refused launch instead of a silent CDN request.
    /// </summary>
    internal static void Validate(
        AssetMode mode, string cdnBase, IReadOnlyDictionary<string, string> map, ILogger log)
    {
        if (mode != AssetMode.Private) return;

        if (string.IsNullOrWhiteSpace(cdnBase))
        {
            throw new InvalidOperationException(
                "AssetFetchMode=private 但没有配置上游：请设置 AssetCdnBase（例如私服镜像地址）。"
                + "private 模式不会回退官方 CDN，所以没有上游就等于每个缺件都是 404。");
        }

        if (!Uri.TryCreate(cdnBase, UriKind.Absolute, out var baseUri))
            throw new InvalidOperationException($"AssetCdnBase=\"{cdnBase}\" 不是绝对 URL。");

        if (IsOfficialHost(baseUri.Host))
        {
            throw new InvalidOperationException(
                $"AssetFetchMode=private 的 AssetCdnBase 指向官方 CDN（{baseUri.Host}）："
                + "private 模式的全部意义就是不回源官方，请改成私服镜像地址。");
        }

        foreach (var (host, value) in map)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var mapped))
                throw new InvalidOperationException($"AssetCdnMap[{host}]=\"{value}\" 不是绝对 URL。");

            if (IsOfficialHost(mapped.Host))
            {
                throw new InvalidOperationException(
                    $"AssetCdnMap[{host}] 指向官方 CDN（{mapped.Host}）：private 模式不允许。");
            }
        }

        log.LogInformation(
            "aa: 上游模式 private（只认 AssetCdnBase{Map}，不回退官方 CDN）",
            map.Count == 0 ? "" : $" + {map.Count} 条桶映射");
    }

    /// <summary>
    /// True when this process is allowed to fetch from <paramref name="origin"/> in a `private`
    /// session. Used by the startup prefetcher, which replays origins recorded by an earlier
    /// launch - including ones recorded under the old `cdn` mode.
    /// </summary>
    internal static bool Allows(AssetMode mode, string origin, string cdnBase, IReadOnlyDictionary<string, string> map)
    {
        if (mode != AssetMode.Private) return true;
        if (IsOfficialHost(origin)) return false;

        var trimmed = origin.TrimEnd('/');
        if (trimmed.Equals(cdnBase.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) return true;

        foreach (var value in map.Values)
        {
            if (trimmed.Equals(value.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }
}

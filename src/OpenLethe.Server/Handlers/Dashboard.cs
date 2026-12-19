using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using OpenLethe.Data;
using OpenLethe.Resources;
using OpenLethe.Server.Auth;
using OpenLethe.Server.Defaults;
using OpenLethe.Server.Extraction;
using OpenLethe.Server.Wire;

namespace OpenLethe.Server.Handlers;

/// Port of lethe-server/server/src/dashboard.rs - out-of-band account editing for a
/// web frontend. Unlike every game route these carry the token in the request BODY
/// (no userAuth envelope). The token is OPTIONAL here: there is one local account and no
/// authentication (see LocalUser). A token naming an account still selects it, so tests
/// and any multi-account leftovers keep working; otherwise the local account is used.
public static partial class DashboardEndpoints
{
    public static IEndpointRouteBuilder MapDashboard(this IEndpointRouteBuilder app)
    {
        // Thirteen of the routes are get/set on one opaque Account column. They differ
        // only in the field name the payload travels under and whether the response
        // wraps it - so they share one generic mapper.
        // Both derive: Rust reads these columns raw but seeds them with the shipped
        // defaults when the account is created, so a raw read there is never empty.
        MapColumn<List<Ego>>(app, "/dashboard/egos", "/dashboard/egos/update", "list", wrap: true,
            a => a.Egos, (a, v) => a.Egos = v,
            merge: (cur, inc) => AccountFields.MergeById(cur, inc, e => e.ego_id),
            derive: AccountDefaults.DeriveEgos);

        MapColumn<List<ResultPersonality>>(app, "/dashboard/personalities", "/dashboard/personalities/update", "list", wrap: true,
            a => a.Personalities, (a, v) => a.Personalities = v,
            merge: (cur, inc) => AccountFields.MergeById(cur, inc, p => p.personality_id),
            derive: AccountDefaults.DerivePersonalities);

        MapColumn<UserInfo>(app, "/dashboard/userinfo", "/dashboard/userinfo/update", "userInfo", wrap: false,
            a => a.UserInfo, (a, v) => a.UserInfo = v, derive: AccountDefaults.DeriveUserInfo);

        MapColumn<MirrorOriginSaveInfo>(app, "/dashboard/md/get", "/dashboard/md/update", "saveInfo", wrap: false,
            a => a.MdSaveInfo, (a, v) => a.MdSaveInfo = v);

        MapColumn<StorySaveInfo>(app, "/dashboard/storydungeon/get", "/dashboard/storydungeon/update", "data", wrap: false,
            a => a.StorySaveInfo, (a, v) => a.StorySaveInfo = v);

        MapColumn<StoryMirrorSaveInfo>(app, "/dashboard/storymirrordungeon/get", "/dashboard/storymirrordungeon/update", "data", wrap: false,
            a => a.StoryMdSaveInfo, (a, v) => a.StoryMdSaveInfo = v);

        // Refraction Railway: the whole dungeonId -> RailwayRun map, same shape Railway.cs stores.
        MapColumn<Dictionary<long, RailwayRun>>(app, "/dashboard/railway/get", "/dashboard/railway/update", "data", wrap: false,
            a => a.RailwaySaveInfo, (a, v) => a.RailwaySaveInfo = v);

        // IngameId is an int identity column, not a JSON document.
        app.MapPost("/dashboard/ingameid", Route((account, _, _) =>
            Task.FromResult(Json(new IngameIdResponse { ingameId = account.IngameId }))));

        app.MapPost("/dashboard/ingameid/update", Route(async (account, body, ctx) =>
        {
            if (!body.TryGetProperty("ingameId", out var id) || !id.TryGetInt32(out var value))
                return Results.BadRequest();

            var db = ctx.RequestServices.GetRequiredService<AppDbContext>();
            if (value != account.IngameId
                && await db.Accounts.AnyAsync(a => a.IngameId == value && a.Id != account.Id))
            {
                return Results.Conflict($"ingameId {value} is already taken.");
            }

            account.IngameId = value;
            await SaveAsync(ctx);
            return Json(new IngameIdResponse { ingameId = value });
        }));

        app.MapPost("/dashboard/md/reset", Route(async (account, _, ctx) =>
        {
            account.MdSaveInfo = AccountFields.Set(new MirrorOriginSaveInfo
            {
                dungeonId = -1,
                idx = -1,
                currentInfo = new CurrentInfo { eid = -1 },
            });
            account.StorySaveInfo = AccountFields.Set(new StorySaveInfo());
            account.StoryMdSaveInfo = AccountFields.Set(new StoryMirrorSaveInfo { dungeonid = -1 });
            // Rust writes a sentinel RailwaySaveInfo row plus empty node data. OpenLethe
            // keeps railway state as one dungeonId -> run map, so "no runs" is the empty map.
            account.RailwaySaveInfo = "{}";
            await SaveAsync(ctx);
            return Json("Dungeon save info updated");
        }));

        // Rust reports "Chapter state reset successfully" from both handlers - kept verbatim.
        app.MapPost("/dashboard/chapterstate/reset", Route(SetChapterState(DefaultData.InitMainChapterState)));
        app.MapPost("/dashboard/chapterstate/complete", Route(SetChapterState(DefaultData.LoadMainChapterState)));

        // Display text: which language the names come in is a separate choice from the panel's own
        // UI language, so every name route takes a `lang` field (see DashboardText for the
        // sources). Missing/unknown `lang` falls back to English, which is what the official
        // client always showed.
        // Artwork source: local decode vs. third-party mirror vs. off. A player setting, stored next
        // to the save database (see ArtSettings); the panel reads it once and writes it back when the
        // selector changes.
        app.MapPost("/dashboard/settings", Route((_, _, ctx) =>
        {
            var paths = ctx.RequestServices.GetRequiredService<LocalPaths>();
            return Task.FromResult(Json(new SettingsResponse
            {
                artSource = ArtSettings.Load(paths),
                artSourcePinned = ArtSettings.IsPinned(),
            }));
        }));

        app.MapPost("/dashboard/settings/update", Route((_, body, ctx) =>
        {
            var paths = ctx.RequestServices.GetRequiredService<LocalPaths>();
            var requested = body.ValueKind == JsonValueKind.Object
                            && body.TryGetProperty("artSource", out var value)
                            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

            return Task.FromResult(Json(new SettingsResponse
            {
                artSource = ArtSettings.Save(paths, requested),
                artSourcePinned = ArtSettings.IsPinned(),
            }));
        }));

        app.MapPost("/dashboard/languages", Route((_, _, ctx) =>
        {
            var paths = ctx.RequestServices.GetRequiredService<LocalPaths>();
            var text = DashboardText.Default(paths);
            var ui = DashboardText.UiDefault(paths);
            return Task.FromResult(Json(new LanguagesResponse
            {
                @default = text.Id,
                defaultSource = text.Source,
                uiDefault = ui.Id,
                uiDefaultSource = ui.Source,
                text = DashboardText.Sources(paths)
                    .Select(s => new TextLanguageOption { id = s.Id, label = s.Label, kind = s.Kind })
                    .ToList(),
                ui = UiLanguages,
            }));
        }));

        app.MapPost("/dashboard/personalities/localize", Route((account, body, ctx) =>
        {
            var paths = ctx.RequestServices.GetRequiredService<LocalPaths>();
            var source = DashboardText.Find(paths, LangOf(body));
            // Merged: the pack's wording, plus any id only the official English table names (a pack
            // and the game it translates are separate downloads, so the pack lags a banner behind).
            var personalities = DashboardText.PersonalitiesMerged(paths, source);
            var sinnerNames = DashboardText.SinnerNames(personalities);

            // SortedDictionary matches Rust's BTreeMap: custom entries override the
            // shipped ones by id, and the response comes out id-ordered.
            var byId = new SortedDictionary<long, IdentityLocalizeFormat>();

            foreach (var row in personalities)
            {
                byId[row.id] = new IdentityLocalizeFormat
                {
                    id = row.id,
                    // Rich text is the client's own markup and the panel draws plain text.
                    title = DashboardText.StripMarkup(row.title),
                    name = DashboardText.StripMarkup(row.name),
                    sinner_id = DashboardText.SinnerOfIdentity(row.id),
                };
            }

            foreach (var custom in AccountFields.Get<List<CustomIdentity>>(account.CustomIdentities) ?? new())
            {
                // A custom identity is in no table the client ships: the mod that adds it carries the
                // text (custom_limbus_locale/…) and, when the upload left it at 0, the characterId too.
                var mod = ModContent.Find(paths, custom.id);
                var characterId = custom.characterId != 0 ? custom.characterId : mod?.CharacterId ?? 0;

                byId[custom.id] = new IdentityLocalizeFormat
                {
                    id = custom.id,
                    title = DashboardModText.Title(mod, source),
                    name = SinnerName(sinnerNames, characterId),
                    sinner_id = characterId,
                    custom = true,
                };
            }

            return Task.FromResult(Json(byId.Values.ToList()));
        }));

        // Fork-only addition, same shape as the identity table above: the official E.G.O page can
        // only print raw ego ids because upstream never exposed their names. The localisation
        // tables have them, so hand them to the editor the same way the identities get their titles.
        app.MapPost("/dashboard/egos/localize", Route((account, body, ctx) =>
        {
            var paths = ctx.RequestServices.GetRequiredService<LocalPaths>();
            var source = DashboardText.Find(paths, LangOf(body));
            var sinnerNames = DashboardText.SinnerNames(DashboardText.PersonalitiesMerged(paths, source));
            var names = DashboardText.EgosMerged(paths, source)
                .GroupBy(ego => ego.id)
                .ToDictionary(group => group.Key, group => group.Last().name);
            var (defaultEgoSync, egoSyncCaps) = EgoSyncCaps();

            // One row per E.G.O the account owns, not per table entry: the editor joins this by id,
            // and an id no table names still needs its sinner or its card cannot be grouped at all.
            var egos = AccountDefaults.DeriveEgos(account)
                .Select(ego => ego.ego_id)
                .Distinct()
                .OrderBy(id => id)
                .Select(id =>
                {
                    var sinnerId = DashboardText.SinnerOfEgo(id);
                    return new EgoLocalizeFormat
                    {
                        id = id,
                        name = names.GetValueOrDefault(id, ""),
                        sinner_id = sinnerId,
                        sinner = SinnerName(sinnerNames, sinnerId),
                        max_gacksung = egoSyncCaps.GetValueOrDefault(id, defaultEgoSync),
                    };
                })
                .ToList();

            return Task.FromResult(Json(egos));
        }));

        // Item ids are opaque to a player; the client's own item tables are not. One flat id -> name
        // list, in the language asked for, so the editor can offer a picker instead of a number box.
        app.MapPost("/dashboard/items/catalog", Route((_, body, ctx) =>
        {
            var source = DashboardText.Find(ctx.RequestServices.GetRequiredService<LocalPaths>(), LangOf(body));
            var items = DashboardText.Items(source)
                .GroupBy(row => row.id)
                .Select(group => new CatalogRow { id = group.Key, name = group.Last().name })
                .OrderBy(row => row.id)
                .ToList();
            return Task.FromResult(Json(items));
        }));

        // Hands the browser-side token the game will use. Upstream minted a short-lived
        // "ephemeral" token here and refused to mint one from another; with authentication
        // gone there is nothing to refresh, so this is just the local account's token.
        app.MapPost("/dashboard/auth/token", (Delegate)(async (HttpContext ctx) =>
        {
            var jwt = ctx.RequestServices.GetRequiredService<JwtService>();
            var local = ctx.RequestServices.GetRequiredService<LocalUser>();
            var account = await ctx.RequestServices.GetRequiredService<AccountStore>()
                .GetOrCreateLocalAsync(local.Id);
            if (account is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            return Json(new TokenResponse { token = jwt.MintProfile(account.Username, local.Name, local.Avatar) });
        }));

        // Declared in dashboard.rs but served off the root router, unauthenticated.
        //
        // The game asks for this BEFORE login and picks the entry whose `versions` list
        // contains its own version. A client newer than the shipped list therefore never
        // reaches the lobby - it stops at 「当前游戏客户端不是最新版本」. The request-rewrite
        // plugin points the game's fetch here and appends the client's version as `?v=`,
        // which is then accepted on top of the shipped list.
        app.MapGet("/serverinfos", (HttpContext ctx) =>
        {
            var clientVersion = ctx.Request.Query["v"].ToString();
            if (System.Version.TryParse(clientVersion.Trim(), out _))
            {
                ctx.RequestServices.GetRequiredService<ILoggerFactory>()
                    .CreateLogger(typeof(DashboardEndpoints))
                    .LogInformation("serverinfos: client version {Version}", clientVersion.Trim());
            }

            return Results.Content(ServerInfosJson(clientVersion), "application/json");
        });

        MapAccount(app);

        return app;
    }

    private static void MapColumn<T>(
        IEndpointRouteBuilder app,
        string getPath,
        string updatePath,
        string field,
        bool wrap,
        Func<Account, string> read,
        Action<Account, string> write,
        Func<T, T, T>? merge = null,
        Func<Account, T>? derive = null) where T : new()
    {
        // `derive` supplies the shipped defaults for columns OpenLethe fills lazily
        // (personalities are never written by the game at all) - without it these
        // routes answer with an empty list for a fresh account.
        T Current(Account a) => derive is not null ? derive(a) : AccountFields.Get<T>(read(a)) ?? new T();

        app.MapPost(getPath, Route((account, _, _) =>
            Task.FromResult(Json(Shape(field, wrap, Current(account))))));

        app.MapPost(updatePath, Route(async (account, body, ctx) =>
        {
            if (!body.TryGetProperty(field, out var payload)) return Results.BadRequest();

            T value;
            try { value = payload.Deserialize<T>(global::PacketJson.Options) ?? new T(); }
            catch (JsonException) { return Results.BadRequest(); }

            // egos/personalities upsert by id (Rust update_egos/update_personalities);
            // every other column is replaced wholesale.
            if (merge is not null) value = merge(Current(account), value);

            write(account, AccountFields.Set(value));
            await SaveAsync(ctx);
            return Json(Shape(field, wrap, value));
        }));
    }

    private static Func<Account, JsonElement, HttpContext, Task<IResult>> SetChapterState(
        Func<List<MainChapterState>> build) =>
        async (account, _, ctx) =>
        {
            account.ChapterState = AccountFields.Set(build());
            await SaveAsync(ctx);
            return Json("Chapter state reset successfully");
        };

    /// Wraps a dashboard handler as a route delegate. The `Delegate` return type is
    /// load-bearing: a lambda typed Func&lt;HttpContext, Task&lt;IResult&gt;&gt; binds as a
    /// RequestDelegate and silently discards the result, sending an empty 200 (ASP0016).
    /// Reads the body once and hands the account plus the body to the handler. The body's
    /// `token` is optional and only used as a hint for WHICH account: absent, unreadable or
    /// naming an unknown account all fall back to the local account. 400 on a body that is
    /// not JSON at all; never 401.
    private static Delegate Route(Func<Account, JsonElement, HttpContext, Task<IResult>> handler) =>
        async (HttpContext ctx) =>
        {
            var body = await ReadBodyAsync(ctx);
            if (body is null) return Results.BadRequest();

            var store = ctx.RequestServices.GetRequiredService<AccountStore>();
            var local = ctx.RequestServices.GetRequiredService<LocalUser>();

            Account? account = null;
            if (body.Value.ValueKind == JsonValueKind.Object
                && body.Value.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String
                && JwtService.TryReadSubjectUnverified(t.GetString()!, out var sub))
            {
                account = await store.FindByUsernameAsync(sub);
            }
            account ??= await store.GetOrCreateLocalAsync(local.Id);
            if (account is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            return await handler(account, body.Value, ctx);
        };

    private static async Task<JsonElement?> ReadBodyAsync(HttpContext ctx)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            return doc.RootElement.Clone();
        }
        catch (JsonException) { return null; }
    }

    private static Task SaveAsync(HttpContext ctx) =>
        ctx.RequestServices.GetRequiredService<AppDbContext>().SaveChangesAsync();

    private static object Shape<T>(string field, bool wrap, T value) =>
        wrap ? new Dictionary<string, object?> { [field] = value } : value!;

    private static IResult Json(object value) => Results.Json(value, global::PacketJson.Options);

    private static readonly string[] Sinners =
    [
        "Yi Sang", "Faust", "Don Quixote", "Ryōshū", "Meursault", "Hong Lu",
        "Heathcliff", "Ishmael", "Rodion", "Sinclair", "Outis", "Gregor",
    ];

    /// The list upstream ships. It is only a fallback: the client's own version is prepended
    /// when it reports one, so a game update does not have to wait for this constant to catch up.
    private const string DefaultServerVersions =
        """["1.103.0","1.100.0","1.90.0","1.98.0","1.93.0","1.94.0","1.95.1","1.96.0","1.98.1","1.99.0"]""";

    private const string ServerInfosTemplate = """
        [
          {
            "platform": "windows",
            "serviceType": "product",
            "serverId": "win_product",
            "versions": __VERSIONS__,
            "serverUrl": "https://www.limbuscompanyapi.com",
            "logServerUrl": "https://battlelog.limbuscompanyapi.com",
            "subAccountLogServerUrl": "https://subbattlelog.limbuscompanyapi.com",
            "noticeUrl": "https://notice.limbuscompanyapi.com",
            "cdnUrl": "",
            "enablePacketCrypt": true,
            "enablePacketOption": true,
            "enableBattleLogPacketCrypt": true,
            "enableBattleLogPacketOption": true,
            "enableSubAccountLogPacketCrypt": true,
            "enableSubAccountLogPacketOption": true,
            "enableAgreementVersionCheck": true,
            "enableNetworkingUIProcessPurchase": true,
            "enableCheckUpdateCatalogSteamFixed": true,
            "enableCheckUpdateCatalogToTitle": true
          }
        ]
        """;

    /// The shipped list, with the caller's own version prepended when it parses as one.
    ///
    /// The client asks「有没有我能用的服务器」by looking for its own version in `versions`,
    /// so an unknown version has to be refused (a garbage string would make the JSON array
    /// unserializable for the client). Anything that is not a dotted numeric version falls back to
    /// the shipped list, which is the pre-existing behaviour.
    private static string ServerInfosJson(string clientVersion)
    {
        // The array is built as a JsonNode, not by slicing the constant's text: the serializer's
        // output is the whole array's bytes. Only the `versions` slot of the template is replaced,
        // because the rest of the document's exact text is part of the client's update check.
        var versions = JsonNode.Parse(DefaultServerVersions)!.AsArray();
        var version = clientVersion.Trim();
        if (System.Version.TryParse(version, out _)) versions.Insert(0, version);

        return ServerInfosTemplate.Replace("__VERSIONS__", versions.ToJsonString());
    }

    private sealed class IngameIdResponse { public int ingameId; }

    private sealed class TokenResponse { public string token = ""; }

    /// The `lang` field of a name request, or null when the caller did not pick one.
    private static string? LangOf(JsonElement body) =>
        body.ValueKind == JsonValueKind.Object
        && body.TryGetProperty("lang", out var lang)
        && lang.ValueKind == JsonValueKind.String
            ? lang.GetString()
            : null;

    /// A sinner's name in the requested language: the identity table carries it, and the shipped
    /// Latin list is only the fallback for a source that has no identities for that sinner.
    private static string SinnerName(Dictionary<long, string> names, long sinnerId) =>
        names.TryGetValue(sinnerId, out var localized) && !string.IsNullOrWhiteSpace(localized)
            ? localized
            : sinnerId >= 1 && sinnerId <= Sinners.Length ? Sinners[sinnerId - 1] : "";

    /// The panel's own interface languages. Deliberately shorter than the text languages: the copy
    /// for the panel exists in these two only.
    private static readonly List<UiLanguageOption> UiLanguages =
    [
        new() { id = "zh", label = "简体中文" },
        new() { id = "en", label = "English" },
    ];

    /// The panel's settings that live on the server (as opposed to the browser's localStorage).
    private sealed class SettingsResponse
    {
        /// auto | local | mirror | off - see ArtSettings.
        public string artSource = ArtSettings.Auto;
        /// True when ART_SOURCE pins the value and the panel's selector cannot change it.
        public bool artSourcePinned;
    }

    private sealed class LanguagesResponse
    {
        /// The player's active translation set, so the panel opens in the game's language.
        public string @default = "en";
        /// Where that default came from: config | english | first | none (see DashboardText.Default).
        public string defaultSource = "none";
        /// The panel's own wording language (zh | en) and where it came from: launcher | auto | system.
        /// A separate choice from the text language - wanting English chrome with Korean names is a
        /// reasonable thing to want, and the panel's copy only exists in those two.
        public string uiDefault = "en";
        public string uiDefaultSource = "system";
        public List<TextLanguageOption> text = [];
        public List<UiLanguageOption> ui = [];
    }

    private sealed class TextLanguageOption
    {
        public string id = "";
        public string label = "";
        /// "official" (en/jp/kr from the client) or "lang" (an installed translation pack).
        public string kind = "";
    }

    private sealed class UiLanguageOption
    {
        public string id = "";
        public string label = "";
    }

    /// One row of the id -> name catalogue (items here, and the same shape E.G.O uses).
    private sealed class CatalogRow
    {
        public long id;
        public string name = "";
    }

    /// Rust dashboard.rs IdentityLocalizeFormat. No serde rename here, so `sinner_id`
    /// stays snake_case on the wire.
    private sealed class IdentityLocalizeFormat
    {
        public long id;
        public string title = "";
        public string name = "";
        public long sinner_id;
        public bool custom;
    }

    /// Per-E.G.O threadspin caps from the local static tables. `ego` rows may override the
    /// default with `maxEgoSyncLevel` (5 on a few E.G.O); otherwise common-data's
    /// `egoLevelTable.commonMaxEgoSyncLevel` applies (4 in the current game data). Missing
    /// tables fall back to 4 so the editor still works without static data.
    private static (int Default, Dictionary<long, int> Caps) EgoSyncCaps()
    {
        var common = StaticData.GetUnlisted<CommonDataRow>("common-data")
            .Select(row => row.egoLevelTable?.commonMaxEgoSyncLevel ?? 0)
            .Where(level => level > 0)
            .ToList();
        var fallback = common.Count > 0 ? common.Max() : 4;

        var caps = new Dictionary<long, int>();
        foreach (var row in StaticData.GetList<EgoStaticRow>("ego"))
        {
            if (row.id <= 0) continue;
            caps[row.id] = row.maxEgoSyncLevel > 0 ? row.maxEgoSyncLevel : fallback;
        }
        return (fallback, caps);
    }

    private sealed class EgoStaticRow
    {
        public long id { get; set; }
        public int maxEgoSyncLevel { get; set; }
    }

    private sealed class CommonDataRow
    {
        public EgoLevelTable? egoLevelTable { get; set; }
    }

    private sealed class EgoLevelTable
    {
        public int commonMaxEgoSyncLevel { get; set; }
    }

    /// Fork-only: the E.G.O tables only carry id/name/desc, so `sinner` is filled from the same
    /// language's identity table on the way out instead of being parsed out of the description.
    private sealed class EgoLocalizeFormat
    {
        public long id;
        public string name = "";
        public long sinner_id;
        public string sinner = "";
        /// <summary>The highest sync level the static data allows this E.G.O (4 or 5).</summary>
        public int max_gacksung;
    }
}


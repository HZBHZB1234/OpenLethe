using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using OpenLethe.Data;
using OpenLethe.Server.Auth;
using OpenLethe.Server.Defaults;
using OpenLethe.Server.Handlers;
using OpenLethe.Server.Wire;

namespace OpenLethe.Server.Admin;

/// The local account-editing panel. One player, one account, no token: the browser that can
/// reach this process is already the owner of the machine, and the listener is loopback-only.
///
///   GET  /admin                     server-rendered page (no npm, no SPA, no build step)
///   POST /admin/update              form submit: name, level, exp, stamina, item rows
///   POST /admin/action/max-level    bulk: account + identity levels to max
///   POST /admin/action/unlock-all   bulk: every ego and identity owned
///   GET  /admin/account.json        the same account as JSON
///   POST /admin/account.json        JSON write (same fields as the form)
///
/// Upstream's /dashboard/* JSON API is still there and still works; this is the human surface.
public static class AdminPanel
{
    public static IEndpointRouteBuilder MapAdmin(this IEndpointRouteBuilder app)
    {
        app.MapGet("/admin", async (AccountStore store, LocalUser local) =>
        {
            var account = await store.GetOrCreateLocalAsync(local.Id);
            if (account is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            return Html(Page(account, local, notice: null));
        });

        app.MapPost("/admin/update", async (HttpContext ctx, AccountStore store, LocalUser local) =>
        {
            var account = await store.GetOrCreateLocalAsync(local.Id);
            if (account is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            var form = await ctx.Request.ReadFormAsync();
            ApplyForm(account, form);

            var db = ctx.RequestServices.GetRequiredService<AppDbContext>();
            account.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
            return Results.Redirect("/admin?saved=1");
        });

        // Bulk actions. Each re-reads the row so it composes with the form fields above.
        app.MapPost("/admin/action/max-level", async (AccountStore store, LocalUser local) =>
        {
            var account = await store.GetOrCreateLocalAsync(local.Id);
            if (account is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            var userInfo = ReadUserInfo(account);
            // 200 is the client's account level cap; identities cap at the shipped default.
            userInfo.level = 200;
            userInfo.exp = 0;
            account.UserInfo = AccountFields.Set(userInfo);

            var personalities = AccountDefaults.DerivePersonalities(account);
            foreach (var p in personalities) p.level = DefaultData.DefaultPersonalityLevel;
            account.Personalities = AccountFields.Set(personalities);

            await store.SaveAsync();
            return Results.Redirect("/admin?saved=max-level");
        });

        app.MapPost("/admin/action/unlock-all", async (AccountStore store, LocalUser local) =>
        {
            var account = await store.GetOrCreateLocalAsync(local.Id);
            if (account is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            // Every ego and identity the shipped tables know about, fully upgraded.
            account.Egos = AccountFields.Set(DefaultData.GetFormattedEgos());

            var personalities = AccountDefaults.DerivePersonalities(account);
            foreach (var p in personalities)
            {
                p.gacksung = 4;
                p.gacksung_illust_type = 1;
                p.level = DefaultData.DefaultPersonalityLevel;
            }
            account.Personalities = AccountFields.Set(personalities);

            await store.SaveAsync();
            return Results.Redirect("/admin?saved=unlock-all");
        });

        app.MapGet("/admin/account.json", async (AccountStore store, LocalUser local) =>
        {
            var account = await store.GetOrCreateLocalAsync(local.Id);
            if (account is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            return Results.Json(Snapshot(account), global::PacketJson.Options);
        });

        app.MapPost("/admin/account.json", async (HttpContext ctx, AccountStore store, LocalUser local) =>
        {
            var account = await store.GetOrCreateLocalAsync(local.Id);
            if (account is null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            JsonDocument doc;
            try { doc = await JsonDocument.ParseAsync(ctx.Request.Body); }
            catch (JsonException) { return Results.BadRequest("Body is not JSON."); }

            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Results.BadRequest("Body must be an object.");

            if (root.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(name.GetString()))
            {
                account.Username = name.GetString()!.Trim();
            }

            var userInfo = ReadUserInfo(account);
            if (root.TryGetProperty("level", out var level) && level.TryGetInt64(out var l)) userInfo.level = l;
            if (root.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var x)) userInfo.exp = x;
            if (root.TryGetProperty("stamina", out var stamina) && stamina.TryGetInt64(out var s)) userInfo.stamina = s;
            account.UserInfo = AccountFields.Set(userInfo);

            if (root.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                try
                {
                    // `locked` is optional and means "not locked" when absent: the whole list is
                    // replaced on every save, exactly like the other item fields. The game's own
                    // {item_id,num} document (Wire.AcquiredFromLostGlobalPieces) never carries it.
                    var rows = items.Deserialize<List<ItemRowInput>>(global::PacketJson.Options) ?? new();
                    SaveItems(account, rows.Select(row => new ItemRow
                    {
                        item_id = row.item_id,
                        num = row.num,
                        locked = row.locked == true,
                    }));
                }
                catch (JsonException)
                {
                    return Results.BadRequest("\"items\" is not a list of {item_id,num,locked}.");
                }
            }

            await store.SaveAsync();
            return Results.Json(Snapshot(account), global::PacketJson.Options);
        });

        return app;
    }

    /// Refuses /admin and /dashboard from a non-loopback address. Everything is loopback by
    /// default (the listener is; see Program's bind guard), but AllowNonLoopback=true exists,
    /// and the account editor must not become reachable just because the game port is.
    /// A null RemoteIpAddress is the in-process test server; treat it as local.
    public static IApplicationBuilder UseLocalAdminOnly(this IApplicationBuilder app) =>
        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path;
            if ((path.StartsWithSegments("/admin", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWithSegments("/dashboard", StringComparison.OrdinalIgnoreCase))
                && !IsLoopback(ctx.Connection.RemoteIpAddress))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsync("The account editor is loopback-only.");
                return;
            }
            await next(ctx);
        });

    private static bool IsLoopback(System.Net.IPAddress? address) =>
        address is null || System.Net.IPAddress.IsLoopback(address);

    // --- state -----------------------------------------------------------------

    private static UserInfo ReadUserInfo(Account account) => AccountDefaults.DeriveUserInfo(account);

    /// One row of the editor: the stored inventory row plus the startup-lock flag.
    private sealed class ItemRow
    {
        public long item_id;
        public long num;
        public bool locked;
    }

    /// The same row as POST /admin/account.json accepts it. `locked` may be omitted, which
    /// means "not locked" - a save replaces the whole list, so silence never inherits a flag.
    private sealed class ItemRowInput
    {
        // Assigned by the deserializer.
#pragma warning disable CS0649
        public long item_id;
        public long num;
        public bool? locked;
#pragma warning restore CS0649
    }

    /// Inventory rows plus the lock flag. Locks whose row is missing are appended (locked), so
    /// the editor sees them before the startup pass has re-added them; ids <= 0 are the blank
    /// spare rows at the bottom of the form and are ignored everywhere.
    private static List<ItemRow> ReadItems(Account account)
    {
        var rows = (AccountFields.Get<List<AcquiredFromLostGlobalPieces>>(account.ItemList) ?? new())
            .Where(r => r.item_id > 0)
            .Select(r => new ItemRow { item_id = r.item_id, num = r.num })
            .ToList();

        foreach (var locked in ItemLocks.Read(account.ItemLocks) ?? new())
        {
            if (locked.item_id <= 0) continue;
            var row = rows.FirstOrDefault(r => r.item_id == locked.item_id);
            if (row is null) rows.Add(new ItemRow { item_id = locked.item_id, num = locked.num, locked = true });
            else row.locked = true;
        }

        return rows;
    }

    /// The one write path for both editors: the rows become the inventory, and the rows flagged
    /// locked become the startup lock list. An empty list therefore writes `"[]"` to both
    /// columns - "no items, nothing locked" - and the startup pass seeds nothing more.
    private static void SaveItems(Account account, IEnumerable<ItemRow> rows)
    {
        var kept = rows.Where(r => r.item_id > 0).ToList();

        account.ItemList = AccountFields.Set(kept
            .Select(r => new AcquiredFromLostGlobalPieces { item_id = r.item_id, num = r.num })
            .ToList());
        account.ItemLocks = ItemLocks.Serialize(kept
            .Where(r => r.locked)
            .Select(r => new ItemLock { item_id = r.item_id, num = r.num }));
    }

    private static void ApplyForm(Account account, IFormCollection form)
    {
        var name = form["name"].ToString();
        if (!string.IsNullOrWhiteSpace(name)) account.Username = name.Trim();

        var userInfo = ReadUserInfo(account);
        userInfo.level = ParseLong(form["level"], userInfo.level);
        userInfo.exp = ParseLong(form["exp"], userInfo.exp);
        userInfo.stamina = ParseLong(form["stamina"], userInfo.stamina);
        account.UserInfo = AccountFields.Set(userInfo);

        // One row per owned item; blank ids are the spare rows at the bottom of the form, and
        // the lock box exists only for rows the page rendered (absent box = unlocked).
        var rows = new List<ItemRow>();
        for (var i = 0; i < 64; i++)
        {
            var idText = form[$"item_id_{i}"].ToString().Trim();
            if (idText.Length == 0) continue;
            if (!long.TryParse(idText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) continue;
            var num = long.TryParse(form[$"item_num_{i}"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;
            rows.Add(new ItemRow
            {
                item_id = id,
                num = num,
                locked = !string.IsNullOrEmpty(form[$"item_locked_{i}"].ToString()),
            });
        }
        SaveItems(account, rows);
    }

    private static long ParseLong(string? text, long fallback) =>
        long.TryParse((text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
            ? v
            : fallback;

    private static object Snapshot(Account account)
    {
        var userInfo = ReadUserInfo(account);
        return new
        {
            name = account.Username,
            ingameId = account.IngameId,
            level = userInfo.level,
            exp = userInfo.exp,
            stamina = userInfo.stamina,
            items = ReadItems(account),
        };
    }

    // --- page ------------------------------------------------------------------

    private static IResult Html(string html) => Results.Content(html, "text/html; charset=utf-8");

    private static string Page(Account account, LocalUser local, string? notice)
    {
        var userInfo = ReadUserInfo(account);
        var items = ReadItems(account);

        var sb = new StringBuilder();
        sb.Append("""
            <!DOCTYPE html><html lang="en"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <title>OpenLethe — Local account</title>
            <style>
            :root { color-scheme: dark; }
            body { background:#15151f; color:#e6e6ee; font:14px/1.5 system-ui,sans-serif; margin:0; padding:2rem; }
            h1 { font-size:1.3rem; margin:0 0 .25rem; }
            h2 { font-size:1rem; margin:2rem 0 .5rem; color:#9aa4ff; }
            .sub { color:#8b8ba0; margin:0 0 1.5rem; }
            .card { background:#1d1d2b; border:1px solid #2c2c3f; border-radius:10px; padding:1.25rem; max-width:44rem; }
            label { display:block; margin:.6rem 0 .2rem; color:#b9b9cc; }
            input[type=text], input[type=number] { width:100%; box-sizing:border-box; padding:.45rem .6rem;
              background:#12121b; color:#e6e6ee; border:1px solid #34344a; border-radius:6px; }
            table { width:100%; border-collapse:collapse; margin-top:.5rem; }
            th, td { text-align:left; padding:.25rem .4rem; border-bottom:1px solid #2a2a3a; }
            th { color:#8b8ba0; font-weight:500; }
            td input { width:100%; }
            .row { display:flex; gap:.75rem; flex-wrap:wrap; }
            .row > div { flex:1 1 8rem; }
            button { margin-top:1.1rem; padding:.5rem .9rem; border-radius:8px; border:1px solid #4c58c8;
              background:#3a45a8; color:#fff; font:inherit; cursor:pointer; }
            button.ghost { background:transparent; border-color:#3a3a52; color:#c9c9dd; }
            .actions { display:flex; gap:.75rem; flex-wrap:wrap; }
            .ok { background:#1d3326; border:1px solid #2f6b45; color:#9be3b4; padding:.5rem .75rem;
              border-radius:8px; margin-bottom:1rem; }
            a { color:#9aa4ff; }
            </style></head><body>
            """);

        sb.Append($"<h1>OpenLethe — local account</h1><p class=\"sub\">Single-player server, loopback only. ")
          .Append("Account <code>").Append(E(account.Username)).Append("</code>, in-game id ")
          .Append(account.IngameId).Append(". Local user id <code>").Append(E(local.Id)).Append("</code>.")
          .Append("</p><p class=\"sub\">The visual save editor lives at <a href=\"/dashboard\">/dashboard</a> ")
          .Append("(identities, E.G.O, save state, and the same account fields as below).</p>");

        if (notice is not null)
            sb.Append("<div class=\"ok\">Saved (").Append(E(notice)).Append(").</div>");

        sb.Append("<form class=\"card\" method=\"post\" action=\"/admin/update\">");
        sb.Append("<h2 style=\"margin-top:0\">Profile</h2>");
        sb.Append("<label for=\"name\">Name</label><input id=\"name\" name=\"name\" type=\"text\" value=\"")
          .Append(E(account.Username)).Append("\">");

        sb.Append("<div class=\"row\">");
        NumberField(sb, "level", "Level", userInfo.level);
        NumberField(sb, "exp", "EXP", userInfo.exp);
        NumberField(sb, "stamina", "Stamina", userInfo.stamina);
        sb.Append("</div>");

        sb.Append("<h2>Currency / cosmetic resources</h2>");
        sb.Append("<p class=\"sub\" style=\"margin:.25rem 0 0\">Item ids as the client's item table: ")
          .Append("2 = Lunacy, 11 = Enkap modules. Blank ids are ignored. ")
          .Append("A locked row is restored to its amount every time the server starts.</p>");
        sb.Append("<table><thead><tr><th style=\"width:9rem\">item_id</th><th>num</th>")
          .Append("<th style=\"width:5rem\">lock</th></tr></thead><tbody>");
        for (var i = 0; i < items.Count; i++)
        {
            sb.Append("<tr><td><input name=\"item_id_").Append(i).Append("\" type=\"number\" value=\"")
              .Append(items[i].item_id).Append("\"></td><td><input name=\"item_num_").Append(i)
              .Append("\" type=\"number\" value=\"").Append(items[i].num).Append("\"></td>")
              .Append("<td><input name=\"item_locked_").Append(i).Append("\" type=\"checkbox\" value=\"1\"")
              .Append(items[i].locked ? " checked" : "").Append("></td></tr>");
        }
        for (var i = items.Count; i < items.Count + 3; i++)
        {
            sb.Append("<tr><td><input name=\"item_id_").Append(i).Append("\" type=\"number\" value=\"\"></td>")
              .Append("<td><input name=\"item_num_").Append(i).Append("\" type=\"number\" value=\"0\"></td>")
              .Append("<td><input name=\"item_locked_").Append(i)
              .Append("\" type=\"checkbox\" value=\"1\"></td></tr>");
        }
        sb.Append("</tbody></table>");
        sb.Append("<button type=\"submit\">Save account</button>");
        sb.Append("</form>");

        sb.Append("<h2>Bulk actions</h2><div class=\"card actions\">");
        sb.Append("<form method=\"post\" action=\"/admin/action/max-level\">")
          .Append("<button type=\"submit\">Max level</button></form>");
        sb.Append("<form method=\"post\" action=\"/admin/action/unlock-all\">")
          .Append("<button type=\"submit\" class=\"ghost\">Unlock all</button></form>");
        sb.Append("</div>");

        sb.Append("<h2>Machine-readable</h2><div class=\"card\">")
          .Append("<p class=\"sub\" style=\"margin:0\">Same account as JSON: <a href=\"/admin/account.json\">/admin/account.json</a> ")
          .Append("(GET reads, POST writes name / level / exp / stamina / items). ")
          .Append("The upstream-like JSON API lives at <code>/dashboard/*</code>.</p></div>");

        sb.Append("</body></html>");
        return sb.ToString();
    }

    private static void NumberField(StringBuilder sb, string name, string label, long value)
    {
        sb.Append("<div><label for=\"").Append(name).Append("\">").Append(label)
          .Append("</label><input id=\"").Append(name).Append("\" name=\"").Append(name)
          .Append("\" type=\"number\" value=\"").Append(value).Append("\"></div>");
    }

    /// HTML-escapes every value that came from the database (the account name is editable).
    private static string E(string? value) => WebUtility.HtmlEncode(value ?? "");
}

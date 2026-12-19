using System.Text.Json;
using OpenLethe.Data;
using OpenLethe.Server.Auth;
using OpenLethe.Server.Defaults;
using OpenLethe.Server.Wire;

namespace OpenLethe.Server.Handlers;

/// The save editor's account and inventory API. The old server-rendered /admin fallback page
/// is gone: every edit the panel makes travels through /dashboard JSON routes.
///
///   POST /dashboard/account           read name / level / exp / stamina / item rows
///   POST /dashboard/account/update    write the same fields (whole-list replace, locked per row)
///   POST /dashboard/actions/max-level bulk: account + identity levels to max
///   POST /dashboard/actions/unlock-all bulk: every ego and identity owned, fully upgraded
public static partial class DashboardEndpoints
{
    private static void MapAccount(IEndpointRouteBuilder app)
    {
        app.MapPost("/dashboard/account", Route((account, _, _) =>
            Task.FromResult(Json(Snapshot(account)))));

        app.MapPost("/dashboard/account/update", Route(async (account, body, ctx) =>
        {
            if (body.ValueKind != JsonValueKind.Object) return Results.BadRequest("Body must be an object.");

            if (body.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(name.GetString()))
            {
                account.Username = name.GetString()!.Trim();
            }

            var userInfo = AccountDefaults.DeriveUserInfo(account);
            if (body.TryGetProperty("level", out var level) && level.TryGetInt64(out var l)) userInfo.level = l;
            if (body.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var x)) userInfo.exp = x;
            if (body.TryGetProperty("stamina", out var stamina) && stamina.TryGetInt64(out var s)) userInfo.stamina = s;
            account.UserInfo = AccountFields.Set(userInfo);

            if (body.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                try
                {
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

            await SaveAsync(ctx);
            return Json(Snapshot(account));
        }));

        app.MapPost("/dashboard/actions/max-level", Route(async (account, _, ctx) =>
        {
            var userInfo = AccountDefaults.DeriveUserInfo(account);
            // 200 is the client's account level cap; identities cap at the shipped default.
            userInfo.level = 200;
            userInfo.exp = 0;
            account.UserInfo = AccountFields.Set(userInfo);

            var personalities = AccountDefaults.DerivePersonalities(account);
            foreach (var p in personalities) p.level = DefaultData.DefaultPersonalityLevel;
            account.Personalities = AccountFields.Set(personalities);

            await SaveAsync(ctx);
            return Json(Snapshot(account));
        }));

        app.MapPost("/dashboard/actions/unlock-all", Route(async (account, _, ctx) =>
        {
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

            await SaveAsync(ctx);
            return Json(Snapshot(account));
        }));
    }

    /// One row of the editor: the stored inventory row plus the startup-lock flag.
    private sealed class ItemRow
    {
        public long item_id;
        public long num;
        public bool locked;
    }

    /// The row shape POST /dashboard/account/update accepts. `locked` may be omitted, which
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
    /// the editor sees them before the startup pass has re-added them; ids <= 0 are ignored.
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

    /// The one write path for the editor: the rows become the inventory, and the rows flagged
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

    private static object Snapshot(Account account)
    {
        var userInfo = AccountDefaults.DeriveUserInfo(account);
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
}

using System.Text.Json;
using OpenLethe.Data;
using OpenLethe.Server.Wire;

namespace OpenLethe.Server.Defaults;

/// One row the server re-applies to the account's inventory at every start: the amount the
/// player locked in the account editor. Item ids follow the client's item tables.
public sealed class ItemLock
{
    public long item_id;
    public long num;
}

/// The startup lock pass.
///
/// <para>A private-server save hands out a few resources that must survive anything rewriting
/// <see cref="Account.ItemList"/> wholesale - a reward grant, a third-party plugin, an editor
/// save that only sends what it had on screen. Those rows therefore live in their own column
/// (<see cref="Account.ItemLocks"/>) and are re-applied here before the account is served.</para>
///
/// <para>This is also why the shipped amounts are not interpolated at read time any more: a
/// read-time default and a stored row are two sources of truth for the same number, and the
/// first writer silently wins. A start pass writes once, and what is in the row afterwards is
/// what the player has.</para>
public static class ItemLocks
{
    /// What a never-initialized account starts with. Locked on purpose: the framework runs the
    /// server for the whole game session, so these are the amounts every launch begins from.
    public static List<ItemLock> Shipped() => new()
    {
        new() { item_id = 11, num = 99999 }, // Enkephalin Module
        new() { item_id = 2, num = 1300 },   // Free Lunacy
    };

    /// The lock list a start should apply. NULL (uninitialized) and the other neutral
    /// placeholders yield the shipped defaults; a real list yields itself. A column that is not
    /// readable JSON also returns NULL, and the caller must leave the account alone then -
    /// clobbering it would silently drop every lock the player set.
    public static List<ItemLock>? Read(string? column)
    {
        if (column is null) return Shipped();          // never initialized: seed the defaults
        var trimmed = column.Trim();
        // "" and "null" are the other neutral placeholders the account columns use for "never
        // written" (AccountFields drops them too). Only a real "[]" means "lock nothing".
        if (trimmed.Length == 0 || trimmed == "null") return Shipped();
        try { return JsonSerializer.Deserialize<List<ItemLock>>(trimmed, PacketJson.Options) ?? new(); }
        catch (JsonException) { return null; }
    }

    public static string Serialize(IEnumerable<ItemLock> locks) =>
        AccountFields.Set(locks.Where(l => l.item_id > 0).ToList());

    /// Re-applies every lock: a missing row is appended with the locked amount, an existing one
    /// takes it. An uninitialized column is seeded with <see cref="Shipped"/> first (and
    /// written back), so a save that lost those rows repairs itself on the next start.
    ///
    /// <para>Idempotent: running it twice over the same account changes nothing the second
    /// time, and the caller only saves when <see cref="Result.Changed"/>.</para>
    public static Result Apply(Account account)
    {
        var locks = Read(account.ItemLocks);
        if (locks is null)
            return new Result(false, 0, "", "the ItemLocks column is not readable JSON");

        var seeded = account.ItemLocks is null;
        if (seeded)
        {
            locks = Shipped();
            account.ItemLocks = Serialize(locks);
        }

        var items = AccountFields.Get<List<AcquiredFromLostGlobalPieces>>(account.ItemList)
                    ?? new List<AcquiredFromLostGlobalPieces>();

        var restored = new List<string>();
        foreach (var locked in locks)
        {
            if (locked.item_id <= 0) continue;
            var row = items.FirstOrDefault(r => r.item_id == locked.item_id);
            if (row is null)
            {
                items.Add(new AcquiredFromLostGlobalPieces { item_id = locked.item_id, num = locked.num });
                restored.Add($"{locked.item_id}={locked.num} (re-added)");
            }
            else if (row.num != locked.num)
            {
                row.num = locked.num;
                restored.Add($"{locked.item_id}={locked.num}");
            }
        }

        var inventoryChanged = restored.Count > 0;
        if (inventoryChanged) account.ItemList = AccountFields.Set(items);

        return new Result(
            // Seeding the column is itself a write, even when the inventory already carried
            // the same amounts.
            Changed: inventoryChanged || seeded,
            Count: locks.Count,
            Summary: string.Join(", ", restored),
            Warning: null);
    }

    /// <summary>Changed = the account row must be saved; Warning = the column was left alone.</summary>
    public readonly record struct Result(bool Changed, int Count, string Summary, string? Warning);
}

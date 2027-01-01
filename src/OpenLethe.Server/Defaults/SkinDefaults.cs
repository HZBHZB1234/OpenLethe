using OpenLethe.Resources;
using OpenLethe.Server.Wire;

namespace OpenLethe.Server.Defaults;

// Ownership is derived at login. Existing saves pick up new skins after a table refresh
// without a migration or a second inventory in the account.
internal static class SkinDefaults
{
    private sealed record SkinRow(long skinId, long characterId, bool isAcquirable = true);
    private sealed record UiRow(long id, bool isPossessable);

    private static readonly Lazy<Dictionary<long, long>> Characters = new(() =>
    {
        var rows = StaticData.GetList<SkinRow>("static-data/skin/");
        // Older installations without a skin table used the identity IDs.
        if (rows.Count == 0)
            return DefaultData.GetFormattedPersonalities().Select(p => p.personality_id)
                .Where(id => id > 0).Distinct().ToDictionary(id => id, _ => 0L);

        // Event rewards can be owned even when they can't be crafted. OnlyInGame
        // variants explicitly set isAcquirable=false. Display hints alone have no model.
        var characters = new Dictionary<long, long>();
        foreach (var row in rows)
            if (row.skinId > 0 && row.isAcquirable)
                characters.TryAdd(row.skinId, row.characterId);
        return characters;
    });

    private static readonly Lazy<long[]> UiIds = new(() =>
        StaticData.GetList<UiRow>("static-data/ui-skin/")
            .Where(row => row.id > 0 && row.isPossessable)
            .Select(row => row.id).Distinct().Order().ToArray());

    internal static List<PersonalitySkin> Personalities() => Characters.Value.Keys.Order().Select(Owned).ToList();
    internal static List<PersonalitySkin> Ui() => UiIds.Value.Select(Owned).ToList();
    internal static PersonalitySkin Owned(long id) => new() { id = id, regdate = DefaultData.AcquireTime };
    internal static bool Contains(long id) => Characters.Value.ContainsKey(id);

    internal static bool CanEquip(long personalityId, long skinId)
    {
        if (skinId == 0) return true;
        if (!Characters.Value.TryGetValue(skinId, out var character)) return false;
        // A modded identity might have no default skin in the vanilla table.
        return !Characters.Value.TryGetValue(personalityId, out var owner) || owner == character;
    }
}

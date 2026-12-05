using OpenLethe.Resources;
using OpenLethe.Server.Wire;

namespace OpenLethe.Server.Defaults;

/// Port of the subset of lethe-server/models/src/data/mod.rs that
/// load_user_data_all needs. Reads embedded static-data via OpenLethe.Resources.
public static class DefaultData
{
    public const string AcquireTime = "2023-09-27T01:00:00.000Z";
    public const long DefaultPersonalityLevel = 60;

    // Memoized builders: Lazy<T> defers the expensive scan/parse on first call.
    // The cached instances never leave this class: the accessors below copy every element they
    // hand out, because callers mutate what they receive in place (the admin panel's max-level /
    // unlock-all loops) and a shared instance would rewrite the process-wide defaults for every
    // account until restart.
    private static readonly Lazy<List<Ego>> _egos = new(BuildFormattedEgos);
    private static readonly Lazy<List<ResultPersonality>> _personalities = new(BuildFormattedPersonalities);
    private static readonly Lazy<List<UserUnlockCode>> _userCodes = new(BuildFormattedUserCodes);
    private static readonly Lazy<List<long>> _danteIds = new(BuildDanteAbilityIds);
    private static readonly Lazy<List<MainChapterState>> _chapterState = new(() => BuildMainChapterState(ct: 2, cn: 1));
    private static readonly Lazy<List<MainChapterState>> _chapterStateInit = new(() => BuildMainChapterState(ct: 0, cn: 0));

    // static-data/ego/ -> owned-ego defaults.
    public static List<Ego> GetFormattedEgos() =>
        _egos.Value
            .Select(e => new Ego { ego_id = e.ego_id, gacksung = e.gacksung, acquire_time = e.acquire_time })
            .ToList();

    private static List<Ego> BuildFormattedEgos() =>
        StaticData.GetList<IdStruct>("static-data/ego/")
            .Select(e => new Ego { ego_id = e.id, gacksung = 4, acquire_time = AcquireTime })
            .ToList();

    // static-data/personality/ -> personality defaults; order_id is the index.
    public static List<ResultPersonality> GetFormattedPersonalities() =>
        _personalities.Value
            .Select(p => new ResultPersonality
            {
                personality_id = p.personality_id,
                order_id = p.order_id,
                gacksung_illust_type = p.gacksung_illust_type,
                gacksung = p.gacksung,
                acquire_time = p.acquire_time,
                level = p.level,
                exp = p.exp,
            })
            .ToList();

    private static List<ResultPersonality> BuildFormattedPersonalities() =>
        StaticData.GetList<IdStruct>("static-data/personality/")
            .Select((p, i) => new ResultPersonality
            {
                personality_id = p.id,
                order_id = i,
                gacksung_illust_type = 1,
                gacksung = 4,
                acquire_time = AcquireTime,
                level = DefaultPersonalityLevel,
                exp = 100,
            })
            .ToList();

    // static-data/unlockcode/ -> user unlock codes.
    public static List<UserUnlockCode> GetFormattedUserCodes() => new(_userCodes.Value);

    private static List<UserUnlockCode> BuildFormattedUserCodes() =>
        StaticData.GetList<IdStruct>("static-data/unlockcode/")
            .Select(c => new UserUnlockCode { unlockcode = c.id, expireDate = "" })
            .ToList();

    // static-data/dante-ability/ -> ability id list.
    public static List<long> GetDanteAbilityIds() => new(_danteIds.Value);

    private static List<long> BuildDanteAbilityIds() =>
        StaticData.GetList<IdStruct>("static-data/dante-ability/")
            .Select(d => d.id)
            .ToList();

    // static-data/stagenodereward/ -> MainChapterState tree.
    // MainChapterState.id = nodeid / 10000; Subcss.id = nodeid / 100; Nss.id = nodeid.
    // ponytail: sort node ids then group (canonical, deterministic). Rust groups
    // consecutive over unsorted iteration order; identical for ordered data.
    public static List<MainChapterState> LoadMainChapterState() => new(_chapterState.Value);

    /// Port of Rust init_main_chapter_state: the same tree with every node un-cleared.
    public static List<MainChapterState> InitMainChapterState() => new(_chapterStateInit.Value);

    private static List<MainChapterState> BuildMainChapterState(long ct, long cn)
    {
        var nodeIds = StaticData.GetList<NodeIdStruct>("static-data/stagenodereward/")
            .Select(n => n.nodeid)
            .OrderBy(id => id)
            .ToList();

        return nodeIds
            .GroupBy(id => id / 10000)
            .Select(chapter => new MainChapterState
            {
                id = chapter.Key,
                subcss = chapter
                    .GroupBy(id => id / 100)
                    .Select(sub => new Subcss
                    {
                        id = sub.Key,
                        rss = new List<long> { 1, 2, 3, 10 },
                        nss = sub.Select(nodeId => new Nss { id = nodeId, ct = ct, cn = cn, dn = 0 }).ToList(),
                    })
                    .ToList(),
            })
            .ToList();
    }
}

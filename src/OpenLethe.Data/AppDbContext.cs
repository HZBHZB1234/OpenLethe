using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace OpenLethe.Data;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();

    /// Every game-data column; each is a JSON text document.
    internal static readonly string[] JsonColumns =
    {
        nameof(Account.Formations), nameof(Account.Egos), nameof(Account.Personalities),
        nameof(Account.Announcers), nameof(Account.UserInfo), nameof(Account.ItemList),
        nameof(Account.ItemLocks),
        nameof(Account.CustomTheme),
        nameof(Account.CustomIdentities), nameof(Account.CustomEgos),
        nameof(Account.CustomEgoGifts), nameof(Account.CustomEgoGiftDropPools),
        nameof(Account.CustomMdBattles), nameof(Account.CustomMdCommonData),
        nameof(Account.MdSaveInfo), nameof(Account.StorySaveInfo), nameof(Account.StoryMdSaveInfo),
        nameof(Account.RailwaySaveInfo),
        nameof(Account.ChapterState), nameof(Account.BossRaidSaveInfo),
        nameof(Account.Chapter10RpgSaveInfo),
    };

    /// The uploads an MdCatalog is built from; a change to any of them restamps CustomMdRevision.
    public static readonly string[] CustomMdColumns =
    {
        nameof(Account.CustomTheme), nameof(Account.CustomEgoGifts), nameof(Account.CustomEgoGiftDropPools),
        nameof(Account.CustomMdBattles), nameof(Account.CustomMdCommonData),
    };

    protected override void OnModelCreating(ModelBuilder b)
    {
        var a = b.Entity<Account>();
        a.ToTable("accounts");
        a.HasKey(x => x.Id);
        a.HasIndex(x => x.Username).IsUnique();
        // App-assigned (AccountStore picks max+1 and retries on a collision): SQLite only
        // auto-generates INTEGER PRIMARY KEY columns, and this is a plain unique int.
        a.HasIndex(x => x.IngameId).IsUnique();
        a.Property(x => x.Username).IsRequired();

        // SQLite has no jsonb: the documents are stored as TEXT, unchanged.
        foreach (var name in JsonColumns) a.Property(name).HasColumnType("TEXT");
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        DropUnchangedDocuments();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken ct = default)
    {
        DropUnchangedDocuments();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, ct);
    }

    /// A handler that reads a document and re-serializes it unchanged would otherwise be an
    /// UPDATE: Postgres normalized jsonb text, and SQLite round-trips whatever string it was
    /// given, but a handler can still reorder/normalize on its own. Unmark any document whose
    /// JSON content is the same so those requests stay read-only.
    ///
    /// A custom MD upload that really changed restamps CustomMdRevision. The stamp is a fresh
    /// value, not an increment: a scoped upload never loaded the old one. The client re-sends
    /// every upload at each login, and an unchanged one keeps its stamp and its cached catalog.
    private void DropUnchangedDocuments()
    {
        foreach (var e in ChangeTracker.Entries<Account>())   // runs DetectChanges
        {
            if (e.State != EntityState.Modified) continue;
            foreach (var name in JsonColumns)
            {
                var p = e.Property(name);
                if (p.IsModified && SameJson(p.OriginalValue as string, p.CurrentValue as string))
                    p.IsModified = false;
            }

            if (CustomMdColumns.Any(name => e.Property(name).IsModified))
                e.Entity.CustomMdRevision = Math.Max(DateTime.UtcNow.Ticks, e.Entity.CustomMdRevision + 1);
        }
        ChangeTracker.DetectChanges();
    }

    // A null original is a scoped read's unloaded column (see HandlerContext): never equal,
    // so a write to it still reaches SaveAsync's guard and the database.
    private static bool SameJson(string? a, string? b)
    {
        if (a is null || b is null) return false;
        if (a == b) return true;
        try
        {
            using var x = JsonDocument.Parse(a);
            using var y = JsonDocument.Parse(b);
            return JsonElement.DeepEquals(x.RootElement, y.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

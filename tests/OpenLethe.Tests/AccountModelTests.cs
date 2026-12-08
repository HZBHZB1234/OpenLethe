using Microsoft.EntityFrameworkCore;
using OpenLethe.Data;

// The model as SQLite sees it: one table, unique identity columns, and the game documents
// stored as plain TEXT (there is no jsonb).
public class AccountModelTests
{
    private static AppDbContext BuildContext()
    {
        // No connection needed - we only inspect model metadata, never query.
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite("Data Source=unused.db")
            .Options;
        return new AppDbContext(options);
    }

    [Fact]
    public void Account_MapsToAccountsTable_WithUniqueUsername()
    {
        using var ctx = BuildContext();
        var et = ctx.Model.FindEntityType(typeof(Account))!;

        Assert.Equal("accounts", et.GetTableName());
        Assert.Contains(et.GetIndexes(), i =>
            i.IsUnique && i.Properties.Count == 1 && i.Properties[0].Name == nameof(Account.Username));
    }

    [Fact]
    public void IngameId_IsUnique_AndAppAssigned()
    {
        using var ctx = BuildContext();
        var et = ctx.Model.FindEntityType(typeof(Account))!;

        // SQLite has no identity outside the primary key, so AccountStore assigns max+1.
        Assert.Contains(et.GetIndexes(), i =>
            i.IsUnique && i.Properties.Count == 1 && i.Properties[0].Name == nameof(Account.IngameId));
        Assert.Equal(Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never,
            et.FindProperty(nameof(Account.IngameId))!.ValueGenerated);
    }

    [Fact]
    public void GameDataColumns_AreText()
    {
        using var ctx = BuildContext();
        var et = ctx.Model.FindEntityType(typeof(Account))!;

        Assert.Equal("TEXT", et.FindProperty(nameof(Account.MdSaveInfo))!.GetColumnType());
        Assert.Equal("TEXT", et.FindProperty(nameof(Account.Egos))!.GetColumnType());
        Assert.Equal("TEXT", et.FindProperty(nameof(Account.ItemList))!.GetColumnType());
        // The lock column is the one game-data document that is nullable: NULL is the
        // "never initialized, seed the shipped defaults" state of a fresh account.
        Assert.Equal("TEXT", et.FindProperty(nameof(Account.ItemLocks))!.GetColumnType());
        Assert.True(et.FindProperty(nameof(Account.ItemLocks))!.IsNullable);
    }

    // There is no Discord identity any more; a leftover column would keep the OAuth shape alive.
    [Fact]
    public void DiscordIdColumn_IsGone()
    {
        using var ctx = BuildContext();
        var et = ctx.Model.FindEntityType(typeof(Account))!;

        Assert.Null(et.FindProperty("DiscordId"));
    }
}

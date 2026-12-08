using OpenLethe.Data;
using OpenLethe.Server;
using OpenLethe.Server.Defaults;
using OpenLethe.Server.Wire;

// The startup lock pass: the rows a private-server save must never lose, and the seed it
// repairs itself from when something rewrites ItemList wholesale.
public class ItemLocksTests
{
    private static Account NewAccount(string itemList = "[]", string? itemLocks = null) => new()
    {
        ItemList = itemList,
        ItemLocks = itemLocks,
    };

    private static List<AcquiredFromLostGlobalPieces> Items(Account account) =>
        AccountFields.Get<List<AcquiredFromLostGlobalPieces>>(account.ItemList) ?? new();

    [Fact]
    public void Shipped_LocksTheModuleAndLunacyRows()
    {
        var shipped = ItemLocks.Shipped();

        Assert.Equal(2, shipped.Count);
        Assert.Equal(99999, shipped.Single(l => l.item_id == 11).num); // Enkephalin Module
        Assert.Equal(1300, shipped.Single(l => l.item_id == 2).num);   // Free Lunacy
    }

    // A column that was never written (a fresh account, or a database from before locks
    // existed) is what the shipped defaults are for. The other neutral placeholders mean the
    // same thing; only a real "[]" is the player saying "lock nothing".
    [Fact]
    public void Read_UninitializedColumn_SeedsTheShippedDefaults()
    {
        Assert.Equal(2, ItemLocks.Read(null)!.Count);
        Assert.Equal(2, ItemLocks.Read("")!.Count);
        Assert.Equal(2, ItemLocks.Read("null")!.Count);
    }

    // The player saying "lock nothing" must survive the next start: no default comes back.
    [Fact]
    public void Read_EmptyList_MeansNothingLockedAndIsNotReseeded()
    {
        Assert.Empty(ItemLocks.Read("[]")!);

        var account = NewAccount(itemLocks: "[]");
        var result = ItemLocks.Apply(account);

        Assert.False(result.Changed);
        Assert.Empty(Items(account));
        Assert.Equal("[]", account.ItemLocks);
    }

    // A corrupt column must not be silently replaced: that would drop every lock the player set.
    [Fact]
    public void Read_UnreadableColumn_IsReportedAndLeftAlone()
    {
        Assert.Null(ItemLocks.Read("not json"));

        var account = NewAccount(itemList: """[{"item_id":20051,"num":3}]""", itemLocks: "not json");
        var result = ItemLocks.Apply(account);

        Assert.False(result.Changed);
        Assert.NotNull(result.Warning);
        Assert.Equal(3, Items(account).Single().num);
        Assert.Equal("not json", account.ItemLocks);
    }

    [Fact]
    public void Apply_FreshAccount_SeedsTheColumnAndTheInventory()
    {
        var account = NewAccount();

        var result = ItemLocks.Apply(account);

        Assert.True(result.Changed);
        Assert.Equal(2, result.Count);
        Assert.Contains("11=99999", result.Summary);
        Assert.Equal(2, ItemLocks.Read(account.ItemLocks)!.Count);

        var items = Items(account);
        Assert.Equal(99999, items.Single(i => i.item_id == 11).num);
        Assert.Equal(1300, items.Single(i => i.item_id == 2).num);
    }

    // The pass runs at every start, so a second run over the same account must write nothing.
    [Fact]
    public void Apply_IsIdempotent()
    {
        var account = NewAccount();
        Assert.True(ItemLocks.Apply(account).Changed);

        var inventory = account.ItemList;
        var second = ItemLocks.Apply(account);

        Assert.False(second.Changed);
        Assert.Empty(second.Summary);
        Assert.Equal(inventory, account.ItemList);
    }

    // The incident this pass exists for: the Limto SchemaCraft plugin granted its own reward by
    // replacing the whole ItemList, so the private-server rows were gone from the next login on.
    [Fact]
    public void Apply_RestoresRowsLostToAWholesaleRewrite()
    {
        var account = NewAccount(
            itemList: """[{"item_id":20051,"num":3}]""",
            itemLocks: """[{"item_id":11,"num":99999},{"item_id":2,"num":1300}]""");

        var result = ItemLocks.Apply(account);

        Assert.True(result.Changed);
        var items = Items(account);
        Assert.Equal(3, items.Count);
        Assert.Equal(99999, items.Single(i => i.item_id == 11).num);
        Assert.Equal(1300, items.Single(i => i.item_id == 2).num);
        Assert.Equal(3, items.Single(i => i.item_id == 20051).num); // the grant itself survives
    }

    [Fact]
    public void Apply_OverwritesARowThatDriftedFromItsLock()
    {
        var account = NewAccount(
            itemList: """[{"item_id":11,"num":50}]""",
            itemLocks: """[{"item_id":11,"num":99999}]""");

        Assert.True(ItemLocks.Apply(account).Changed);
        Assert.Equal(99999, Items(account).Single(i => i.item_id == 11).num);
    }

    [Fact]
    public void Serialize_RoundTripsThroughRead()
    {
        var column = ItemLocks.Serialize(new[] { new ItemLock { item_id = 11, num = 99999 } });

        var locks = ItemLocks.Read(column)!;
        Assert.Equal(11, locks.Single().item_id);
        Assert.Equal(99999, locks.Single().num);
    }
}

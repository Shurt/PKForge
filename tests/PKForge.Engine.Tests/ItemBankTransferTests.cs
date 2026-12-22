using PKForge.Domain;
using PKForge.Engine;
using PKHeX.Core;
using Xunit;

namespace PKForge.Engine.Tests;

/// <summary>The Item Bank screen's moves between the bank and any game: the bag and the bank
/// change together, a failed save write leaves both as they were, and a write that could not be
/// confirmed never takes the items off both sides.</summary>
public sealed class ItemBankTransferTests
{
    private static SaveEngineSession Blank(GameVersion version) =>
        new(BlankSaveFile.Get(version, "PKForge", LanguageID.English), null);

    private static int IdOf(ISaveEngineSession session, string englishName) =>
        Array.FindIndex(GameInfo.GetStrings("en").GetItemStrings(((SaveEngineSession)session).SaveFile.Context, ((SaveEngineSession)session).SaveFile.Version),
            name => string.Equals(name, englishName, StringComparison.OrdinalIgnoreCase));

    private static int Held(ISaveEngineSession session, int id) =>
        session.GetBag().SelectMany(p => p.Items).Where(i => i.Id == id).Sum(i => i.Count);

    private static string PouchOf(ISaveEngineSession session, int id) =>
        session.GetBag().First(p => session.GetPouchLegalItems(p.Name).Contains(id) && p.Name != "PCItems").Name;

    private sealed class Store(ItemBank start) : IItemBankStore
    {
        private readonly HashSet<string> _applied = [];
        public ItemBank Bank { get; private set; } = start;
        public int Writes { get; private set; }
        public ItemBank Read() => Bank;
        public bool Broken { get; set; }
        public void Save(ItemBank bank)
        {
            if (Broken) throw new IOException("The storage is full.");
            Bank = bank;
            Writes++;
        }

        public ItemBank Update(Func<ItemBank, ItemBank> change)
        {
            Save(change(Bank));
            return Bank;
        }

        public bool UpdateOnce(string key, Func<ItemBank, ItemBank> change)
        {
            if (!_applied.Add(key)) return false;
            Update(change);
            return true;
        }
    }

    private static (string Key, int Count, string Origins)[] Shape(ItemBank bank) =>
        [.. bank.Entries.Select(e => (e.Key, e.Count, string.Join(",", e.Origins.Select(o => $"{o.Game}/{o.Generation}x{o.Count}"))))];

    /// <summary>The save side of a move: runs the edit, then "writes" with the given ending.</summary>
    private static Func<Func<ISaveEngineSession, GenerationOutcome>, Task<TransferStep>> Writing(ISaveEngineSession session,
        Func<TransferStep>? write = null) => edit =>
    {
        var outcome = edit(session);
        return Task.FromResult(!outcome.Success ? TransferStep.Refused(outcome.Message) : write?.Invoke() ?? TransferStep.Done);
    };

    private static (Store Store, SaveEngineSession Platinum, int Potion) PlatinumWithPotions(int inBag, int banked = 0)
    {
        var platinum = Blank(GameVersion.Pt);
        var potion = IdOf(platinum, "Potion");
        platinum.SetItemCount(PouchOf(platinum, potion), potion, inBag);
        return (new Store(banked == 0 ? ItemBank.Empty : Potions(banked)), platinum, potion);
    }

    private static ItemBank Potions(int count) => ItemBank.Empty.Deposit(PotionKey, "Potion", count, "Platinum", 4);

    private static readonly string PotionKey = ItemBankKeys.Item(17);

    [Fact]
    public async Task DepositFromPlatinumThenWithdrawIntoHeartGold()
    {
        var (store, platinum, potion) = PlatinumWithPotions(12);
        using var _ = platinum;
        var writes = 0;

        var sent = await ItemBankTransfer.DepositAsync(store, Writing(platinum, () =>
        {
            writes++;
            Assert.Equal(5, store.Bank.CountOf(PotionKey)); // banked before the bag lets go
            return TransferStep.Done;
        }), PouchOf(platinum, potion), potion, 5);
        Assert.True(sent.Success, sent.Message);
        Assert.Equal(5, sent.Moved);
        Assert.Equal(7, Held(platinum, potion));
        Assert.Equal(5, store.Bank.CountOf(PotionKey));

        using var heartGold = Blank(GameVersion.HG);
        var back = await ItemBankTransfer.WithdrawAsync(store, Writing(heartGold, () =>
        {
            writes++;
            Assert.Equal(5, store.Bank.CountOf(PotionKey)); // still banked until the save holds them
            return TransferStep.Done;
        }), PotionKey, 3, "Potion");
        Assert.True(back.Success, back.Message);
        Assert.Equal(3, Held(heartGold, IdOf(heartGold, "Potion")));
        Assert.Equal(2, store.Bank.CountOf(PotionKey));
        Assert.Equal(2, writes);
    }

    [Fact]
    public async Task ARefusedSaveWriteLeavesTheBankAsItWas()
    {
        var start = Potions(4);
        var store = new Store(start);
        using var heartGold = Blank(GameVersion.HG);

        var result = await ItemBankTransfer.WithdrawAsync(store,
            Writing(heartGold, () => TransferStep.Refused("The file changed since it was opened.")), PotionKey, 4, "Potion");

        Assert.False(result.Success);
        Assert.Contains("stay banked", result.Message);
        Assert.Contains("file changed", result.Message);
        Assert.Equal(Shape(start), Shape(store.Bank));
        Assert.Equal(0, store.Writes);
    }

    [Fact]
    public async Task AWithdrawalThatCouldNotBeConfirmedKeepsTheItemsBanked()
    {
        var store = new Store(Potions(4));
        using var heartGold = Blank(GameVersion.HG);

        var result = await ItemBankTransfer.WithdrawAsync(store,
            Writing(heartGold, () => TransferStep.From(new SaveWriteFailedException("The card was removed.", new IOException("gone")))),
            PotionKey, 3, "Potion");

        Assert.False(result.Success);
        Assert.Contains("may be in both", result.Message);
        Assert.Equal(4, store.Bank.CountOf(PotionKey));
    }

    [Fact]
    public async Task ADepositThatCouldNotBeConfirmedKeepsTheItemsBanked()
    {
        var (store, platinum, potion) = PlatinumWithPotions(10);
        using var _ = platinum;

        var result = await ItemBankTransfer.DepositAsync(store,
            Writing(platinum, () => TransferStep.From(new SaveWriteFailedException("The card was removed.", new IOException("gone")))),
            PouchOf(platinum, potion), potion, 5);

        // The bag on disk may already be short of them, so the bank's copy is the only sure one.
        Assert.False(result.Success);
        Assert.Contains("may be in both", result.Message);
        Assert.Equal(5, store.Bank.CountOf(PotionKey));
    }

    /// <summary>Only this move is undone, not whatever else the bank took meanwhile.</summary>
    [Fact]
    public async Task ARefusedWriteUndoesOnlyItsOwnMove()
    {
        var (store, platinum, potion) = PlatinumWithPotions(10, banked: 4);
        using var _ = platinum;

        var result = await ItemBankTransfer.DepositAsync(store, Writing(platinum, () =>
        {
            store.Update(bank => bank.Deposit(ItemBankKeys.Item(1), "Master Ball", 1, "Emerald", 3)
                .Deposit(PotionKey, "Potion", 2, "Crystal", 2));
            return TransferStep.Refused("The file changed since it was opened.");
        }), PouchOf(platinum, potion), potion, 5);

        Assert.False(result.Success);
        Assert.Equal(1, store.Bank.CountOf(ItemBankKeys.Item(1)));
        Assert.Equal(6, store.Bank.CountOf(PotionKey)); // 4 + 2 from the meantime; the 5 deposited went back
    }

    [Fact]
    public async Task ABankThatCannotBeWrittenStopsADepositBeforeTheSave()
    {
        var (store, platinum, potion) = PlatinumWithPotions(10);
        using var _ = platinum;
        store.Broken = true;
        var written = false;

        var result = await ItemBankTransfer.DepositAsync(store, Writing(platinum, () => { written = true; return TransferStep.Done; }),
            PouchOf(platinum, potion), potion, 5);

        Assert.False(result.Success);
        Assert.False(written);
    }

    [Fact]
    public async Task ABankThatCannotBeWrittenAfterAWithdrawalSaysTheItemsAreInBoth()
    {
        var store = new Store(Potions(4)) { Broken = true };
        using var heartGold = Blank(GameVersion.HG);

        var result = await ItemBankTransfer.WithdrawAsync(store, Writing(heartGold), PotionKey, 3, "Potion");

        Assert.True(result.Success); // the save holds them
        Assert.Contains("still shows them", result.Message);
        Assert.Equal(4, store.Bank.CountOf(PotionKey));
    }

    [Fact]
    public async Task ABlockedWriteNeverTouchesTheBank()
    {
        var store = new Store(Potions(4));
        var result = await ItemBankTransfer.DepositAsync(store, _ => Task.FromResult(TransferStep.Refused("Hardcore mode is on.")), "Items", 17, 1);
        Assert.False(result.Success);
        Assert.Equal("Hardcore mode is on.", result.Message);
        Assert.Equal(0, store.Writes);
    }

    [Fact]
    public async Task KeyItemsAreRefusedBeforeAnythingIsWritten()
    {
        var store = new Store(ItemBank.Empty);
        using var platinum = Blank(GameVersion.Pt);
        var bike = IdOf(platinum, "Bicycle");
        platinum.SetItemCount("KeyItems", bike, 1);
        var written = false;

        var result = await ItemBankTransfer.DepositAsync(store, Writing(platinum, () => { written = true; return TransferStep.Done; }),
            "KeyItems", bike, 1);

        Assert.False(result.Success);
        Assert.Equal("Key items stay with their game.", result.Message);
        Assert.False(written);
        Assert.Equal(0, store.Writes);
    }

    [Fact]
    public async Task AnItemTheGameLacksIsRefused()
    {
        var store = new Store(ItemBank.Empty.Deposit(ItemBankKeys.Item(1606), "Ability Patch", 1, "Sword", 8));
        using var heartGold = Blank(GameVersion.HG);
        var result = await ItemBankTransfer.WithdrawAsync(store, Writing(heartGold), ItemBankKeys.Item(1606), 1, "Ability Patch");
        Assert.False(result.Success);
        Assert.Equal(0, store.Writes);
    }

    [Fact]
    public void ThrowingAwayTakesOnlyFromTheBank()
    {
        var store = new Store(ItemBank.Empty.Deposit(ItemBankKeys.Item(17), "Potion", 4, "Platinum", 4));
        var result = ItemBankTransfer.Discard(store, ItemBankKeys.Item(17), 9, "Potion");
        Assert.True(result.Success);
        Assert.Equal(4, result.Moved);
        Assert.Empty(store.Bank.Entries);
    }
}

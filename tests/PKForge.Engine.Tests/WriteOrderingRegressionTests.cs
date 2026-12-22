using PKForge.Domain;
using PKHeX.Core;
using Xunit;

namespace PKForge.Engine.Tests;

/// <summary>Things recorded beside a save write happen only for writes that happened: Pokémon
/// History learns a trip once the save holding it is written.</summary>
public sealed class WriteOrderingRegressionTests
{
    private static PK5 Pikachu()
    {
        var pk = new PK5
        {
            Species = (ushort)Species.Pikachu, CurrentLevel = 40, Version = GameVersion.W, Language = (int)LanguageID.English,
            OriginalTrainerName = "Sof", TID16 = 24680, SID16 = 13579, Ball = (byte)Ball.Poke, MetLevel = 20, PID = 0x2468_ACE1,
            Nature = (Nature)(0x2468_ACE1 % 25), OriginalTrainerFriendship = 120,
        };
        pk.Gender = EntityGender.GetFromPID((ushort)Species.Pikachu, pk.PID);
        pk.ClearNickname();
        pk.SetMoves([(ushort)Move.ThunderShock, (ushort)Move.QuickAttack]);
        pk.RefreshAbility(0);
        pk.ResetPartyStats();
        pk.HealPP();
        pk.RefreshChecksum();
        return pk;
    }

    /// <summary>Finding 15: Serialize() saved the pending trips. A transfer preview, the hex editor or
    /// a write that was then refused left a trip (and an arrival baseline) that never happened.</summary>
    [Fact]
    public void Pokemon_history_learns_a_trip_only_when_the_written_save_holds_it()
    {
        var store = new InMemoryPokemonHistoryStore();
        using var sword = new SaveEngineSession(BlankSaveFile.Get(GameVersion.SW, "Sof", LanguageID.English), null)
        {
            HistorySource = () => store,
        };
        var mon = Pikachu();
        Assert.NotNull(sword.ImportSlotWithReport(0, 0, mon.Data.ToArray(), out var refusal, EntityBytes.FormatOf(mon)) ?? throw new InvalidOperationException(refusal));
        Assert.Equal(1, sword.PendingHistoryCount);

        // A preview, the hex editor's baseline, a structural round-trip check: all serialize, none writes.
        _ = sword.Serialize();
        _ = sword.ValidateUnchangedRoundTrip();
        Assert.Empty(store.All());
        Assert.Equal(1, sword.PendingHistoryCount);

        // The write path calls this once the save is written.
        ((ISaveEngineSession)sword).CommitHistory();
        Assert.Single(store.All());
        Assert.Equal(0, sword.PendingHistoryCount);
    }

    /// <summary>A move whose source keeps its Pokémon is undone, so its trip waits until both sides are settled.</summary>
    [Fact]
    public void Pokemon_history_waits_for_a_move_that_may_be_taken_back()
    {
        var store = new InMemoryPokemonHistoryStore();
        using var sword = new SaveEngineSession(BlankSaveFile.Get(GameVersion.SW, "Sof", LanguageID.English), null)
        {
            HistorySource = () => store,
        };
        var mon = Pikachu();
        Assert.NotNull(sword.ImportSlotWithReport(0, 0, mon.Data.ToArray(), out _, EntityBytes.FormatOf(mon)));

        // Held while the source may still refuse to let go: later writes of the session (the undo) record nothing.
        var remember = ((ISaveEngineSession)sword).HoldHistory();
        ((ISaveEngineSession)sword).CommitHistory();
        Assert.Empty(store.All());

        remember();
        Assert.Single(store.All());
    }

    [Theory]
    [InlineData(TransferStepResult.Done, TransferStepResult.Done, true)]
    [InlineData(TransferStepResult.Uncertain, TransferStepResult.Done, true)] // the destination keeps them
    [InlineData(TransferStepResult.Refused, TransferStepResult.Refused, true)] // both hold them
    [InlineData(TransferStepResult.Refused, TransferStepResult.Done, false)] // undone
    public async Task A_move_is_remembered_only_when_the_destination_keeps_it(TransferStepResult release, TransferStepResult undo, bool remembered)
    {
        var count = 0;
        await BankTransfers.MoveAsync(1, "Sword", () => Task.FromResult(TransferStep.Done),
            () => Task.FromResult(new TransferStep(release)), () => Task.FromResult(new TransferStep(undo)), () => count++);
        Assert.Equal(remembered ? 1 : 0, count);
    }

    [Theory]
    [InlineData(TransferStepResult.Refused)]
    [InlineData(TransferStepResult.Uncertain)]
    public async Task A_write_that_was_not_confirmed_is_never_remembered(TransferStepResult write)
    {
        var count = 0;
        await BankTransfers.MoveAsync(1, "Sword", () => Task.FromResult(new TransferStep(write)),
            null, () => Task.FromResult(TransferStep.Done), () => count++);
        Assert.Equal(0, count);
    }
}

using PKForge.Domain;
using PKForge.Infrastructure;
using PKHeX.Core;
using Xunit;

namespace PKForge.Engine.Tests;

/// <summary>Transfers into a save on storage, through the real writer: one write, all or nothing,
/// and an answer that never calls an unverified write a refusal.</summary>
public sealed class TransferServiceTests
{
    private const string Doc = "content://black2";
    private readonly SaveEngine _engine = new();
    private readonly MemoryAccess _access = new();
    private readonly SaveSessionService _sessions;
    private readonly SafeSaveWriter _writer;
    private readonly TransferService _transfer;

    public TransferServiceTests()
    {
        _access.Files[Doc] = Black2();
        _sessions = new SaveSessionService(_access, _engine);
        _writer = new SafeSaveWriter(_engine, new NullBackups(), _access, sessions: _sessions);
        _transfer = new TransferService(_engine, _writer, _access, _sessions);
    }

    private static DetectedSave Target(string id = Doc) => new(id, "black2.sav", "Black 2", EmulatorKind.MelonDS, false, null, 5);

    private static PK5 Mon(ushort species)
    {
        var mon = new PK5
        {
            Species = species, CurrentLevel = 30, Version = GameVersion.B2, OriginalTrainerName = "Sof", Language = 2,
            PID = 0x12345678u + species, Move1 = 33, MetLocation = 30, MetLevel = 30, Nickname = SpeciesName.GetSpeciesNameGeneration(species, 2, 5),
        };
        mon.RefreshChecksum();
        return mon;
    }

    private static byte[] Black2(params ushort[] species)
    {
        var save = BlankSaveFile.Get(GameVersion.B2, "Sof", LanguageID.English);
        for (var i = 0; i < species.Length; i++)
            save.SetBoxSlotAtIndex(Mon(species[i]), 0, i, EntityImportSettings.None);
        return save.Write().ToArray();
    }

    private static TransferItem Item(ushort species) => new(Mon(species).Data.ToArray(), "PK5", $"mon{species}");

    private int[] Stored(string id = Doc)
    {
        using var session = _engine.OpenSession(_access.Files[id]);
        return [.. session.Snapshot.Slots.Where(s => s.Box >= 0 && s.Species is not null).Select(s => (int)s.Species!)];
    }

    [Fact]
    public async Task ABatchLandsInOneWriteAndCanBeTakenBack()
    {
        var (step, arrivals, _) = await _transfer.SendAsync([Item(25), Item(133)], Target(), "arrived");

        Assert.True(step.IsDone, step.Reason);
        Assert.Equal(1, _access.Writes);
        Assert.Equal([25, 133], Stored());

        Assert.True((await _transfer.TakeBackAsync(Target(), arrivals, "back")).IsDone);
        Assert.Empty(Stored());
    }

    [Fact]
    public async Task TwoSendsInARowKeepBoth()
    {
        Assert.True((await _transfer.SendAsync([Item(25)], Target(), "one")).Step.IsDone);
        Assert.True((await _transfer.SendAsync([Item(133)], Target(), "two")).Step.IsDone);
        Assert.Equal([25, 133], Stored());
    }

    [Fact]
    public async Task AMonThatCannotEnterRefusesTheWholeBatchByName()
    {
        var before = _access.Files[Doc].ToArray();
        var (step, _, _) = await _transfer.SendAsync([Item(25), new TransferItem(new byte[7], null, "Broken")], Target(), "arrived");

        Assert.Equal(TransferStepResult.Refused, step.Result);
        Assert.Contains("Broken", step.Reason);
        Assert.Equal(before, _access.Files[Doc]);
        Assert.Equal(0, _access.Writes);

        var preview = await _transfer.PreviewAsync([Item(25), new TransferItem(new byte[7], null, "Broken")], Target());
        Assert.False(preview.Success);
        Assert.Contains("Broken", preview.Message);
    }

    [Fact]
    public async Task AWriteThatBreaksOffIsUncertainNotRefused()
    {
        _access.BreakNextWrite = true;
        var (step, _, _) = await _transfer.SendAsync([Item(25)], Target(), "arrived");
        Assert.Equal(TransferStepResult.Uncertain, step.Result);
    }

    [Fact]
    public async Task ASaveThatChangedMeanwhileIsRefused()
    {
        _access.ChangeAfterFirstRead = Black2(4);
        var (step, _, _) = await _transfer.SendAsync([Item(25)], Target(), "arrived");
        Assert.Equal(TransferStepResult.Refused, step.Result);
        Assert.Equal([4], Stored());
    }

    [Fact]
    public async Task TheOpenSaveIsNeverWrittenBehindItsOwnSession()
    {
        await _sessions.OpenAsync(new PickedDocument(Doc, "black2.sav"));
        var (step, _, _) = await _transfer.SendAsync([Item(25)], Target(), "arrived");
        Assert.Equal(TransferStepResult.Refused, step.Result);
        Assert.Contains("is open", step.Reason);
        Assert.Equal(0, _access.Writes);
    }

    [Fact]
    public async Task TwoSendsToTheConnectedGameNeverShareASlot()
    {
        // Pikachu then Eevee left only Eevee: both were planned from the picture taken at open.
        var opened = await _sessions.OpenAsync(new PickedDocument(Doc, "black2.sav"));
        foreach (var species in new ushort[] { 25, 133 })
        {
            var live = _sessions.CurrentSession!;
            Assert.Null(BankTransfers.Land(live, [Item(species)], null, "Black 2", out _));
            var candidate = live.Serialize();
            Assert.Null(_transfer.LostOnTheWay(live, candidate));
            await _writer.WriteAsync(Doc, _sessions.Current!.Snapshot, candidate);
            _sessions.MarkWritten(Doc, candidate);
        }
        Assert.Equal([25, 133], Stored());
        Assert.All(opened.Snapshot.Slots, s => Assert.Null(s.Species)); // the stale picture still says empty
    }

    [Fact]
    public async Task APreviewNamesWhoLosesWhat()
    {
        var zoroark = new PA8 { Species = (ushort)Species.Zoroark, Form = 1, CurrentLevel = 50, Move1 = (ushort)Move.ShadowBall,
            Version = GameVersion.PLA, Language = 2, OriginalTrainerName = "TEST", Nickname = "Zoroark" };
        zoroark.RefreshChecksum();
        var preview = await _transfer.PreviewAsync([Item(25), new TransferItem(zoroark.Data.ToArray(), "PA8", "Ghostly")], Target());

        Assert.True(preview.Success, preview.Message);
        Assert.Contains(preview.Preview!.Warnings, w => w.StartsWith("Ghostly:") && w.Contains("Form 1 of Zoroark"));
        Assert.Empty(Stored());
        Assert.Equal(0, _access.Writes);
    }

    // ── The Item Bank through the real writer ───────────────────────────────

    private const int Potion = 17;
    private static readonly string PotionKey = ItemBankKeys.Item(Potion);

    private (ItemBankStore Bank, int Held) BlackWithPotions(int count, int banked)
    {
        _access.Files[Doc] = Edited(s => s.SetItemCount("Medicine", Potion, count));
        var bank = new ItemBankStore(Path.Combine(Path.GetTempPath(), "pkforge-tests", Guid.NewGuid().ToString("N")));
        if (banked > 0) bank.Save(ItemBank.Empty.Deposit(PotionKey, "Potion", banked, "Platinum", 4));
        return (bank, PotionsStored());
    }

    private byte[] Edited(Action<ISaveEngineSession> edit)
    {
        using var session = _engine.OpenSession(_access.Files[Doc]);
        edit(session);
        return session.Serialize().ToArray();
    }

    private int PotionsStored()
    {
        using var session = _engine.OpenSession(_access.Files[Doc]);
        return session.GetBag().SelectMany(p => p.Items).Where(i => i.Id == Potion).Sum(i => i.Count);
    }

    [Fact]
    public async Task ItemsMoveBetweenTheItemBankAndASaveOnStorage()
    {
        var (bank, held) = BlackWithPotions(10, banked: 0);
        Assert.Equal(10, held);

        var sent = await ItemBankTransfer.DepositAsync(bank, edit => _transfer.EditAsync(Target(), edit), "Medicine", Potion, 4);
        Assert.True(sent.Success, sent.Message);
        Assert.Equal((6, 4), (PotionsStored(), bank.Read().CountOf(PotionKey)));

        var back = await ItemBankTransfer.WithdrawAsync(bank, edit => _transfer.EditAsync(Target(), edit), PotionKey, 3, "Potion");
        Assert.True(back.Success, back.Message);
        Assert.Equal((9, 1), (PotionsStored(), bank.Read().CountOf(PotionKey)));
        Assert.Equal(9, await _transfer.ReadAsync(Target(), s => s.GetBag().SelectMany(p => p.Items).Single(i => i.Id == Potion).Count));
    }

    [Fact]
    public async Task AnItemMoveWhoseWriteBreaksOffNeverLosesItems()
    {
        var (bank, _) = BlackWithPotions(10, banked: 5);

        _access.BreakNextWrite = true;
        var deposit = await ItemBankTransfer.DepositAsync(bank, edit => _transfer.EditAsync(Target(), edit), "Medicine", Potion, 4);
        Assert.False(deposit.Success);
        Assert.Equal(9, bank.Read().CountOf(PotionKey)); // the bag may already be short of them

        _access.Files[Doc] = Black2();
        _access.BreakNextWrite = true;
        var withdrawal = await ItemBankTransfer.WithdrawAsync(bank, edit => _transfer.EditAsync(Target(), edit), PotionKey, 3, "Potion");
        Assert.False(withdrawal.Success);
        Assert.Equal(9, bank.Read().CountOf(PotionKey)); // the bag may never have got them
    }

    [Fact]
    public async Task AnItemMoveOnASaveThatChangedMeanwhileLeavesBothSides()
    {
        var (bank, _) = BlackWithPotions(10, banked: 5);
        _access.ChangeAfterFirstRead = Edited(s => s.SetItemCount("Medicine", Potion, 2));

        var result = await ItemBankTransfer.DepositAsync(bank, edit => _transfer.EditAsync(Target(), edit), "Medicine", Potion, 4);

        Assert.False(result.Success);
        Assert.Equal((2, 5), (PotionsStored(), bank.Read().CountOf(PotionKey)));
    }

    [Fact]
    public async Task TheOpenGamesBagIsNotEditedBehindItsSession()
    {
        await _sessions.OpenAsync(new PickedDocument(Doc, "black2.sav"));
        var step = await _transfer.EditAsync(Target(), _ => new GenerationOutcome(true, "x"));
        Assert.Equal(TransferStepResult.Refused, step.Result);
        Assert.Equal(0, _access.Writes);
    }

    private sealed class NullBackups : IBackupService
    {
        public ValueTask<BackupReceipt> CreateAsync(SaveSnapshot source, string? changeDescription = null, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(new BackupReceipt("backup-0000000000", DateTimeOffset.UtcNow, "sha"));
        public ValueTask<IReadOnlyList<BackupInfo>> ListAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(string backupId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class MemoryAccess : ISaveFileAccess
    {
        public Dictionary<string, byte[]> Files { get; } = [];
        public int Writes { get; private set; }
        public bool BreakNextWrite { get; set; }
        public byte[]? ChangeAfterFirstRead { get; set; }

        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(string documentId, CancellationToken cancellationToken = default)
        {
            var bytes = Files[documentId].ToArray();
            if (ChangeAfterFirstRead is { } changed) (Files[documentId], ChangeAfterFirstRead) = (changed, null);
            return ValueTask.FromResult<ReadOnlyMemory<byte>>(bytes);
        }

        public ValueTask WriteAsync(string documentId, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
        {
            Writes++;
            if (BreakNextWrite)
            {
                BreakNextWrite = false;
                Files[documentId] = bytes[..(bytes.Length / 2)].ToArray();
                throw new IOException("card pulled");
            }
            Files[documentId] = bytes.ToArray();
            return ValueTask.CompletedTask;
        }
    }
}

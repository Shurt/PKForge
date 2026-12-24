using PKForge.Domain;
using PKForge.Infrastructure;
using PKHeX.Core;
using Xunit;

namespace PKForge.Engine.Tests;

/// <summary>Opening another copy asks first when the open save holds edits its file does not.</summary>
[Collection(nameof(LegalityEraCollection))] // opening a Game Boy save sets PKHeX's process-wide era
public sealed class SaveSessionUnwrittenEditsTests
{
    private sealed class OneFile(byte[] bytes) : ISaveFileAccess
    {
        public ValueTask<ReadOnlyMemory<byte>> ReadAsync(string documentId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ReadOnlyMemory<byte>>(bytes);
        public ValueTask WriteAsync(string documentId, ReadOnlyMemory<byte> written, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Nothing here writes.");
    }

    /// <summary>A cartridge's Yellow: PKHeX tidies the leftover after the party list's terminator.</summary>
    private static byte[] Yellow()
    {
        var save = BlankSaveFile.Get(GameVersion.YW, "ASH", LanguageID.English);
        var mon = save.BlankPKM;
        mon.Species = 25;
        mon.CurrentLevel = 10;
        mon.OriginalTrainerName = "ASH";
        mon.Nickname = "PIKACHU";
        mon.Move1 = 33;
        save.SetPartySlotAtIndex(mon, 0, EntityImportSettings.None);
        save.SetBoxSlotAtIndex(mon, 0, 0, EntityImportSettings.None);
        var file = save.Write().ToArray();
        file[0x2F2C + 3] = 0x99;
        byte sum = 0;
        for (var i = 0x2598; i < 0x3523; i++) sum += file[i];
        file[0x3523] = (byte)~sum;
        return file;
    }

    [Fact]
    public async Task AnUntouchedCartridgeSaveHasNoUnwrittenEditsAndAnEditedOneDoes()
    {
        var file = Yellow();
        var sessions = new SaveSessionService(new OneFile(file), new SaveEngine());
        Assert.False(sessions.HasUnwrittenEdits());
        await sessions.OpenAsync(new PickedDocument("yellow", "yellow.sav"));

        Assert.False(sessions.CurrentSession!.Serialize().Span.SequenceEqual(file));
        Assert.False(sessions.HasUnwrittenEdits());

        sessions.CurrentSession.ApplyEdit(0, 0, new EntityEdit(Level: 30));
        Assert.True(sessions.HasUnwrittenEdits());
        sessions.MarkWritten("yellow", sessions.CurrentSession.Serialize());
        Assert.False(sessions.HasUnwrittenEdits());

        // Leave the process-wide era as other tests expect it.
        using var modern = new SaveEngineSession(BlankSaveFile.Get(GameVersion.SW, "ASH", LanguageID.English), null);
        modern.MakeActive();
    }
}

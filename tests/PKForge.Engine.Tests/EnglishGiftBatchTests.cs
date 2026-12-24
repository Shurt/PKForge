using PKForge.Domain;
using PKForge.Engine;
using PKForge.Infrastructure;
using PKHeX.Core;
using Xunit;

namespace PKForge.Engine.Tests;

[Collection(EventDatabaseCollection.Name)]
public sealed class EnglishGiftBatchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"pkforge-batch-{Guid.NewGuid():N}");

    [Fact]
    public void PreviewIsReadOnlyAndReceiveFillsHolesAcrossUnlockedBoxes()
    {
        using var session = (SaveEngineSession)new SaveEngine().OpenBlankSession(GameVersion.B);
        var save = session.SaveFile;
        var original = new PK5 { Species = 25, PID = 123, Nickname = "Keep" };
        for (var i = 0; i < save.BoxSlotCount; i++)
            if (i != 1) save.SetBoxSlotAtIndex(original, i, EntityImportSettings.None);
        save.SetPartySlotAtIndex(original, 0, EntityImportSettings.None);
        var before = session.Serialize().ToArray();
        var occupied = save.GetBoxSlotAtIndex(0).Data.ToArray();

        var batch = EnglishGiftBatch.Prepare(session, 0, false, false, new HashSet<int> { 1 });
        Assert.True(batch.Count > 1);
        Assert.Equal(before, session.Serialize().ToArray());
        Assert.True(batch.Apply(session).Success);
        Assert.False(batch.Apply(session).Success);

        using var reopened = new SaveEngineSession(session.Serialize());
        var result = reopened.SaveFile;
        Assert.Equal(original.PID, result.GetPartySlotAtIndex(0).PID);
        for (var i = 0; i < save.BoxSlotCount; i++)
        {
            if (i != 1) Assert.Equal(occupied, result.GetBoxSlotAtIndex(i).Data.ToArray());
            Assert.Equal(0, result.GetBoxSlotAtIndex(1, i).Species);
        }
        Assert.NotEqual(0, result.GetBoxSlotAtIndex(0, 1).Species);
        Assert.NotEqual(0, result.GetBoxSlotAtIndex(2, 0).Species);
        var received = result.BoxData.Where(pk => pk.Species != 0 && pk.PID != original.PID).ToArray();
        Assert.Equal(batch.Count, received.Length);
        Assert.All(received, pk => Assert.Equal((int)LanguageID.English, pk.Language));
    }

    [Fact]
    public void OneFreeSlotIsNotEnoughAndStalePreviewsNeverPartiallyWrite()
    {
        using var session = (SaveEngineSession)new SaveEngine().OpenBlankSession(GameVersion.B);
        var save = session.SaveFile;
        var locked = Enumerable.Range(1, save.BoxCount - 1).ToHashSet();
        var batch = EnglishGiftBatch.Prepare(session, 0, false, false);
        var original = new PK5 { Species = 25, PID = 123 };
        save.SetBoxSlotAtIndex(original, batch.Count - 1, EntityImportSettings.None);
        Assert.False(batch.Apply(session).Success);
        Assert.Equal(0, save.GetBoxSlotAtIndex(0).Species);
        Assert.Equal(original.PID, save.GetBoxSlotAtIndex(batch.Count - 1).PID);

        for (var i = 1; i < save.BoxSlotCount; i++)
            save.SetBoxSlotAtIndex(original, i, EntityImportSettings.None);
        var tooLarge = EnglishGiftBatch.Prepare(session, 0, false, false, locked);
        Assert.Equal(1, tooLarge.Available);
        Assert.False(tooLarge.Fits);
        Assert.False(tooLarge.Apply(session).Success);
        Assert.Equal(0, save.GetBoxSlotAtIndex(0).Species);
    }

    [Fact]
    public void LetsGoOnlyAppendsAndStopsBeforeALockedBox()
    {
        using var session = (SaveEngineSession)new SaveEngine().OpenBlankSession(GameVersion.GP);
        var save = Assert.IsType<SAV7b>(session.SaveFile);
        for (var i = 0; i < save.BoxSlotCount - 1; i++)
            save.SetBoxSlotAtIndex(new PB7 { Species = 25, PID = (uint)i + 1 }, i, EntityImportSettings.None);
        save.Storage.Count = save.BoxSlotCount - 1;
        var locked = new HashSet<int> { 1 };
        var batch = EnglishGiftBatch.Prepare(session, 0, false, false, locked);
        Assert.Equal(1, batch.Available);
        Assert.False(batch.Apply(session).Success);

        locked.Clear();
        batch = EnglishGiftBatch.Prepare(session, 0, false, false, locked);
        Assert.True(batch.Apply(session).Success);
        Assert.Equal(save.BoxSlotCount - 1 + batch.Count, save.Storage.Count);
        Assert.All(save.BoxData.Take(save.Storage.Count), pk => Assert.NotEqual(0, pk.Species));
    }

    [Fact]
    public void RefusesNewBoxLocksChangedTrainerAndDifferentSession()
    {
        using var session = (SaveEngineSession)new SaveEngine().OpenBlankSession(GameVersion.SL);
        using var other = new SaveEngine().OpenBlankSession(GameVersion.SL);
        var locked = new HashSet<int>();
        var batch = EnglishGiftBatch.Prepare(session, 0, false, false, locked);
        Assert.True(batch.Fits);
        Assert.False(batch.Apply(other).Success);
        locked.Add(0);
        Assert.False(batch.Apply(session).Success);
        locked.Clear();
        session.SaveFile.TID16++;
        Assert.False(batch.Apply(session).Success);
        Assert.All(session.SaveFile.BoxData, pk => Assert.Equal(0, pk.Species));
    }

    [Fact]
    public void NewOnlyUsesPersistedGalleryMarksBeforeCheckingCapacity()
    {
        using var session = (SaveEngineSession)new SaveEngine().OpenBlankSession(GameVersion.SN);
        var save = session.SaveFile;
        var path = Path.Combine(_root, "injected-gifts.json");
        var history = new InjectedGiftHistory(path);
        Write(3901);
        Write(3902, species: Species.Furret);
        EncounterEvent.RefreshMGDB(_root);
        EventDatabaseService.IndexArchive(_root);

        var gallery = new EventDatabaseService();
        var profile = gallery.GetSaveProfile(session)!;
        var gifts = gallery.GetGifts(session);
        var oldGift = gifts.Single(g => g.Title == "Batch 3901");
        var newGift = gifts.Single(g => g.Title == "Batch 3902");
        history.Record(InjectedGiftHistory.KeyFor(oldGift, profile));
        history.Record(InjectedGiftHistory.KeyFor(newGift, profile with { GameLabel = "Moon" }));
        var reloaded = new InjectedGiftHistory(path);

        // Leave one slot less than the complete set needs.
        var total = EnglishGiftBatch.Prepare(session, 0, true, true).Count;
        var original = new PK7 { Species = 25, PID = 123 };
        for (var i = total - 1; i < save.BoxSlotCount; i++)
            save.SetBoxSlotAtIndex(original, i, EntityImportSettings.None);
        var locked = Enumerable.Range(1, save.BoxCount - 1).ToHashSet();
        var batch = EnglishGiftBatch.Prepare(session, 0, true, true, locked);
        Assert.Equal(1, batch.CountInjected(reloaded));
        Assert.False(batch.Fits);
        Assert.Equal(1, batch.ExcludeInjected(reloaded));
        Assert.True(batch.Fits);
        Assert.Equal(batch.Available, batch.Count);
        Assert.False(reloaded.IsInjected(InjectedGiftHistory.KeyFor(newGift, profile)));
        Assert.True(batch.Apply(session).Success);
        Assert.Contains(save.BoxData, pk => pk.Species == (ushort)Species.Furret);
        Assert.DoesNotContain(save.BoxData, pk => pk.Species == (ushort)Species.Sentret);
        Assert.Equal(original.PID, save.GetBoxSlotAtIndex(total - 1).PID);
    }

    [Fact]
    public void RerunningABatchAfterReloadCanSkipEverythingOrIncludeRepeats()
    {
        using var session = new SaveEngine().OpenBlankSession(GameVersion.B);
        var path = Path.Combine(_root, "injected-gifts.json");
        var original = EnglishGiftBatch.Prepare(session, 0, false, false);
        Assert.True(original.Apply(session).Success);
        original.RecordHistory(new InjectedGiftHistory(path), null);

        using var reopened = new SaveEngineSession(session.Serialize());
        var history = new InjectedGiftHistory(path);
        var before = reopened.Serialize().ToArray();
        var repeat = EnglishGiftBatch.Prepare(reopened, 0, false, false);
        Assert.Equal(original.Count, repeat.CountInjected(history));
        Assert.Equal(original.Count, repeat.ExcludeInjected(history));
        Assert.Equal(0, repeat.Count);
        Assert.False(repeat.Apply(reopened).Success);
        Assert.Equal(before, reopened.Serialize().ToArray());

        var all = EnglishGiftBatch.Prepare(reopened, 0, false, false);
        Assert.Equal(original.Count, all.Count);
        Assert.True(all.Apply(reopened).Success);
        Assert.Equal(original.Count * 2, reopened.SaveFile.BoxData.Count(pk => pk.Species != 0));
    }

    [Theory]
    [InlineData(false, false, 3)]
    [InlineData(true, false, 2)]
    [InlineData(false, true, 2)]
    [InlineData(true, true, 1)]
    public void FiltersUseCardAndDeliveredPokemonTogether(bool shinyOnly, bool ownOtOnly, int expected)
    {
        using var session = (SaveEngineSession)new SaveEngine().OpenBlankSession(GameVersion.SN);
        var save = session.SaveFile;
        save.ID32 = 7654321;
        var baseline = EnglishGiftBatch.Prepare(session, 0, shinyOnly, ownOtOnly).Count;
        Write(3901);
        Write(3901, raw: true); // same distribution without the restrictions
        Write(3902, shiny: false);
        Write(3903, own: false); // name matches but trainer IDs do not
        Write(3904, games: "USUM", raw: true);
        Write(3905, language: "FRE", raw: true);
        Write(3906, restrictVersion: 2); // Moon only
        Write(3907, restrictLanguage: 1);
        Write(3908, pokemonLanguage: 1); // English card giving a Japanese Pokémon
        EncounterEvent.RefreshMGDB(_root);
        EventDatabaseService.IndexArchive(_root);

        var batch = EnglishGiftBatch.Prepare(session, 0, shinyOnly, ownOtOnly);
        Assert.Equal(0, batch.Failed);
        Assert.Equal(baseline + expected, batch.Count);
        Assert.True(batch.Apply(session).Success);
        var history = new InjectedGiftHistory(null);
        var receipts = new JsonEventReceiptStore(null);
        batch.RecordHistory(history, receipts);
        var received = save.BoxData.Where(pk => pk.Species > 0).ToArray();
        Assert.All(received, pk =>
        {
            Assert.Equal((int)LanguageID.English, pk.Language);
            if (shinyOnly) Assert.True(pk.IsShiny);
            if (ownOtOnly) Assert.True(((IHandlerUpdate)pk).BelongsTo(save));
        });
        var custom = received.Where(pk => pk.Species == (int)Species.Sentret).ToArray();
        Assert.Equal(expected, custom.Length);
        Assert.All(custom, pk => Assert.NotNull(receipts.Find(EventEntityFingerprint.Create(pk)!)));
        Assert.True(history.IsInjected(InjectedGiftHistory.KeyFor(session.GameNames[0], 7, 3901, "Batch 3901")));
    }

    private void Write(int id, bool shiny = true, bool own = true, string language = "ENG", string games = "SM",
        byte restrictVersion = 3, byte restrictLanguage = 2, int pokemonLanguage = 0, bool raw = false,
        Species species = Species.Sentret)
    {
        var card = new WC7
        {
            CardID = id, CardTitle = $"Batch {id}", Species = (ushort)species, Level = 10,
            Ball = (byte)Ball.Poke, OTGender = own ? (byte)3 : (byte)0, Language = pokemonLanguage,
            PIDType = shiny ? ShinyType6.Always : ShinyType6.Never, Move1 = (ushort)Move.Tackle,
        };
        var full = new byte[WC7Full.Size];
        card.Write().CopyTo(full.AsSpan(WC7Full.Size - WC7.Size));
        full[0] = restrictVersion;
        full[0x1FF] = restrictLanguage;
        var folder = Path.Combine(_root, "Released", "Gen 7", language);
        Directory.CreateDirectory(folder);
        var name = $"{id} {games} - Batch ({language}).wc7";
        File.WriteAllBytes(Path.Combine(folder, raw ? name : name + "full"), raw ? card.Write().ToArray() : full);
    }

    public void Dispose()
    {
        EncounterEvent.RefreshMGDB();
        EventDatabaseService.IndexArchive(_root + "-missing");
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}

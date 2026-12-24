using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PKForge.Domain;
using PKForge.Infrastructure;
using Xunit;

namespace PKForge.Domain.Tests;

public sealed class DataArchiveTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pkforge-tests", Guid.NewGuid().ToString("N"));
    private string Old => Path.Combine(_root, "old");
    private string New => Path.Combine(_root, "new");

    private static readonly PreferenceValue[] Preferences =
    [
        new("color_theme", "string", "fire"),
        new("hax_mode", "bool", "true"),
        new("motion_level", "int", "1"),
        new("music_library", "string", "doc1\u0001Song"),
        new(DataTransfer.WatchedRootsKey, "string", """[{"Kind":0,"TreeId":"content://tree/ra","DisplayName":"RetroArch saves"}]"""),
    ];

    private static BankEntryInfo Info(int species) => new(species, 0, false, $"Mon{species}", 5, 8, "test", "PK8");

    /// <summary>A device with a bank (two boxes, a named box), a restore point, a
    /// preset, a save name, a gift marker and an event receipt.</summary>
    private void FillOldDevice()
    {
        var bank = new FileBankService(Path.Combine(Old, "bank"));
        bank.AddMany([new([1, 1, 1], Info(25), 0, 3), new([2, 2, 2], Info(133), 1, 0)]);
        new BankBoxNames(Path.Combine(Old, "bank")).SetMany([(1, "Shinies")]);
        Directory.CreateDirectory(Path.Combine(Old, "backups"));
        File.WriteAllBytes(Path.Combine(Old, "backups", "p1.bin"), [9, 9]);
        var point = new BackupInfo("p1", DateTimeOffset.UnixEpoch, Convert.ToHexString(SHA256.HashData(new byte[] { 9, 9 })), "main", "PK8", 8, 2);
        File.WriteAllText(Path.Combine(Old, "backups", "p1.json"), JsonSerializer.Serialize(point));
        new ItemPresetStore(Path.Combine(Old, "item-presets.json")).Save(new ItemPreset("p1", "Balls", 8, [new("Balls", 4, "Poké Ball", 99)]));
        new JsonSaveIdentityStore(Path.Combine(Old, "save-identities.json")).Set(new SaveIdentity("doc:emerald", DisplayName: "Nuzlocke", ColorKey: null, Hidden: true));
        new InjectedGiftHistory(Path.Combine(Old, "injected-gifts.json")).Record("Emerald|3|0001|Aurora Ticket");
        new JsonEventReceiptStore(Path.Combine(Old, "event-receipts.json")).Record(ReceiptKey, ["Released/Gen 3/aurora.pk3"]);
    }

    private static readonly string ReceiptKey = new('a', 64);

    private DataArchiveManifest ExportTo(Stream output) =>
        DataArchive.Export(output, Old, Preferences, "3.2.0", new DateTimeOffset(2026, 11, 10, 12, 0, 0, TimeSpan.Zero));

    private byte[] ExportOld()
    {
        using var output = new MemoryStream();
        DataArchive.Export(output, Old, Preferences, "3.2.0", new DateTimeOffset(2026, 11, 10, 12, 0, 0, TimeSpan.Zero));
        return output.ToArray();
    }

    private DataImportResult ImportInto(string root, byte[] archive, out FileBankService bank, out JsonSaveIdentityStore identities)
    {
        bank = new FileBankService(Path.Combine(root, "bank"));
        identities = new JsonSaveIdentityStore(Path.Combine(root, "save-identities.json"));
        using var reader = DataArchive.Open(new MemoryStream(archive));
        return DataArchive.Restore(reader, root, bank, identities, new InjectedGiftHistory(Path.Combine(root, "injected-gifts.json")),
            new BankBoxNames(Path.Combine(root, "bank")), new BankBoxWallpapers(Path.Combine(root, "bank")));
    }

    [Fact]
    public void ManifestSaysWhatIsInside()
    {
        FillOldDevice();
        using var reader = DataArchive.Open(new MemoryStream(ExportOld()));

        var manifest = reader.Manifest;
        Assert.Equal((DataArchive.FormatName, DataArchive.CurrentFormatVersion, "3.2.0"), (manifest.Format, manifest.FormatVersion, manifest.AppVersion));
        Assert.Equal(2, manifest.ItemsIn(DataTransfer.BankSection));
        Assert.Equal(1, manifest.ItemsIn(DataTransfer.RestorePointsSection));
        Assert.Equal(1, manifest.ItemsIn(DataTransfer.EventReceiptsSection));
        Assert.Equal(1, manifest.ItemsIn(DataTransfer.ItemPresetsSection));
        Assert.Equal(1, manifest.ItemsIn(DataTransfer.SaveIdentitiesSection));
        Assert.Equal(1, manifest.ItemsIn(DataTransfer.GiftsSection));
        Assert.Equal(5, manifest.ItemsIn(DataTransfer.PreferencesSection));
        Assert.Equal(Preferences, reader.Preferences);
    }

    [Fact]
    public void RoundTripRestoresEverythingOnAnEmptyDevice()
    {
        FillOldDevice();
        Directory.CreateDirectory(Path.Combine(Old, "items"));
        File.WriteAllBytes(Path.Combine(Old, "items", "potion.png"), [1]); // a cache: stays behind

        var result = ImportInto(New, ExportOld(), out var bank, out var identities);

        Assert.Equal(new DataImportResult(2, 0, 1, 1, 1, 1, EventReceipts: 1, BankKeptLayout: true), result);
        // An empty bank takes the boxes as they were: slots and box names.
        Assert.Equal([(0, 3, 25), (1, 0, 133)], bank.GetAll().OrderBy(e => e.Box).Select(e => (e.Box, e.Slot, e.Info.Species)));
        Assert.Equal([2, 2, 2], bank.GetData(bank.GetAll().Single(e => e.Info.Species == 133).Id));
        Assert.Equal("Shinies", new BankBoxNames(Path.Combine(New, "bank")).Get(1));
        Assert.True(File.Exists(Path.Combine(New, "backups", "p1.bin")));
        Assert.Equal(["Released/Gen 3/aurora.pk3"], new JsonEventReceiptStore(Path.Combine(New, "event-receipts.json")).Find(ReceiptKey)!.SourcePaths);
        Assert.Equal("Balls", new ItemPresetStore(Path.Combine(New, "item-presets.json")).Read().Single().Name);
        Assert.Equal(new SaveIdentity("doc:emerald", DisplayName: "Nuzlocke", Hidden: true), identities.Get("doc:emerald"));
        Assert.True(new InjectedGiftHistory(Path.Combine(New, "injected-gifts.json")).IsInjected("Emerald|3|0001|Aurora Ticket"));
        Assert.False(Directory.Exists(Path.Combine(New, "items")));
    }

    [Fact]
    public void ImportMergesAndNeverOverwritesWhatIsHere()
    {
        FillOldDevice();
        var archive = ExportOld();
        var bankHere = new FileBankService(Path.Combine(New, "bank"));
        bankHere.Add([2, 2, 2], Info(133)); // the same Eevee, already here
        bankHere.Add([7, 7, 7], Info(1));
        new ItemPresetStore(Path.Combine(New, "item-presets.json")).Save(new ItemPreset("mine", "Balls", 8, []));
        new JsonSaveIdentityStore(Path.Combine(New, "save-identities.json")).Set(new SaveIdentity("doc:emerald", DisplayName: "Mine"));
        Directory.CreateDirectory(Path.Combine(New, "backups"));
        File.WriteAllBytes(Path.Combine(New, "backups", "p1.bin"), [5]);
        File.WriteAllText(Path.Combine(New, "backups", "p1.json"), "{\"mine\":true}");

        using (var reader = DataArchive.Open(new MemoryStream(archive)))
        {
            var preview = DataArchive.Preview(reader, New, bankHere, []);
            Assert.Equal((1, 1, false, 0, 1, 0), (preview.BankNew, preview.BankDuplicates, preview.BankKeepsLayout, preview.RestorePointsNew, preview.ItemPresetsNew, preview.SaveIdentitiesNew));
        }

        var result = ImportInto(New, archive, out var bank, out var identities);

        Assert.Equal((1, 1), (result.BankImported, result.BankDuplicates));
        Assert.Equal(3, bank.GetAll().Count);
        Assert.Equal("Mine", identities.Get("doc:emerald")!.DisplayName);
        Assert.Equal([5], File.ReadAllBytes(Path.Combine(New, "backups", "p1.bin")));
        Assert.Equal(["Balls", "Balls (2)"], new ItemPresetStore(Path.Combine(New, "item-presets.json")).Read().Select(p => p.Name));

        // A second import of the same archive adds nothing.
        var again = ImportInto(New, archive, out bank, out _);
        Assert.Equal(new DataImportResult(0, 2, 0, 0, 0, 0), again);
    }

    [Fact]
    public void DeviceBoundPreferencesAreNotAppliedAndLinkedFoldersWaitToBeRelinked()
    {
        var apply = DataTransfer.ToApply(Preferences);
        Assert.Equal(["color_theme", "hax_mode", "motion_level"], apply.Select(p => p.Key));

        var waiting = new WatchedRoot(EmulatorKind.MelonDS, "content://old", "melonDS");
        var relink = DataTransfer.ToRelink([waiting, waiting], Preferences);
        Assert.Equal([("melonDS", EmulatorKind.MelonDS), ("RetroArch saves", EmulatorKind.RetroArch)], relink.Select(r => (r.DisplayName, r.Kind)));
    }

    [Theory]
    [InlineData("livingdex_destination")]
    [InlineData("scan_cache_v5")]
    [InlineData("setup_complete")]
    [InlineData("checkpoint_3ds_address")]
    public void WhatDescribesThisDeviceStaysOnIt(string key)
    {
        // Another device's SAF tree or document is a grant this device does not hold.
        Assert.True(DataTransfer.IsDeviceBound(key));
        Assert.Empty(DataTransfer.ToApply([new(key, "string", "content://tree/other")]));
    }

    [Fact]
    public void SecretsAndPrivateAddressesNeverEnterAnArchive()
    {
        FillOldDevice();
        File.WriteAllText(Path.Combine(Old, "pokedex-connection.json"), """{"SyncToken":"s3cret-value"}""");
        Directory.CreateDirectory(Path.Combine(Old, "logs"));
        File.WriteAllText(Path.Combine(Old, "logs", "app.log"), "s3cret-value");
        using var output = new MemoryStream();
        DataArchive.Export(output, Old,
            [.. Preferences, new("checkpoint_3ds_address", "string", "s3cret-value"), new("some_api_token", "string", "s3cret-value")],
            "3.2.0", DateTimeOffset.UnixEpoch);

        using var zip = new ZipArchive(new MemoryStream(output.ToArray()));
        Assert.All(zip.Entries, entry =>
        {
            using var reader = new StreamReader(entry.Open());
            Assert.DoesNotContain("s3cret-value", reader.ReadToEnd());
        });
        Assert.DoesNotContain(zip.Entries, e => e.Name is "pokedex-connection.json" or "app.log");
    }

    [Fact]
    public void EventReceiptsMergeAndKeepEverySource()
    {
        FillOldDevice();
        var here = new JsonEventReceiptStore(Path.Combine(New, "event-receipts.json"));
        here.Record(ReceiptKey, ["Released/Gen 3/other.pk3"]);

        var result = ImportInto(New, ExportOld(), out _, out _);

        Assert.Equal(1, result.EventReceipts);
        Assert.Equal(["Released/Gen 3/aurora.pk3", "Released/Gen 3/other.pk3"],
            new JsonEventReceiptStore(Path.Combine(New, "event-receipts.json")).Find(ReceiptKey)!.SourcePaths.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void LocksAndGroupsComeBackWithTheBoxesTheyBelongTo()
    {
        FillOldDevice();
        var old = new FileBankService(Path.Combine(Old, "bank"));
        old.SetBoxGroups([new BankBoxGroup("Favourites", [0, 1])]);
        old.SetBoxLocked(1, true);

        ImportInto(New, ExportOld(), out var bank, out _);

        Assert.Equal([1], bank.LockedBoxes);
        Assert.Equal("Favourites", Assert.Single(bank.BoxGroups).Name);
        Assert.Equal(2, bank.GetAll().Count); // the lock did not refuse the archive's own Pokémon
    }

    [Fact]
    public void RestoringIdenticalCopiesPreservesTheirSlotsAndIsRepeatable()
    {
        FillOldDevice();
        var old = new FileBankService(Path.Combine(Old, "bank"));
        old.AddMany([new([1, 1, 1], Info(25), 2, 7)]);
        var bytes = ExportOld();
        ImportInto(New, bytes, out var bank, out _);
        Assert.Equal([(0, 3), (2, 7)], bank.GetAll().Where(e => e.Info.Species == 25).Select(e => (e.Box, e.Slot)));
        Assert.Equal(0, ImportInto(New, bytes, out _, out _).BankImported);
        bank.Remove(bank.GetAll().First(e => e.Info.Species == 25).Id);
        Assert.Equal(1, ImportInto(New, bytes, out _, out _).BankImported);
    }

    [Fact]
    public void ImportPreservesLocksOnEmptyBoxes()
    {
        FillOldDevice();
        new FileBankService(Path.Combine(New, "bank")).SetBoxLocked(0, true);
        var result = ImportInto(New, ExportOld(), out var bank, out _);
        Assert.False(result.BankKeptLayout);
        Assert.Contains(0, bank.LockedBoxes);
        Assert.Equal(2, result.BankImported);
        Assert.DoesNotContain(bank.GetAll(), e => e.Box == 0);
    }

    [Fact]
    public void BackupIncludesTheBankRecoveredFromItsPreviousIndex()
    {
        FillOldDevice();
        var root = Path.Combine(Old, "bank");
        File.Move(Path.Combine(root, "index.json"), Path.Combine(root, "index.json.bak"));
        using var output = new MemoryStream();
        var manifest = ExportTo(output);
        DataArchive.Verify(new MemoryStream(output.ToArray()), manifest, Old);
        Assert.Equal(2, ImportInto(New, output.ToArray(), out _, out _).BankImported);
    }

    [Theory]
    [InlineData("bytes")]
    [InlineData("missing")]
    [InlineData("sidecar")]
    public void BadRestorePointsAreRefusedBeforeImport(string damage)
    {
        FillOldDevice();
        var dir = Path.Combine(Old, "backups");
        if (damage == "bytes") File.WriteAllBytes(Path.Combine(dir, "p1.bin"), [8, 8]);
        if (damage == "missing") File.Delete(Path.Combine(dir, "p1.bin"));
        if (damage == "sidecar")
        {
            var path = Path.Combine(dir, "p1.json");
            File.WriteAllText(path, File.ReadAllText(path).Replace("p1", "other"));
        }
        var bytes = ExportOld();
        Assert.Throws<DataArchiveException>(() => ImportInto(New, bytes, out _, out _));
        Assert.False(File.Exists(Path.Combine(New, "bank", "index.json")));
        Assert.False(Directory.Exists(Path.Combine(New, "backups")));
    }

    [Fact]
    public void AFinishedArchiveIsReadBackAgainstTheLiveBank()
    {
        FillOldDevice();
        using var output = new MemoryStream();
        var manifest = ExportTo(output);
        DataArchive.Verify(new MemoryStream(output.ToArray()), manifest, Old);

        // One of its Pokémon was edited after the copy: the archive is not what the Bank holds.
        var bank = new FileBankService(Path.Combine(Old, "bank"));
        var edited = bank.GetAll()[0];
        bank.Replace(edited.Id, [8, 8, 8], edited.Info);
        Assert.Throws<DataArchiveException>(() => DataArchive.Verify(new MemoryStream(output.ToArray()), manifest, Old));

        var torn = output.ToArray()[..^40];
        Assert.Throws<DataArchiveException>(() => DataArchive.Verify(new MemoryStream(torn), manifest, Old));
    }

    [Fact]
    public void ADamagedBankInAnArchiveIsRefusedBeforeAnythingIsWritten()
    {
        FillOldDevice();
        var archive = Without(ExportOld(), name => name == "data/bank/index.json");
        Assert.Throws<DataArchiveException>(() => ImportInto(New, archive, out _, out _));
        Assert.False(File.Exists(Path.Combine(New, "item-presets.json")));
        Assert.False(Directory.Exists(Path.Combine(New, "backups")));
    }

    [Fact]
    public void WhatOnlyUpstreamKeepsIsLeftInItsArchive()
    {
        var archive = Zip(("manifest.json", """{"format":"pkforge-data","formatVersion":1,"appVersion":"3.2.4","createdUtc":"2026-11-10T00:00:00Z","sections":[]}"""),
            ("data/achievements/achievements.json", "{}"), ("data/walker/walk.json", "{}"), ("data/mon-presets.json", "[]"), ("data/pokepark-album/a.jpg", "x"));

        ImportInto(New, archive, out _, out _);

        Assert.False(Directory.Exists(Path.Combine(New, "achievements")));
        Assert.False(Directory.Exists(Path.Combine(New, "walker")));
        Assert.False(File.Exists(Path.Combine(New, "mon-presets.json")));
    }

    private static byte[] Without(byte[] archive, Func<string, bool> drop)
    {
        using var stream = new MemoryStream();
        stream.Write(archive);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
            foreach (var entry in zip.Entries.Where(e => drop(e.FullName)).ToArray()) entry.Delete();
        return stream.ToArray();
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("data/bank/../../evil.bin")]
    [InlineData("/etc/passwd")]
    [InlineData("data\\bank\\x.bin")]
    [InlineData("C:/x.bin")]
    [InlineData("data/bank/sub/x.bin")]
    [InlineData("data/shared_prefs/x.xml")]
    [InlineData("readme.txt")]
    public void EntriesOutsideTheArchiveLayoutAreRefused(string name)
    {
        var archive = Zip(("manifest.json", """{"format":"pkforge-data","formatVersion":1,"appVersion":"3.2.0","createdUtc":"2026-11-10T00:00:00Z","sections":[]}"""),
            (name, "x"));

        var error = Assert.Throws<DataArchiveException>(() => DataArchive.Open(new MemoryStream(archive)));
        Assert.Contains(name, error.Message);
    }

    [Theory]
    [InlineData(null, "no manifest.json")]
    [InlineData("""{"format":"something-else","formatVersion":1,"appVersion":"1","createdUtc":"2026-11-10T00:00:00Z","sections":[]}""", "describes something else")]
    [InlineData("""{"format":"pkforge-data","formatVersion":99,"appVersion":"9.0","createdUtc":"2026-11-10T00:00:00Z","sections":[]}""", "newer PKForge (9.0)")]
    [InlineData("{not json", "manifest.json is damaged")]
    public void MalformedArchivesAreRefusedWithAReason(string? manifest, string reason)
    {
        var archive = manifest is null ? Zip(("data/item-presets.json", "[]")) : Zip(("manifest.json", manifest));

        var error = Assert.Throws<DataArchiveException>(() => DataArchive.Open(new MemoryStream(archive)));
        Assert.Contains(reason, error.Message);
    }

    [Fact]
    public void AFileThatIsNotAZipIsRefused()
    {
        var error = Assert.Throws<DataArchiveException>(() => DataArchive.Open(new MemoryStream(Encoding.UTF8.GetBytes("hello"))));
        Assert.Equal("This file is not a zip archive.", error.Message);
    }

    private static byte[] Zip(params (string Name, string Text)[] entries)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(text);
            }
        }
        return output.ToArray();
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}

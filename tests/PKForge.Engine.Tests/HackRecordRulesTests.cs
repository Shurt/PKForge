using PKForge.Domain;
using PKForge.Infrastructure;
using PKHeX.Core;
using Xunit;

namespace PKForge.Engine.Tests;

/// <summary>What each hack's Bank record may and may not do, on the real saves (skipped when absent).</summary>
public sealed class HackRecordRulesTests
{
    private const string Batch = "romhacks/batch-2026-11-12/";
    private readonly SaveEngine _engine = new();

    private ISaveEngineSession? Open(string file) =>
        CfruPk3ConversionTests.TestData(file) is { } bytes ? _engine.OpenSession(bytes, "my save") : null;

    private static IEnumerable<(SlotSummary Slot, SlotExport Export)> Exports(ISaveEngineSession session) =>
        session.Snapshot.Slots.Where(s => s.Species is not null).Select(s => (s, session.ExportSlot(s.Box, s.Slot))).ToList();

    private static (int Box, int Slot) Free(ISaveEngineSession session) =>
        session.Snapshot.Slots.Where(s => s is { Box: >= 0, Species: null }).Select(s => (s.Box, s.Slot)).First();

    [Fact]
    public void EveryHackRecordCanComeBackFromAFolder()
    {
        Assert.Equal(HackEntity.Formats.Count, HackEntity.Formats.Distinct().Count());
        Assert.All(HackEntity.Formats, format => Assert.True(BankArchive.IsPkFileName($"x.{format.ToLowerInvariant()}"), format));
    }

    // ── Species ids that do not mean the same in every hack ──

    /// <summary>A Pokémon PKForge cannot name is kept as it is: it goes home and nowhere else.</summary>
    [Fact]
    public void AnUnnamedPokemonOnlyGoesHome()
    {
        using var enhanced = Open(Batch + "romhack/romhack saves/Pokemon - Emerald Enhanced.sav");
        if (enhanced is null) return;
        var (slot, export) = Exports(enhanced).Single(e => e.Slot.Species == 0);
        Assert.Equal("Vulpix", slot.Nickname);
        Assert.Equal("Species 875", enhanced.ReadEntity(slot.Box, slot.Slot).SpeciesName);
        using var violet = new SaveEngineSession(BlankSaveFile.Get(GameVersion.VL, "Sof", LanguageID.English), null);
        Assert.False(violet.ImportSlot(0, 0, export.Data, export.Format));
        Assert.Contains("PKForge can't tell which Pokémon this is in Emerald Enhanced, so it can only go back there.",
            TransferCompatibility.ExplainRefusal(export.Data, "Vulpix", violet.Snapshot.Format, 9, "Violet", export.Format));
        var (box, at) = Free(enhanced);
        Assert.True(enhanced.ImportSlot(box, at, export.Data, export.Format));
        Assert.Equal(export.Data, enhanced.ExportSlot(box, at).Data);
    }

    /// <summary>The app called it "Egg", gave it no summary, and the Living Dex Autopilot took its slot for a free one.</summary>
    [Fact]
    public void AnUnnamedPokemonIsNeitherAnEggNorAnEmptySlot()
    {
        Assert.Equal("Unknown", new GameDataService().SpeciesNames[0]);
        Assert.Equal("Bulbasaur", new GameDataService().SpeciesNames[1]);
        using var enhanced = Open(Batch + "romhack/romhack saves/Pokemon - Emerald Enhanced.sav");
        if (enhanced is null) return;
        var slot = enhanced.Snapshot.Slots.Single(s => s.Species == 0);
        var summary = new MonSummaryService().Build(enhanced, slot.Box, slot.Slot);
        Assert.Equal(("Species 875", "Vulpix"), (summary?.SpeciesName, summary?.DisplayName));

        var source = LivingDexSources.FromSession("save", "Enhanced", enhanced, enhanced.Serialize().Span);
        Assert.DoesNotContain(new SlotRef(slot.Box, slot.Slot), source.FreeSlots!);
        Assert.DoesNotContain(source.Holdings, mon => mon.Species == 0);
    }

    // ── Versions of a game that differ ──

    // ── Quetzal ──

    // ── The daycare and the Pokéwalker ──

}

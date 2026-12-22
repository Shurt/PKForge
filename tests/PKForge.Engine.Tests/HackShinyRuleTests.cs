using System.Buffers.Binary;
using PKForge.Domain;
using PKForge.Engine;
using Xunit;

namespace PKForge.Engine.Tests;

/// <summary>
/// Shininess as the expansion family decides it: <c>(GET_SHINY_VALUE &lt; odds) ^ shinyModifier</c>
/// (src/pokemon.c, MON_DATA_IS_SHINY, every pokeemerald-expansion release 1.8.0-1.17.2 and Soul
/// Gold 1.2.1). The modifier is bit 14 of the header u16 at 0x1E (byte 0x1F, mask 0x40). A shiny
/// the game rolled with boosted odds or the shiny charm keeps its PID and carries the modifier,
/// so a PID-only reader shows it as normal. The same header byte 0x12 / 0x14 holds the nature
/// modifier: the nature is <c>(PID % 25) ^ hiddenNatureModifier</c>.
/// Ground truth: real saves (kept out of the repository).
/// </summary>
public sealed class HackShinyRuleTests
{
    private static byte[]? Local(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PKForge.sln")))
            directory = directory.Parent;
        if (directory is null) return null;
        var path = Path.Combine([directory.FullName, ".local-testdata", .. parts]);
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    private static uint ShinyValue(uint pid, uint otid) =>
        (pid >> 16) ^ (pid & 0xFFFF) ^ (otid >> 16) ^ (otid & 0xFFFF);

    private static void AssertSameApartFromShininess(EntityDetail before, EntityDetail after, bool shiny)
    {
        Assert.Equal(shiny, after.IsShiny);
        Assert.Equal(before with { IsShiny = shiny, IVs = Array.Empty<int>(), EVs = Array.Empty<int>(), Types = null, Stats = null, MoveNames = null },
            after with { IVs = Array.Empty<int>(), EVs = Array.Empty<int>(), Types = null, Stats = null, MoveNames = null });
        Assert.Equal(before.IVs, after.IVs);
        Assert.Equal(before.EVs, after.EVs);
        Assert.Equal(before.Stats, after.Stats);
    }

    // ── pokeemerald-expansion (Lazarus) ──

    [Fact]
    public void LazarusPokedexKeepsPidShiniesAndAddsFlagShinies()
    {
        var bytes = Local("romhacks", "lazarus-pokedex.srm");
        if (bytes is null) return;
        using var session = new SaveEngine().OpenSession(bytes);
        var shiny = session.Snapshot.Slots.Where(s => s.Species is not null && s.IsShiny)
            .Select(s => (s.Box, s.Slot)).OrderBy(s => s).ToArray();
        // PID shinies (party 4, box 14 slots 16/23/24) plus the two flag shinies (9-18, 14-1).
        Assert.Equal([(-1, 3), (8, 17), (13, 0), (13, 15), (13, 22), (13, 23)], shiny);
    }

    [Fact]
    public void LazarusMintedNaturesMatchTheStoredStats()
    {
        var bytes = Local("romhacks", "lazarus-pokedex.srm");
        if (bytes is null) return;
        using var session = new SaveEngine().OpenSession(bytes);
        // Party 2: PID nature Sassy (23), modifier 20 → Adamant (3). Party 5: Lonely (1), modifier 14 → Modest (15).
        Assert.Equal(3, session.ReadEntity(-1, 1).Nature);
        Assert.Equal(15, session.ReadEntity(-1, 4).Nature);
        Assert.Equal(3, session.GetRngInfo(-1, 1).Nature);
    }

    [Theory]
    [InlineData("romhacks", "lazarus.sav")]
    [InlineData("romhacks", "lazarus-pokedex.srm")]
    [InlineData("romhacks", "soulgold.sav")]
    [InlineData("romhacks", "heart-and-soul.sav")]
    [InlineData("romhacks", "emerald-seaglass.sav")]
    public void UntouchedSaveStaysByteIdentical(string folder, string file)
    {
        var bytes = Local(folder, file);
        if (bytes is null) return;
        using var session = new SaveEngine().OpenSession(bytes);
        _ = session.Snapshot.Slots.Count(s => s.IsShiny);
        for (var slot = 0; slot < 6; slot++)
        {
            var detail = session.ReadEntity(-1, slot);
            _ = session.GetRngInfo(-1, slot);
            // Re-applying what is shown changes nothing.
            if (!detail.IsEmpty)
                session.ApplyEdit(-1, slot, new EntityEdit(IsShiny: detail.IsShiny, Nature: detail.Nature));
        }
        Assert.Equal(bytes, session.Serialize().ToArray());
    }

    // ── Soul Gold ──

}

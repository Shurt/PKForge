using System.Reflection;
using PKForge.Domain;
using Xunit;

namespace PKForge.Engine.Tests;

/// <summary>
/// The Save data menu asks every game-specific editor whether the open save has it. A ROM hack
/// session has its own engine, not PKHeX's, so each of them must answer "no" rather than cast
/// the session and throw: one throwing probe takes the whole menu down.
/// </summary>
public sealed class HackSaveEditorProbeTests
{
    /// <summary>A session of no engine PKHeX knows: every member answers with its type's default.</summary>
    public class HackSession : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var type = method!.ReturnType;
            return type.IsValueType && type != typeof(void) ? Activator.CreateInstance(type) : null;
        }
    }

    public static TheoryData<string> Probes => [.. Editors.Keys];

    private static readonly Dictionary<string, Func<ISaveEngineSession, bool>> Editors = new()
    {
        ["Hall of Fame"] = HallOfFameService.IsSupported,
        ["Raids"] = RaidService.IsSupported,
        ["Treats"] = session => TreatCaseService.GetKind(session) != TreatCaseKind.None,
        ["Underground"] = SinnohUndergroundService.IsSupported,
        ["Zygarde"] = ZygardeCellService.IsSupported,
        ["Festival Plaza"] = FestivalPlazaService.IsSupported,
        ["Super Training"] = SuperTrainingService.IsSupported,
        ["e-Reader"] = EReaderService.IsSupported,
        ["Pal Park"] = PalParkService.IsSupported,
        ["Item Bank"] = ItemBankService.IsSupported,
    };

    [Theory]
    [MemberData(nameof(Probes))]
    public void EveryEditorAnswersAHackSessionWithNo(string editor)
    {
        var session = DispatchProxy.Create<ISaveEngineSession, HackSession>();
        Assert.False(Editors[editor](session));
    }
}

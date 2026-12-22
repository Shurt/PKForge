using PKForge.Domain;
using PKForge.Engine.RadicalRed;
using PKHeX.Core;

namespace PKForge.Engine;

/// <summary>
/// The ROM hack records the Bank stores exactly as their game boxes them, which no PKHeX type can
/// hold: the CFRU hacks' (<see cref="CfruEntity"/>). Everything that reads stored bytes asks here first.
/// </summary>
internal static class HackEntity
{
    public static readonly IReadOnlyList<string> Formats = CfruEntity.Formats;

    /// <summary>The hack format a recorded format (type name, extension or file name) names, else null.</summary>
    public static string? Recognize(string? format) => CfruEntity.Recognize(format);

    /// <summary>The hack format of <paramref name="bytes"/>, null when they are not such a record whatever their label says.</summary>
    public static string? Recognize(string? format, byte[] bytes) => CfruEntity.Recognize(format, bytes);

    public static string GameName(string format) => CfruEntity.GameName(format);

    /// <summary>The format of the game whose snapshot reports <paramref name="snapshotTag"/>, else null.</summary>
    public static string? FormatOfSnapshot(string snapshotTag) => CfruEntity.FormatOfSnapshot(snapshotTag);

    /// <summary>True when a record can go from one game to the other as it is: the CFRU games share theirs.</summary>
    public static bool Crosses(string source, string target) => Formats.Contains(source) && Formats.Contains(target);

    /// <summary>What the Bank shows for these bytes, or null when they are not a Pokémon of that game.</summary>
    public static BankEntryInfo? Describe(byte[] bytes, string format, string sourceName) => CfruEntity.Describe(bytes, format, sourceName);

    /// <summary>A throwaway session of the record's own game, for the Bank's summary and viewers.</summary>
    public static ISaveEngineSession? Host(byte[] bytes, string format, string? displayName) => CfruEntity.Host(bytes, format, displayName);

    public static (bool IsEgg, int Gender, int Ball, int HeldItem)? Facts(byte[] bytes, string format) => CfruEntity.Facts(bytes, format);

    /// <summary>The PKHeX reading with no game in view, or null when there is none.</summary>
    public static PKM? View(byte[] bytes, string format) => CfruEntity.ToPk3(bytes, format);

    /// <summary>How <paramref name="target"/> reads the record, or null with the reason when it cannot have that Pokémon.</summary>
    public static CfruTraveler.Reading? For(byte[] bytes, string format, SaveFile target, out string? refusal) =>
        CfruTraveler.For(bytes, format, target, out refusal);
}

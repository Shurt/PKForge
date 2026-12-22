namespace PKForge.Domain;

/// <summary>Who a Pokémon is, whatever slot, save or format it is in: the same identity facts the
/// clone audit groups by (EC + PID, or PID + trainer on older formats). Pokémon History keys its
/// records by it.</summary>
public static class ParkIdentity
{
    /// <summary>The identity of a Pokémon from its own data; it survives moves, edits and evolution.</summary>
    public static string Soul(uint pid, uint? encryptionConstant, string trainer, int tid) =>
        "soul:" + CollectionAudit.CloneKey(new MonFingerprint(pid, encryptionConstant, trainer ?? "", tid, "", ""));

    /// <summary>The identity of a Gen 1/2 Pokémon, which has no PID (PKHeX reads 0 for every one,
    /// so the PID identity made every Pokémon of a trainer the same one): its DVs, which never
    /// change, Crystal's caught data when it has some, and its trainer. It survives moves, levels
    /// and evolution like <see cref="Soul"/>.</summary>
    public static string GameBoySoul(ushort dvs, ushort caughtData, string trainer, int tid) =>
        $"soul:gb:{dvs:X4}:{caughtData:X4}:{trainer ?? ""}:{tid}";
}

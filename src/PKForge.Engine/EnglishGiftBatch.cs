using PKForge.Domain;
using PKHeX.Core;
using static PKHeX.Core.GameVersion;

namespace PKForge.Engine;

/// <summary>A preview holds the actual rolls so confirmation cannot change the gifts or destinations.</summary>
public sealed class EnglishGiftBatch
{
    private const int English = (int)LanguageID.English;
    private sealed record Delivery(PKM Entity, string HistoryKey, IReadOnlyList<string> Sources);
    private readonly List<Delivery> _gifts = [];
    private readonly SaveFile _save;
    private readonly SimpleTrainerInfo _trainer;
    private readonly int[] _slots;
    private readonly int _gameIndex;
    private readonly IReadOnlySet<int>? _lockedBoxes;

    public int Count => _gifts.Count;
    public int Available => _slots.Length;
    public int Failed { get; private set; }
    public bool Fits => Count > 0 && Count <= Available;

    public int CountInjected(InjectedGiftHistory history) =>
        _gifts.Count(gift => history.IsInjected(gift.HistoryKey));

    /// <summary>Keep the original rolls and fill the first available slots with the remaining gifts.</summary>
    public int ExcludeInjected(InjectedGiftHistory history) =>
        _gifts.RemoveAll(gift => history.IsInjected(gift.HistoryKey));

    public static bool IsSupported(ISaveEngineSession session) => session is SaveEngineSession
    {
        SaveFile: SAV4 or SAV5 or SAV6XY or SAV6AO or SAV7 or SAV7b or SAV8SWSH or SAV8LA
            or (SAV8BS and not SAV8BSLuminescent) or SAV9SV or SAV9ZA,
    };

    private EnglishGiftBatch(SaveFile save, int gameIndex, IReadOnlySet<int>? lockedBoxes)
    {
        _save = save;
        _lockedBoxes = lockedBoxes;
        _gameIndex = gameIndex;
        _trainer = new SimpleTrainerInfo(save, EncounterDatabase.ConcreteVersions(save.Version)[gameIndex]);
        // Let's Go stores a packed list with party pointers. Never create a gap or move its members.
        var slots = Enumerable.Range(0, save.SlotCount);
        _slots = save is SAV7b letsGo
            ? slots.Skip(letsGo.Storage.Count).TakeWhile(IsFree).ToArray()
            : slots.Where(IsFree).ToArray();
    }

    private bool IsFree(int index) => _lockedBoxes?.Contains(index / _save.BoxSlotCount) != true
        && _save.GetBoxSlotFlags(index) == StorageSlotSource.None
        && _save.GetBoxSlotAtIndex(index) is { Species: 0, EncryptionConstant: 0 };

    public static EnglishGiftBatch Prepare(ISaveEngineSession session, int gameIndex, bool shinyOnly, bool ownOtOnly,
        IReadOnlySet<int>? lockedBoxes = null)
    {
        if (!IsSupported(session)) throw new NotSupportedException("This save does not support bulk gifts.");
        var save = ((SaveEngineSession)session).SaveFile;
        var batch = new EnglishGiftBatch(save, gameIndex, lockedBoxes);
        var archive = EventDatabaseService.Archive;
        var game = session.GameNames[gameIndex];

        // A raw file and its full distribution container can differ only by restrictions.
        // Resolve them together so a stripped copy cannot bypass a version/language lock.
        var groups = EventDatabaseService.GetRawGifts(save)
            .Where(g => g.IsEntity && g.Species > 0 && g.Context == save.Context)
            .Select(g => (Gift: g, Key: EventDatabaseService.ContentKey(g)!))
            .GroupBy(c => EventDatabaseService.PayloadKey(c.Key));
        foreach (var group in groups)
        {
            try
            {
                var sources = group.SelectMany(c => archive.Sources.GetValueOrDefault(c.Key) ?? [])
                    .Distinct(StringComparer.Ordinal).ToArray();
                var tags = sources.Select(WonderCardSource.Parse).OfType<WonderCardSource>()
                    .Where(t => MatchesGame(t.Games, batch._trainer.Version)).ToArray();
                if (sources.Length != 0 && !tags.Any(t => t.Language is null or "ENG")) continue;

                var cards = group.Select(c => c.Gift).ToArray();
                var restricted = cards.Where(HasRestrictions).ToArray();
                var gift = (restricted.Length > 0 ? restricted : cards).FirstOrDefault(g =>
                    CanReceive(g, batch._trainer, tags.Any(t => t.Language == "ENG")));
                if (gift is null || !gift.IsCardCompatible(save, out _) || (shinyOnly && !gift.Shiny.IsShiny())) continue;

                var pk = ConvertGift(gift, batch._trainer);
                if (pk.GetType() != save.PKMType || pk.Species != gift.Species || !save.Personal.IsPresentInGame(pk.Species, pk.Form)
                    || pk.Language != English || (shinyOnly && !pk.IsShiny)
                    || (ownOtOnly && (pk is not IHandlerUpdate handler || !handler.BelongsTo(batch._trainer)))) continue;

                var key = InjectedGiftHistory.KeyFor(game, gift.Generation, gift.CardID, gift.CardTitle.Replace('　', ' ').Trim());
                batch._gifts.Add(new(pk, key, sources.Where(EventObservationRules.IsSourcePath).ToArray()));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // A broken template cannot prevent other cards from being previewed.
                batch.Failed++;
            }
        }
        return batch;
    }

    private static PKM ConvertGift(MysteryGift gift, ITrainerInfo trainer)
    {
        if (gift is not PGF pgf) return gift.ConvertToPKM(trainer);

        // PGF conversion stamps the date on its template and defaults raw files to Black/White,
        // even for a Black 2 / White 2 distribution. Keep the database immutable and use the
        // receiving edition that passed the card and archive checks.
        var copy = pgf.Clone();
        copy.RestrictLanguage = pgf.RestrictLanguage;
        copy.RestrictVersion = (byte)(1 << (trainer.Version - W));
        return copy.ConvertToPKM(trainer);
    }

    private static bool HasRestrictions(MysteryGift gift) => EventDatabaseService.CardLanguage(gift) != 0
        || gift is PGF { RestrictVersion: > 0 } or WC6 { RestrictVersion: > 0 } or WC7 { RestrictVersion: > 0 };

    private static bool CanReceive(MysteryGift gift, ITrainerInfo trainer, bool taggedEnglish)
    {
        var language = EventDatabaseService.CardLanguage(gift);
        if (language != 0 && (language != English || trainer.Language != English)) return false;
        // Legacy single-language cards need positive evidence. A translated title proves nothing.
        if (!taggedEnglish && language == 0 && gift is PCD { Gift.PK.Language: not English }
            or PGF { Language: not English } or WC6 { Language: not English } or WC7 { Language: not English })
            return false;

        var version = trainer.Version;
        return gift switch
        {
            // The Gen 4 Pokémon's origin game can differ from the games that accepted its card.
            PCD card => (card.CardCompatibility & (1 << (int)version)) != 0,
            IRestrictVersion card => card.CanBeReceivedByVersion(version),
            WC9 card => card.CanBeReceivedByVersion(new PK9 { Version = version }),
            WB8 => version is BD or SP,
            WA8 => version == PLA,
            WA9 => version == ZA,
            _ => false,
        };
    }

    // Gallery game abbreviations are essential for raw cards that lack version bits.
    private static bool MatchesGame(string games, GameVersion version) => games switch
    {
        "DPPtHGSS" => version is D or P or Pt or HG or SS,
        "DPPt" => version is D or P or Pt,
        "DP" => version is D or P,
        "HGSS" => version is HG or SS,
        "BWB2W2" => version is B or W or B2 or W2,
        "BW" => version is B or W,
        "B2W2" => version is B2 or W2,
        "XYORAS" => version is X or Y or OR or AS,
        "XY" => version is X or Y,
        "ORAS" => version is OR or AS,
        "SMUSUM" => version is SN or MN or US or UM,
        "SM" => version is SN or MN,
        "USUM" => version is US or UM,
        "SUS" => version is SN or US,
        "MUM" => version is MN or UM,
        "S" => version is SN or SL,
        "M" => version == MN,
        "LGPE" => version is GP or GE,
        "SWSH" => version is SW or SH,
        "BDSP" => version is BD or SP,
        "SV" => version is SL or VL,
        "V" => version == VL,
        _ => games == version.ToString(),
    };

    public GenerationOutcome Apply(ISaveEngineSession session)
    {
        if (!Fits) return new(false, $"Found {Count} gifts and {Available} free slots. Nothing received.");
        if (session is not SaveEngineSession engine || engine.SaveFile != _save
            || EncounterDatabase.ConcreteVersions(_save.Version).ElementAtOrDefault(_gameIndex) != _trainer.Version
            || new SimpleTrainerInfo(_save, _trainer.Version) != _trainer
            || (_save is SAV7b list && list.Storage.Count != _slots[0]) || !_slots.Take(Count).All(IsFree))
            return new(false, "The save or destination slots changed. Preview the gifts again.");

        // The app's mutation runner discards the session on any failure and verifies one save write.
        // Use only the checked slot APIs here, without cloning or replacing unrelated save blocks.
        for (var i = 0; i < Count; i++)
        {
            var pk = _gifts[i].Entity;
            _save.SetBoxSlotAtIndex(pk, _slots[i], NewcomerImport.For(_save, pk));
        }
        if (_save is SAV7b letsGo)
            letsGo.Storage.Count += Count;
        return new(true, $"Received {Count} English event Pokémon into empty box slots.");
    }

    /// <summary>Called only after the save writer has verified the batch.</summary>
    public void RecordHistory(InjectedGiftHistory? history, IEventReceiptStore? receipts)
    {
        history?.RecordMany(_gifts.Select(g => g.HistoryKey));
        if (receipts is null) return;
        receipts.RecordMany(Receipts());
    }

    private IEnumerable<(string Fingerprint, IReadOnlyList<string> Sources)> Receipts()
    {
        foreach (var gift in _gifts)
            if (gift.Sources.Count > 0 && EventEntityFingerprint.Create(gift.Entity) is { } fingerprint)
                yield return (fingerprint, gift.Sources);
    }
}

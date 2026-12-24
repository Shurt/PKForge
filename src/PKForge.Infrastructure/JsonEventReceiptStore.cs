using System.Text.Json;
using PKForge.Domain;

namespace PKForge.Infrastructure;

/// <summary>Receipts stay on the device. A damaged ledger is never overwritten with an empty one.</summary>
public sealed class JsonEventReceiptStore : IEventReceiptStore
{
    private readonly string? _path;
    private readonly Lock _gate = new();
    private Dictionary<string, EventReceipt> _receipts = new(StringComparer.Ordinal);
    public bool IsAvailable { get; private set; } = true;

    public JsonEventReceiptStore(string? path)
    {
        _path = path;
        if (path is null || !File.Exists(path)) return;
        try
        {
            _receipts = Parse(File.ReadAllText(path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            IsAvailable = false;
        }
    }

    /// <summary>Reads a ledger, refusing one with anything malformed in it.</summary>
    internal static Dictionary<string, EventReceipt> Parse(string json)
    {
        var receipts = JsonSerializer.Deserialize<Dictionary<string, EventReceipt>>(json)
            ?? throw new InvalidDataException("Empty event receipt ledger.");
        foreach (var (fingerprint, receipt) in receipts)
        {
            if (!EventObservationRules.IsFingerprint(fingerprint) || receipt?.SourcePaths is null
                || receipt.SourcePaths.Count is < 1 or > EventObservationRules.MaxMatches
                || receipt.SourcePaths.Any(p => p is null || !EventObservationRules.IsSourcePath(p)))
                throw new InvalidDataException("Invalid event receipt ledger.");
        }
        return receipts;
    }

    /// <summary>Adds another device's receipts. A Pokémon with different sources on both sides, or
    /// ambiguous on either, stays ambiguous. Returns how many Pokémon are new or say more now.</summary>
    public int Merge(IReadOnlyDictionary<string, EventReceipt> other)
    {
        ArgumentNullException.ThrowIfNull(other);
        lock (_gate)
        {
            if (!IsAvailable) throw new IOException("The event receipt ledger could not be read.");
            var next = new Dictionary<string, EventReceipt>(_receipts, StringComparer.Ordinal);
            var changed = 0;
            foreach (var (fingerprint, theirs) in other)
            {
                var mine = next.GetValueOrDefault(fingerprint);
                var merged = Combine(mine, theirs.SourcePaths, theirs.Ambiguous);
                if (mine is not null && mine.Ambiguous == merged.Ambiguous && mine.SourcePaths.SequenceEqual(merged.SourcePaths)) continue;
                next[fingerprint] = merged;
                changed++;
            }
            if (changed > 0) Save(next);
            return changed;
        }
    }

    private static EventReceipt Combine(EventReceipt? previous, IReadOnlyList<string> sourcePaths, bool ambiguous)
    {
        var paths = (previous?.SourcePaths ?? []).Concat(sourcePaths)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return new EventReceipt(paths.Take(EventObservationRules.MaxMatches).ToArray(),
            ambiguous || previous?.Ambiguous == true || paths.Length > 1);
    }

    public EventReceipt? Find(string entityFingerprint)
    {
        lock (_gate)
        {
            return _receipts.TryGetValue(entityFingerprint, out var receipt)
                ? receipt with { SourcePaths = receipt.SourcePaths.ToArray() } : null;
        }
    }

    public void Record(string entityFingerprint, IReadOnlyList<string> sourcePaths) =>
        RecordMany([(entityFingerprint, sourcePaths)]);

    public void RecordMany(IEnumerable<(string Fingerprint, IReadOnlyList<string> Sources)> entries)
    {
        var batch = new Dictionary<string, EventReceipt>(StringComparer.Ordinal);
        foreach (var (fingerprint, sources) in entries)
        {
            if (!EventObservationRules.IsFingerprint(fingerprint)) throw new ArgumentException("Invalid entity fingerprint.", nameof(entries));
            if (sources.Count == 0 || sources.Any(p => !EventObservationRules.IsSourcePath(p)))
                throw new ArgumentException("Receipts require exact Gallery paths.", nameof(entries));
            batch[fingerprint] = Combine(batch.GetValueOrDefault(fingerprint), sources, ambiguous: false);
        }
        if (batch.Count > 0) Merge(batch);
    }

    private void Save(Dictionary<string, EventReceipt> next)
    {
        if (_path is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            var temporary = _path + ".tmp";
            var bytes = JsonSerializer.SerializeToUtf8Bytes(next);
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
        }
        _receipts = next;
    }
}

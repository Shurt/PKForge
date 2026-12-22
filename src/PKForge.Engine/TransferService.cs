using PKForge.Domain;

namespace PKForge.Engine;

/// <summary>
/// Pre-flight answer for a transfer: what the conversions will change and a legality verdict.
/// <see cref="Preview"/> is null when the transfer cannot happen at all; <see cref="Message"/>
/// then says why. Nothing was written anywhere when this returns.
/// </summary>
public sealed record TransferPreviewOutcome(bool Success, string Message, TransferPreview? Preview = null);

/// <summary>
/// Moves Pokémon into a game save without touching the currently connected session. The target
/// save is read fresh and opened as a throwaway engine session, every Pokémon is converted to
/// its format (Gen 1 to Gen 9 either way, downgrades included with warnings), and one write goes
/// through the same validate, backup, write-and-verify pipeline as every other mutation.
/// </summary>
public sealed class TransferService(
    ISaveEngine engine, ISafeSaveWriter writer, ISaveFileAccess access, ISaveSessionService sessions,
    ILegalityService? legality = null)
{
    private const string ConnectedLabel = "the connected game";

    /// <summary>
    /// Dry-run of <see cref="SendAsync"/>: converts the whole batch inside a throwaway session and
    /// reports every conversion's changes and warnings. Callers gate the real transfer on the
    /// user confirming this preview.
    /// </summary>
    public async Task<TransferPreviewOutcome> PreviewAsync(
        IReadOnlyList<TransferItem> items, DetectedSave target, SlotRef? startAt = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        try
        {
            using var session = await OpenTargetAsync(target, cancellationToken).ConfigureAwait(false);
            if (writer.WhyWritesAreRefused(target.DocumentId, session.Snapshot) is { } refused)
                return new TransferPreviewOutcome(false, refused);
            return new TransferPreviewService(legality).PreviewAll(session, items, startAt, target.GameLabel);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
        {
            return new TransferPreviewOutcome(false, $"Could not read {target.GameLabel}: {error.Message}");
        }
    }

    /// <summary>
    /// Dry-run of an import into the connected game. The live session is never touched: a
    /// throwaway copy of its current bytes, taken on the caller's thread, takes the import.
    /// </summary>
    public async Task<TransferPreviewOutcome> PreviewIntoConnectedAsync(IReadOnlyList<TransferItem> items)
    {
        if (sessions.CurrentSession is not { } live || sessions.Current is not { } current)
            return new TransferPreviewOutcome(false, "No game is connected.");
        var bytes = live.Serialize().ToArray();
        return await Task.Run(() =>
        {
            using var scratch = engine.OpenSession(bytes, current.Document.DisplayName);
            return new TransferPreviewService(legality).PreviewAll(scratch, items, null, ConnectedLabel);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Places the whole batch in the target save's free box slots (from <paramref name="startAt"/>
    /// on) in one write, or writes nothing and says which Pokémon could not enter and why. The
    /// arrivals let <see cref="TakeBackAsync"/> undo exactly this batch. A write that could not be
    /// verified is reported as <see cref="TransferStepResult.Uncertain"/>, never as a refusal.
    /// <c>Remember</c> records the trips in Pokémon History; the caller runs it once the move stands.
    /// </summary>
    public async Task<(TransferStep Step, IReadOnlyList<TransferArrival> Arrivals, Action? Remember)> SendAsync(
        IReadOnlyList<TransferItem> items, DetectedSave target, string changeDescription,
        SlotRef? startAt = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(target);
        try
        {
            using var session = await OpenTargetAsync(target, cancellationToken).ConfigureAwait(false);
            var snapshot = session.Snapshot;
            if (BankTransfers.Land(session, items, startAt, target.GameLabel, out var arrivals) is { } refusal)
                return (TransferStep.Refused(refusal), [], null);
            session.PackListBoxes(); // a Game Boy box has no gaps
            var candidate = session.Serialize();
            if (LostOnTheWay(session, candidate, target.EngineHint, target.Format) is { } lost)
                return (TransferStep.Refused($"{target.GameLabel} would not keep them: {lost}"), [], null);
            await WriteTargetAsync(target, snapshot, candidate, changeDescription, cancellationToken).ConfigureAwait(false);
            return (TransferStep.Done, arrivals, session.HoldHistory());
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return (TransferStep.From(error), [], null);
        }
    }

    /// <summary>
    /// Takes a batch back out of the target save in one write: the undo of a send whose source
    /// could not let go. Refused, with nothing written, when any of them is not there any more.
    /// </summary>
    public async Task<TransferStep> TakeBackAsync(DetectedSave target, IReadOnlyList<TransferArrival> arrivals, string changeDescription)
    {
        ArgumentNullException.ThrowIfNull(target);
        try
        {
            using var session = await OpenTargetAsync(target, CancellationToken.None).ConfigureAwait(false);
            var snapshot = session.Snapshot;
            if (BankTransfers.TakeBack(session, arrivals) is { } gone) return TransferStep.Refused(gone);
            session.PackListBoxes();
            await WriteTargetAsync(target, snapshot, session.Serialize(), changeDescription, CancellationToken.None).ConfigureAwait(false);
            return TransferStep.Done;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return TransferStep.From(error);
        }
    }

    /// <summary>
    /// One edit on a game that is not open (its bag, say): read fresh, edited, written in one
    /// verified write. The edit refuses by returning a failure, and then nothing is written.
    /// </summary>
    public async Task<TransferStep> EditAsync(DetectedSave target, Func<ISaveEngineSession, GenerationOutcome> edit)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(edit);
        try
        {
            using var session = await OpenTargetAsync(target, CancellationToken.None).ConfigureAwait(false);
            var snapshot = session.Snapshot;
            if (writer.WhyWritesAreRefused(target.DocumentId, snapshot) is { } refused) return TransferStep.Refused(refused);
            var outcome = edit(session);
            if (!outcome.Success) return TransferStep.Refused(outcome.Message);
            await WriteTargetAsync(target, snapshot, session.Serialize(), outcome.Message, CancellationToken.None).ConfigureAwait(false);
            return TransferStep.Done;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return TransferStep.From(error);
        }
    }

    /// <summary>Something read from a game that is not open (its bag, say), fresh from its file.</summary>
    public async Task<T> ReadAsync<T>(DetectedSave target, Func<ISaveEngineSession, T> read, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(read);
        using var session = await OpenTargetAsync(target, cancellationToken).ConfigureAwait(false);
        return read(session);
    }

    /// <summary>
    /// Why the serialized save would hold fewer Pokémon than the session it came from (a box
    /// smaller than the slots it was shown with, a format that drops a record), or null when a
    /// fresh read of the bytes holds them all. Asked before writing, so a move never empties its
    /// source for a destination that quietly kept less.
    /// </summary>
    public string? LostOnTheWay(ISaveEngineSession session, ReadOnlyMemory<byte> candidate, string? hint = null, SaveFormat format = SaveFormat.Auto)
    {
        ArgumentNullException.ThrowIfNull(session);
        var expected = Occupied(session);
        using var reopened = engine.OpenSession(candidate.ToArray(), hint, format);
        var kept = Occupied(reopened);
        return kept == expected ? null : $"its file would hold {kept} of {expected} Pokémon.";
    }

    private static int Occupied(ISaveEngineSession session) => session.Snapshot.Slots.Count(s => s.Species is not null);

    /// <summary>The target save's slots, read fresh, so the player can choose where a batch starts.</summary>
    public async Task<IReadOnlyList<SlotSummary>> ReadSlotsAsync(DetectedSave target, CancellationToken cancellationToken = default)
    {
        using var session = await OpenTargetAsync(target, cancellationToken).ConfigureAwait(false);
        return session.Snapshot.Slots;
    }

    /// <summary>Re-reads the target save and opens it as a throwaway session; the caller disposes it.</summary>
    private async Task<ISaveEngineSession> OpenTargetAsync(DetectedSave target, CancellationToken cancellationToken)
    {
        // The open game has a live session of its own: writing its file from here would leave that
        // session holding older slots, and its next write would erase what just arrived.
        if (sessions.Current?.Document.DocumentId == target.DocumentId)
            throw new InvalidOperationException($"{target.GameLabel} is open. Send to it as the connected game.");
        var bytes = await access.ReadAsync(target.DocumentId, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        // The engine sees the chosen game and route, never the custom display name.
        return engine.OpenSession(bytes.ToArray(), target.EngineHint, target.Format);
    }

    private async Task WriteTargetAsync(DetectedSave target, SaveSnapshot snapshot, ReadOnlyMemory<byte> candidate,
        string changeDescription, CancellationToken cancellationToken) =>
        await writer.WriteAsync(target.DocumentId, snapshot, candidate, changeDescription, cancellationToken).ConfigureAwait(false);
}

using PKForge.Domain;

namespace PKForge.Engine;

/// <summary>One Pokémon of a batch bound for a save: its bytes, recorded format and name.</summary>
public sealed record TransferItem(byte[] Data, string? Format, string Nickname);

/// <summary>A Pokémon that landed in a save: where it was put and the exact bytes the save holds for it.</summary>
public sealed record TransferArrival(SlotRef Slot, byte[] Data);

/// <summary>A Pokémon leaving a save: where it stood and the exact bytes the destination was given.</summary>
public sealed record TransferDeparture(SlotRef Slot, byte[] Data);

/// <summary>How one step of a move ended.</summary>
public enum TransferStepResult
{
    /// <summary>It happened, and was verified.</summary>
    Done,
    /// <summary>It did not happen: that side is exactly as it was.</summary>
    Refused,
    /// <summary>It was attempted and could not be verified: that side may or may not have changed.</summary>
    Uncertain,
}

/// <summary>One step's end and, unless it is done, why.</summary>
public readonly record struct TransferStep(TransferStepResult Result, string Reason = "")
{
    public static TransferStep Done { get; } = new(TransferStepResult.Done);
    public static TransferStep Refused(string reason) => new(TransferStepResult.Refused, reason);
    public static TransferStep Uncertain(string reason) => new(TransferStepResult.Uncertain, reason);

    public bool IsDone => Result == TransferStepResult.Done;

    /// <summary>What a failed write means. Only <see cref="SaveWriteFailedException"/> is thrown once
    /// bytes may have reached the document; every other refusal happens before the write.</summary>
    public static TransferStep From(Exception error) =>
        error is SaveWriteFailedException ? Uncertain(error.Message) : Refused(error.Message);
}

/// <summary>What a whole batch transfer did.</summary>
/// <param name="Success">Every Pokémon is at the destination and, for a move, has left the source.</param>
/// <param name="Duplicated">Both sides may hold the batch. Nothing is lost.</param>
/// <param name="Uncertain">A save write could not be verified, so the message says what to check.</param>
public sealed record BatchTransferOutcome(bool Success, string Message, bool Duplicated = false, bool Uncertain = false);

/// <summary>
/// All-or-nothing transfers between saves and the Bank. The destination takes the whole batch
/// first, in one durable write; the source lets go only once that write is verified. If the source
/// provably kept its Pokémon, the destination gives its copies back. When a write's result is
/// unknown nothing else is deleted: a duplicate can be released later, a lost Pokémon cannot.
/// Steps run on the caller's context, because they drive UI-bound save writes.
/// </summary>
public static class BankTransfers
{
    /// <summary>
    /// Imports every item into the given empty slots of <paramref name="session"/>, in order,
    /// or stops at the first one that cannot enter and returns its index (-1 when all landed).
    /// A refusal leaves the session partly written: the caller discards it rather than saving.
    /// Downgrades are allowed, so only call this after the user confirmed the transfer preview.
    /// </summary>
    public static int ImportAll(ISaveEngineSession session, IReadOnlyList<TransferItem> items, IReadOnlyList<SlotRef> rooms, out string? refusal)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(rooms);
        refusal = null;
        if (rooms.Count < items.Count)
        {
            refusal = $"there {(rooms.Count == 1 ? "is 1 empty slot" : $"are {rooms.Count} empty slots")} for {items.Count} Pokémon.";
            return rooms.Count;
        }
        for (var i = 0; i < items.Count; i++)
        {
            var (box, slot) = (rooms[i].Box, rooms[i].Slot);
            // The caller's picture of the save can be older than its last write, and an arrival
            // must never replace what is stored.
            if (box >= 0 && !session.ReadEntity(box, slot).IsEmpty)
            {
                refusal = $"box {box + 1}, slot {slot + 1} is no longer empty.";
                return i;
            }
            if (!TryImport(session, box, slot, items[i].Data, out refusal, items[i].Format))
                return i;
            if (box >= 0 && session.ReadEntity(box, slot).IsEmpty)
            {
                refusal = $"box {box + 1}, slot {slot + 1} did not keep it.";
                return i;
            }
        }
        return -1;
    }

    /// <summary>
    /// Plans the batch against the session's slots as they are now, from <paramref name="startAt"/>
    /// on, and imports it. Returns null when every one landed, else a sentence naming the Pokémon
    /// that could not enter and why; the caller then discards the session.
    /// </summary>
    public static string? Land(ISaveEngineSession session, IReadOnlyList<TransferItem> items, SlotRef? startAt, string label,
        out IReadOnlyList<TransferArrival> arrivals)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(items);
        arrivals = [];
        var rooms = SlotPlanning.FreeSlotsFrom(session.Snapshot.Slots, startAt).Take(items.Count).ToArray();
        if (rooms.Length < items.Count)
            return NoRoom(label, startAt, rooms.Length, items.Count);
        if (ImportAll(session, items, rooms, out var refusal) is var failed and >= 0)
            return Refusal(session.Snapshot, items[failed], label, refusal);
        arrivals = [.. rooms.Select(room => new TransferArrival(room, session.ExportSlot(room.Box, room.Slot).Data))];
        return null;
    }

    internal static string NoRoom(string label, SlotRef? startAt, int rooms, int wanted)
    {
        var from = startAt is { } at ? $" from box {at.Box + 1} slot {at.Slot + 1} onward" : "";
        return rooms == 0
            ? $"{label} has no empty box slot{from}."
            : $"{label} has room for {rooms} of {wanted} Pokémon{from}.";
    }

    internal static string Refusal(SaveSnapshot target, TransferItem item, string label, string? reason) => reason is not null
        ? $"{item.Nickname} cannot go to {label}: {reason}"
        : TransferCompatibility.ExplainRefusal(item.Data, item.Nickname, target.Format, target.Generation, label, item.Format)
            ?? $"{item.Nickname} cannot enter {label}.";

    /// <summary>
    /// Imports through the engine's reporting path when available, so a refusal says why.
    /// Downgrades are allowed: only call this after the user confirmed the transfer preview.
    /// </summary>
    public static bool TryImport(ISaveEngineSession session, int box, int slot, byte[] bytes, out string? refusal, string? format = null)
    {
        refusal = null;
        if (session is SaveEngineSession engineSession)
            return engineSession.ImportSlotWithReport(box, slot, bytes, out refusal, format) is not null;
        return session.ImportSlot(box, slot, bytes, format);
    }

    /// <summary>
    /// Empties the slots of a batch the destination now holds, but only while each one still holds
    /// exactly the Pokémon that was sent. Nothing changes when any of them does not. Null on success.
    /// </summary>
    public static string? Release(ISaveEngineSession session, IReadOnlyList<TransferDeparture> departures)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(departures);
        foreach (var leaving in departures)
            if (!Holds(session, leaving.Slot, leaving.Data))
                return $"{SlotLabel(leaving.Slot)} no longer holds the Pokémon that was sent";
        SlotReleases.ReleaseAll(session, departures.Select(d => (d.Slot.Box, d.Slot.Slot)));
        return null;
    }

    /// <summary>
    /// Takes a batch back out of the save it had reached. Each one is found by its exact bytes,
    /// because a Game Boy box closes its gaps when written; if any is not there any more, nothing
    /// is removed and the reason is returned. Null on success.
    /// </summary>
    public static string? TakeBack(ISaveEngineSession session, IReadOnlyList<TransferArrival> arrivals)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(arrivals);
        var found = new HashSet<SlotRef>();
        IReadOnlyList<SlotRef>? occupied = null;
        foreach (var arrival in arrivals)
        {
            if (!found.Contains(arrival.Slot) && Holds(session, arrival.Slot, arrival.Data))
            {
                found.Add(arrival.Slot);
                continue;
            }
            occupied ??= [.. session.Snapshot.Slots.Where(s => s.Box >= 0 && s.Species is not null).Select(s => new SlotRef(s.Box, s.Slot))];
            var moved = occupied.Where(at => !found.Contains(at) && Holds(session, at, arrival.Data)).Take(1).ToArray();
            if (moved.Length == 0) return $"{SlotLabel(arrival.Slot)} no longer holds the Pokémon that arrived there";
            found.Add(moved[0]);
        }
        SlotReleases.ReleaseAll(session, found.Select(at => (at.Box, at.Slot)));
        return null;
    }

    private static bool Holds(ISaveEngineSession session, SlotRef at, byte[] data)
    {
        try
        {
            return !session.ReadEntity(at.Box, at.Slot).IsEmpty
                && session.ExportSlot(at.Box, at.Slot).Data.AsSpan().SequenceEqual(data);
        }
        catch (ArgumentException)
        {
            return false; // the party is shorter than it was
        }
    }

    internal static string SlotLabel(SlotRef at) => at.Box == -1 ? $"party slot {at.Slot + 1}" : $"box {at.Box + 1}, slot {at.Slot + 1}";

    /// <summary>
    /// Moves (or copies, when <paramref name="releaseSource"/> is null) a whole batch of
    /// <paramref name="count"/> Pokémon. <paramref name="writeDestination"/> takes every one in
    /// a single durable write or none. Only when that is <see cref="TransferStepResult.Done"/> does
    /// <paramref name="releaseSource"/> let them go, and only when the source provably kept them
    /// does <paramref name="undoDestination"/> take the destination's copies back.
    /// <paramref name="remember"/> (Pokémon History) runs once the destination's verified write stands.
    /// </summary>
    public static async Task<BatchTransferOutcome> MoveAsync(int count, string destination,
        Func<Task<TransferStep>> writeDestination, Func<Task<TransferStep>>? releaseSource, Func<Task<TransferStep>> undoDestination,
        Action? remember = null)
    {
        ArgumentNullException.ThrowIfNull(writeDestination);
        ArgumentNullException.ThrowIfNull(undoDestination);
        if (count == 0) return new BatchTransferOutcome(false, "Nothing to send.");

        var write = await Run(writeDestination);
        if (write.Result == TransferStepResult.Refused)
            return new BatchTransferOutcome(false, $"Nothing was sent. {write.Reason}");
        if (write.Result == TransferStepResult.Uncertain)
            return new BatchTransferOutcome(false,
                $"{Count(count)} may have reached {destination}, but that could not be confirmed. " +
                $"The original{(count == 1 ? " is" : "s are")} kept. {write.Reason}", Duplicated: true, Uncertain: true);
        if (releaseSource is null)
        {
            remember?.Invoke();
            return new BatchTransferOutcome(true, $"Copied {Count(count)} to {destination}.");
        }

        // A callback can throw after the source write, for example while refreshing the UI.
        // Only an explicit refusal proves that it is safe to delete the destination copies.
        TransferStep release;
        try { release = await releaseSource(); }
        catch (Exception error) when (error is not OutOfMemoryException) { release = TransferStep.Uncertain(error.Message); }
        if (release.Result != TransferStepResult.Refused) remember?.Invoke(); // the destination keeps them
        if (release.IsDone)
            return new BatchTransferOutcome(true, $"Moved {Count(count)} to {destination}.");
        if (release.Result == TransferStepResult.Uncertain)
            // The source may already have let go: the destination's copies could be the only ones left.
            return new BatchTransferOutcome(false,
                $"{Count(count)} reached {destination}, but their removal from the source could not be verified. " +
                $"{destination} keeps them; the originals may still be there too. {release.Reason}", Duplicated: true, Uncertain: true);

        var undo = await Run(undoDestination);
        if (undo.Result == TransferStepResult.Refused) remember?.Invoke();
        return undo.Result switch
        {
            TransferStepResult.Done => new BatchTransferOutcome(false,
                $"Nothing was sent. They could not leave where they were ({release.Reason}), so {destination} gave them back."),
            TransferStepResult.Refused => new BatchTransferOutcome(false,
                $"{Count(count)} reached {destination} but could not leave where they were ({release.Reason}), and {destination} " +
                $"could not give them back ({undo.Reason}). Nothing is lost: both places now hold them.", Duplicated: true),
            _ => new BatchTransferOutcome(false,
                $"They could not leave where they were ({release.Reason}), so the originals are safe, but {destination} could not be " +
                $"verified after giving its copies back. {undo.Reason}", Duplicated: true, Uncertain: true),
        };
    }

    /// <summary>Save → Bank: the Bank takes the batch in one index write before
    /// <paramref name="releaseFromSave"/> (null for a copy) empties the save's slots.</summary>
    public static Task<BatchTransferOutcome> DepositAsync(
        IBankService bank, IReadOnlyList<BankDeposit> deposits, Func<Task<TransferStep>>? releaseFromSave)
    {
        ArgumentNullException.ThrowIfNull(bank);
        ArgumentNullException.ThrowIfNull(deposits);
        IReadOnlyList<BankEntry> added = [];
        return MoveAsync(deposits.Count, "the Bank",
            () =>
            {
                added = bank.AddMany(deposits);
                for (var i = 0; i < added.Count; i++)
                    if (!bank.GetData(added[i].Id).AsSpan().SequenceEqual(deposits[i].Data))
                    {
                        // The storage gave back other bytes than it was handed: keep the originals.
                        bank.RemoveMany([.. added.Select(e => e.Id)]);
                        return Step(TransferStep.Refused("The Bank did not store them correctly."));
                    }
                return Step(TransferStep.Done);
            },
            releaseFromSave,
            () => Step(ReleaseBankCopies(bank, [.. added.Select((e, i) => (e.Id, deposits[i].Data))])));
    }

    /// <summary>Bank → save: <paramref name="writeSave"/> places the batch in one save write, then
    /// the entries leave the Bank in one index write; <paramref name="undoSave"/> takes them back
    /// out of the save if the Bank cannot let go.</summary>
    /// <param name="items">What was sent, entry by entry: an entry edited since then stays in the Bank.</param>
    public static Task<BatchTransferOutcome> WithdrawAsync(
        IBankService bank, IReadOnlyList<Guid> ids, IReadOnlyList<TransferItem> items, string destination,
        Func<Task<TransferStep>> writeSave, Func<Task<TransferStep>> undoSave, Action? remember = null)
    {
        ArgumentNullException.ThrowIfNull(bank);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(items);
        if (ids.Count != items.Count) throw new ArgumentException("Every entry needs the bytes that were sent.", nameof(items));
        if (WhyTheyCannotLeave(bank, ids, items) is { } stuck)
            return Task.FromResult(new BatchTransferOutcome(false, $"Nothing was sent. {stuck}"));
        return MoveAsync(ids.Count, destination, writeSave,
            () => Step(ReleaseBankCopies(bank, [.. ids.Select((id, i) => (id, items[i].Data))])),
            undoSave, remember);
    }

    /// <summary>Why a batch cannot leave the Bank as it was read, or null when it can.</summary>
    private static string? WhyTheyCannotLeave(IBankService bank, IReadOnlyList<Guid> ids, IReadOnlyList<TransferItem> items)
    {
        var entries = bank.GetAll().ToDictionary(e => e.Id);
        var locked = bank.LockedBoxes;
        for (var i = 0; i < ids.Count; i++)
        {
            if (!entries.TryGetValue(ids[i], out var entry)) return $"{items[i].Nickname} is no longer in the Bank";
            if (locked.Contains(entry.Box)) return $"{items[i].Nickname} is in a locked box. {BankBoxLocks.Refusal(entry.Box)}";
            if (!bank.GetData(ids[i]).AsSpan().SequenceEqual(items[i].Data)) return $"{items[i].Nickname} changed in the Bank";
        }
        return null;
    }

    private static TransferStep ReleaseBankCopies(IBankService bank, IReadOnlyList<(Guid Id, byte[] Data)> originals)
    {
        try
        {
            return bank.TryReleaseTransferred(originals) ? TransferStep.Done
                : TransferStep.Refused("a Bank entry changed or was locked");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The Bank publishes its index atomically. A failed index write leaves the originals in place.
            return TransferStep.Refused(error.Message);
        }
    }

    private static Task<TransferStep> Step(TransferStep step) => Task.FromResult(step);

    private static async Task<TransferStep> Run(Func<Task<TransferStep>> step)
    {
        try { return await step(); }
        catch (Exception error) when (error is not OutOfMemoryException) { return TransferStep.From(error); }
    }

    private static string Count(int n) => n == 1 ? "1 Pokémon" : $"{n} Pokémon";
}

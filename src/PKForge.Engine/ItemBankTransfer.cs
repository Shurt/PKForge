using System.Text.Json;
using PKForge.Domain;

namespace PKForge.Engine;

/// <summary>What one Item Bank move did: whether it landed, what to tell the player, how many moved.</summary>
public sealed record ItemBankMoveResult(bool Success, string Message, int Moved);

/// <summary>
/// An Item Bank move between the bank and any game's bag. The caller hands in one delegate that
/// runs an edit on the save and writes it (<c>writeSave</c>); the edit goes through
/// <see cref="ItemBankService"/>, so the rules are the bag's own. Whichever side receives the items
/// is written first, so no failure in between can lose them: a deposit banks them, then writes the
/// save; a withdrawal writes the save, then takes them from the bank. A save write that did not
/// happen undoes this move alone on the bank as it is by then (<see cref="ItemBank.ThreeWay"/>). One
/// that could not be confirmed (<see cref="TransferStepResult.Uncertain"/>) leaves the bank its
/// copy and says so: the items may then exist twice, never not at all.
/// </summary>
public static class ItemBankTransfer
{
    public static async Task<ItemBankMoveResult> DepositAsync(IItemBankStore bank,
        Func<Func<ISaveEngineSession, GenerationOutcome>, Task<TransferStep>> writeSave, string pouch, int itemId, int amount)
    {
        ArgumentNullException.ThrowIfNull(bank);
        ArgumentNullException.ThrowIfNull(writeSave);
        ItemBank? before = null, after = null;
        ItemBankDeposit? deposit = null;
        var step = await writeSave(session =>
        {
            try
            {
                var read = bank.Read();
                var next = ItemBankService.Deposit(session, read, pouch, itemId, amount, out var planned);
                bank.Update(current => ItemBank.ThreeWay(read, current, next));
                (before, after, deposit) = (read, next, planned);
                return new GenerationOutcome(true, $"{planned.Name} ×{planned.Moved} to the Item Bank");
            }
            catch (InvalidOperationException refused) { return new GenerationOutcome(false, refused.Message); }
            catch (Exception error) when (IsStoreFailure(error))
            {
                return new GenerationOutcome(false, $"The Item Bank could not be written: {error.Message}");
            }
        }).ConfigureAwait(false);

        if (deposit is null || before is null || after is null) return new ItemBankMoveResult(false, step.Reason, 0);
        if (step.IsDone) return new ItemBankMoveResult(true, $"Saved: {deposit.Name} ×{deposit.Moved} is in the Item Bank.", deposit.Moved);
        if (step.Result == TransferStepResult.Uncertain)
            return new ItemBankMoveResult(false,
                $"The save could not be confirmed, so the Item Bank keeps its {deposit.Name} ×{deposit.Moved}. Check the bag before playing on: they may be in both. {step.Reason}", 0);
        try { bank.Update(current => ItemBank.ThreeWay(after, current, before)); }
        catch (Exception error) when (IsStoreFailure(error))
        {
            return new ItemBankMoveResult(false,
                $"Not saved: the bag keeps its items, but the Item Bank could not be put back and shows {deposit.Name} ×{deposit.Moved} too: {error.Message}", 0);
        }
        return new ItemBankMoveResult(false, $"Not saved: the file and the Item Bank were left as they were. {step.Reason}", 0);
    }

    public static async Task<ItemBankMoveResult> WithdrawAsync(IItemBankStore bank,
        Func<Func<ISaveEngineSession, GenerationOutcome>, Task<TransferStep>> writeSave, string key, int amount, string name)
    {
        ArgumentNullException.ThrowIfNull(bank);
        ArgumentNullException.ThrowIfNull(writeSave);
        ItemBank? before = null, after = null;
        var moved = 0;
        var step = await writeSave(session =>
        {
            try
            {
                var read = bank.Read();
                var next = ItemBankService.Withdraw(session, read, key, amount, out var fitted);
                if (fitted <= 0) return new GenerationOutcome(false, $"No room for {name}: the pouch is full or at this game's cap.");
                (before, after, moved) = (read, next, fitted);
                return new GenerationOutcome(true, $"{name} ×{fitted} from the Item Bank");
            }
            catch (InvalidOperationException refused) { return new GenerationOutcome(false, refused.Message); }
            catch (Exception error) when (IsStoreFailure(error))
            {
                return new GenerationOutcome(false, $"The Item Bank could not be read: {error.Message}");
            }
        }).ConfigureAwait(false);

        if (before is null || after is null) return new ItemBankMoveResult(false, step.Reason, 0);
        if (step.Result == TransferStepResult.Uncertain)
            return new ItemBankMoveResult(false,
                $"The save could not be confirmed, so {name} ×{moved} stay banked. Check the bag before playing on: they may be in both. {step.Reason}", 0);
        if (!step.IsDone) return new ItemBankMoveResult(false, $"Not saved: the file was left as it was, the items stay banked. {step.Reason}", 0);
        try { bank.Update(current => ItemBank.ThreeWay(before, current, after)); }
        catch (Exception error) when (IsStoreFailure(error))
        {
            return new ItemBankMoveResult(true,
                $"Saved: {name} ×{moved} are in the bag, but the Item Bank could not be written and still shows them: {error.Message}", moved);
        }
        var wanted = Math.Min(amount, before.CountOf(key));
        return new ItemBankMoveResult(true, moved < wanted
            ? $"{name} ×{moved} came out: this game stops there. The rest stays banked."
            : $"Saved: {name} ×{moved} from the Item Bank.", moved);
    }

    /// <summary>Throws banked items away: the bank alone changes, no save is touched.</summary>
    public static ItemBankMoveResult Discard(IItemBankStore bank, string key, int amount, string name)
    {
        ArgumentNullException.ThrowIfNull(bank);
        var gone = 0;
        bank.Update(current =>
        {
            gone = Math.Min(Math.Max(1, amount), current.CountOf(key));
            return gone <= 0 ? current : current.Withdraw(key, gone);
        });
        return gone <= 0
            ? new ItemBankMoveResult(false, "The Item Bank holds none.", 0)
            : new ItemBankMoveResult(true, $"{name} ×{gone} thrown away.", gone);
    }

    private static bool IsStoreFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException;
}

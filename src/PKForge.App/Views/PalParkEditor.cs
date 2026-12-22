using PKForge.App.Services;
using PKForge.App.Theme;
using PKForge.App.ViewModels;
using PKForge.Domain;
using PKForge.Engine;

namespace PKForge.App.Views;

/// <summary>
/// The Gen 4 Pal Park (<see cref="PalParkService"/>): the six Pokémon a GBA migration leaves for
/// the Catching Show, and the transfer lock. A Pokémon goes in as a copy, from the save's boxes or
/// the Bank, converted like a real Gen 3 → 4 migration; whatever it came from stays where it is.
/// Every write goes through <see cref="BoxBrowserViewModel.RunMutationAsync"/>.
/// </summary>
public static class PalParkEditor
{
    private const string Title = "Pal Park";
    private const string FillEmpty = "Fill the empty places from a box…";
    private const string Lock = "Transfer lock…";

    public static async Task ShowAsync(Grid host, ISaveEngineSession session, BoxBrowserViewModel viewModel)
    {
        while (true)
        {
            var state = PalParkService.GetState(session);
            var labels = state.Slots.Select(SlotLabel).ToArray();
            var options = state.Slots.Select((slot, i) => new PadOption(labels[i],
                Accent: slot.Occupied ? slot.Legal ? UiTokens.Green : UiTokens.GiftRed : null,
                Detail: slot.Occupied ? slot.Origin : null)).ToList();
            if (state.Occupied < PalParkService.SlotCount) options.Add(new(FillEmpty, IconPath: "fill"));
            options.Add(new(Lock, IconPath: "padlock", Detail: state.Lock.Armed ? "On: one migration a day from each GBA game." : "Off."));

            var choice = await EditorMenu.ShowAsync(host, Title,
                "The Pokémon waiting for the Catching Show. The game wants all six places empty before the next migration.", options.ToArray());
            var going = choice switch
            {
                null => false,
                FillEmpty => await FillAsync(host, session, viewModel, state),
                Lock => await ClearLockAsync(host, viewModel, state),
                _ when Array.IndexOf(labels, choice) is var index and >= 0 => state.Slots[index].Occupied
                    ? await ShowSlotAsync(host, session, viewModel, state.Slots[index])
                    : await PutInAsync(host, session, viewModel, index),
                _ => true,
            };
            if (!going) return;
        }
    }

    // Each of these is false when a write was refused or failed: the save was reopened then, so the
    // session shown here is out of date and the screen closes with the reason in the status.

    private static async Task<bool> ShowSlotAsync(Grid host, ISaveEngineSession session, BoxBrowserViewModel viewModel, PalParkSlot slot)
    {
        const string replace = "Replace it…";
        const string clear = "Empty this place";
        var choice = await EditorMenu.ShowAsync(host, slot.Nickname, $"{slot.SpeciesName} Lv. {slot.Level}\n{slot.Origin}",
            new PadOption(replace, IconPath: "move"), new PadOption(clear, IconPath: "clear"));
        if (choice == replace) return await PutInAsync(host, session, viewModel, slot.Index);
        if (choice != clear) return true;
        if (await WorldEventsMenu.BlockedAsync(host, Title, "Read-only here.", SaveAction.EditMon)) return true;
        if (!await PadMenu.ConfirmAsync(host, "Empty this place?", $"{slot.Nickname} leaves the Pal Park for good. Restore points can undo it.", "Empty")) return true;
        return await WorldEventsMenu.WriteAsync(viewModel, s =>
        {
            PalParkService.Clear(s, slot.Index);
            return $"Place {slot.Index + 1} is empty.";
        }, SaveAction.EditMon);
    }

    private static async Task<bool> PutInAsync(Grid host, ISaveEngineSession session, BoxBrowserViewModel viewModel, int index)
    {
        if (await WorldEventsMenu.BlockedAsync(host, Title, "Read-only here.", SaveAction.Duplicate)) return true;
        if (await PickSourceAsync(host, session) is not { } source) return true;
        var hax = HaXMode.IsOn;
        var preview = PalParkService.Preview(session, source, hax);
        if (!preview.Allowed)
        {
            await PadMenu.ShowAsync(host, "Cannot go in", preview.Refusal, "OK");
            return true;
        }
        var lines = new List<string>
        {
            $"{preview.SpeciesName} Lv. {preview.Level} is copied to place {index + 1}. The original stays where it is.",
            $"Legality: {preview.Verdict}",
        };
        lines.AddRange(preview.Warnings);
        if (!await PadMenu.ConfirmAsync(host, preview.FromGba ? "Put in the Pal Park?" : "HaX: not from a GBA game",
                string.Join(Environment.NewLine, lines.Where(l => l.Length > 0)), "Put in")) return true;
        return await viewModel.RunMutationAsync(s =>
        {
            var done = PalParkService.Put(s, index, source, hax);
            return new GenerationOutcome(done.Allowed, done.Allowed
                ? $"{done.SpeciesName} waits in place {index + 1}. {done.Verdict}."
                : done.Refusal ?? "Refused.");
        }, Math.Max(0, viewModel.SelectedSlot), refreshSlot: false, action: SaveAction.Duplicate);
    }

    private static async Task<bool> FillAsync(Grid host, ISaveEngineSession session, BoxBrowserViewModel viewModel, PalParkState state)
    {
        if (await WorldEventsMenu.BlockedAsync(host, Title, "Read-only here.", SaveAction.Duplicate)) return true;
        if (await PickBoxAsync(host, session) is not { } sources) return true;
        var hax = HaXMode.IsOn;
        if (!await PadMenu.ConfirmAsync(host, "Fill the Pal Park?",
                $"Copies this box's Pokémon into the {PalParkService.SlotCount - state.Occupied} empty places." +
                (hax ? " HaX mode: Pokémon not from a GBA game go in too, and will not be legal." : " Only Pokémon from a GBA game go in."),
                "Fill")) return true;
        return await WorldEventsMenu.WriteAsync(viewModel, s =>
        {
            var (placed, skipped) = PalParkService.Fill(s, sources, hax);
            var note = skipped.Count > 0 ? $" Skipped: {skipped[0]}" + (skipped.Count > 1 ? $" (+{skipped.Count - 1})" : "") : "";
            return placed > 0 ? $"{placed} Pokémon put in.{note}" : $"Nothing could go in.{note}";
        }, SaveAction.Duplicate);
    }

    private static async Task<bool> ClearLockAsync(Grid host, BoxBrowserViewModel viewModel, PalParkState state)
    {
        const string lockOnly = "Clear the lock";
        const string all = "Clear the lock and the history";
        var detail = (state.Lock.Armed
                ? "The game allows one migration a day from each GBA game. Clearing the lock allows another now."
                : "There is no lock.")
            + $"{Environment.NewLine}The history lists the GBA trainers that migrated already: {state.Lock.TrainersRecorded}.";
        if (await WorldEventsMenu.BlockedAsync(host, "Transfer lock", detail, SaveAction.EditTrainer)) return true;
        var choice = await PadMenu.ShowAsync(host, "Transfer lock", detail, lockOnly, all, "Cancel");
        if (choice is not (lockOnly or all)) return true;
        return await WorldEventsMenu.WriteAsync(viewModel, s => PalParkService.ClearLock(s, choice == all)
            ? choice == all ? "Lock and history cleared." : "Lock cleared."
            : "There was nothing to clear.", SaveAction.EditTrainer);
    }

    private const string FromSave = "The save's boxes";
    private const string FromBank = "The Bank";

    private static IBankService? Bank => IPlatformApplication.Current?.Services.GetService<IBankService>();

    private static async Task<string?> PickOriginAsync(Grid host, string title) => Bank is null ? FromSave
        : await PadMenu.ShowAsync(host, title, HaXMode.IsOn
                ? "HaX mode is on: any Pokémon can go in, but only one from a GBA game is legal."
                : "Only Pokémon from a GBA game (Ruby, Sapphire, Emerald, FireRed, LeafGreen, Colosseum, XD) can go in.",
            new PadOption(FromSave, IconPath: "box"), new PadOption(FromBank, IconPath: "storage"));

    private static bool Known(int? species) => species is > 0 and <= PalParkService.MaxSpecies;

    private static async Task<PalParkSource?> PickSourceAsync(Grid host, ISaveEngineSession session)
    {
        var origin = await PickOriginAsync(host, "Put in from");
        if (origin is null) return null;
        if (origin == FromBank && Bank is { } bank)
        {
            var entries = bank.GetAll().Where(e => Known(e.Info.Species))
                .OrderBy(e => e.Info.Generation == 3 ? 0 : 1).ThenBy(e => e.Box).ThenBy(e => e.Slot).ToList();
            if (await PickOrSayAsync(host, FromBank, entries, (e, i) => new PickItem(i, $"{Label(e.Info.Nickname, e.Info.Species)} Lv. {e.Info.Level}",
                    Detail: $"Bank box {e.Box + 1}, slot {e.Slot + 1} · {e.Info.SourceName}")
                { Tag = e.Info.Format, Muted = e.Info.Generation != 3 }) is not { } entry) return null;
            return PalParkSource.FromBytes(bank.GetData(entry.Id), entry.Info.Format);
        }
        var slots = session.Snapshot.Slots.Where(s => Known(s.Species) && !s.IsEgg).OrderBy(s => s.Box).ThenBy(s => s.Slot).ToList();
        return await PickOrSayAsync(host, FromSave, slots, (s, i) => new PickItem(i, Label(s.Nickname, s.Species ?? 0),
            Detail: s.Box < 0 ? $"Party, slot {s.Slot + 1}" : $"Box {s.Box + 1}, slot {s.Slot + 1}")) is { } slot
            ? PalParkSource.FromSave(slot.Box, slot.Slot) : null;
    }

    private static async Task<IReadOnlyList<PalParkSource>?> PickBoxAsync(Grid host, ISaveEngineSession session)
    {
        var origin = await PickOriginAsync(host, "Fill from");
        if (origin is null) return null;
        if (origin == FromBank && Bank is { } bank)
        {
            var boxes = bank.GetAll().Where(e => Known(e.Info.Species)).GroupBy(e => e.Box).OrderBy(g => g.Key).ToList();
            return await PickOrSayAsync(host, FromBank, boxes, (g, i) => new PickItem(i, $"Bank box {g.Key + 1}",
                    Detail: $"{g.Count()} Pokémon, {g.Count(e => e.Info.Generation == 3)} from a GBA game")) is { } box
                ? [.. box.OrderBy(e => e.Slot).Select(e => PalParkSource.FromBytes(bank.GetData(e.Id), e.Info.Format))] : null;
        }
        var groups = session.Snapshot.Slots.Where(s => s.Box >= 0 && Known(s.Species) && !s.IsEgg).GroupBy(s => s.Box).OrderBy(g => g.Key).ToList();
        return await PickOrSayAsync(host, FromSave, groups, (g, i) => new PickItem(i, $"Box {g.Key + 1}", Detail: $"{g.Count()} Pokémon")) is { } group
            ? [.. group.OrderBy(s => s.Slot).Select(s => PalParkSource.FromSave(s.Box, s.Slot))] : null;
    }

    private static async Task<T?> PickOrSayAsync<T>(Grid host, string title, List<T> from, Func<T, int, PickItem> row) where T : class
    {
        if (from.Count > 0)
            return await PickerMenu.ShowAsync(host, title, [.. from.Select(row)]) is { } picked ? from[picked.Id] : null;
        await PadMenu.ShowAsync(host, title, "Nothing here the Pal Park knows.", "OK");
        return null;
    }

    private static string SlotLabel(PalParkSlot slot) =>
        slot.Occupied ? $"{slot.Index + 1} · {slot.Nickname} Lv. {slot.Level}" : $"{slot.Index + 1} · empty";

    private static string Label(string? nickname, int species) => string.IsNullOrWhiteSpace(nickname) ? $"No. {species}" : nickname;
}

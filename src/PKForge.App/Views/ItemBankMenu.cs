using System.Text.Json;
using PKForge.App.Services;
using PKForge.App.ViewModels;
using PKForge.Domain;
using PKForge.Engine;

namespace PKForge.App.Views;

/// <summary>A game the Item Bank trades with: the open one, or another save (<c>Other</c>).</summary>
public sealed record ItemBankGame(string Label, DetectedSave? Other);

/// <summary>
/// The Item Bank: items kept outside any game, taken out of one bag and put in another. A menu
/// over <see cref="ItemBankTransfer"/>, which writes the receiving side first so a write that
/// fails half way can leave items in both places but never in neither. The open game is written
/// through its live session, every other one through <see cref="TransferService"/>.
/// </summary>
public static class ItemBankMenu
{
    private const string Title = "Item Bank";
    private const string TakeOut = "Take items out…";
    private const string PutIn = "Put items in…";
    private const string MakeItems = "Make items…";
    private const SaveAction Action = SaveAction.EditInventory;

    private static ItemBankSort _sort = ItemBankSort.Name;

    /// <param name="pickGame">Asks which game to trade with (the prompt is its subtitle); null cancels.</param>
    public static async Task ShowAsync(Grid host, BoxBrowserViewModel viewModel, Func<string, Task<ItemBankGame?>> pickGame)
    {
        var services = IPlatformApplication.Current!.Services;
        var store = services.GetRequiredService<IItemBankStore>();
        while (true)
        {
            try
            {
                var bank = store.Read();
                var blocked = HardcoreMode.Blocks(Action, out var status);
                var sort = $"Order: {ItemBankShelf.Label(_sort)}";
                var options = new List<PadOption>
                {
                    new(TakeOut, IconPath: "bag", Detail: "Into a game's bag, or away."),
                    new(sort, IconPath: "sort"),
                };
                if (!blocked)
                {
                    options.Insert(1, new(PutIn, IconPath: "storage", Detail: "From a game's bag."));
                    options.Insert(2, new(MakeItems, IconPath: "create", Detail: "Any item a game's bag can hold."));
                }
                var held = bank.Entries.Sum(e => (long)e.Count);
                var summary = bank.Entries.Count == 0 ? "Empty." : $"{held:N0} item{(held == 1 ? "" : "s")}, {bank.Entries.Count} kind{(bank.Entries.Count == 1 ? "" : "s")}.";
                if (blocked) summary += Environment.NewLine + status;
                var choice = await PadMenu.ShowAsync(host, Title, summary, options.ToArray());
                if (choice is null) return;
                if (choice == sort) _sort = ItemBankShelf.Next(_sort);
                else if (choice == TakeOut) await TakeOutAsync(host, viewModel, store, pickGame, blocked);
                else if (choice == PutIn) await PutInAsync(host, viewModel, store, pickGame);
                else if (choice == MakeItems) await MakeAsync(host, store);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                or InvalidOperationException or NotSupportedException or JsonException)
            {
                AppLog.Error("item-bank", "The Item Bank could not finish", error);
                await PadMenu.ShowAsync(host, Title, ErrorText.Plain(error), "OK");
                return;
            }
        }
    }

    private static async Task TakeOutAsync(Grid host, BoxBrowserViewModel viewModel, IItemBankStore store,
        Func<string, Task<ItemBankGame?>> pickGame, bool blocked)
    {
        while (true)
        {
            var rows = ItemBankShelf.Rows(store.Read(), null, "", _sort);
            if (rows.Count == 0)
            {
                await PadMenu.ShowAsync(host, Title, "The Item Bank is empty.", "OK");
                return;
            }
            var picked = await PickerMenu.ShowAsync(host, Title, [.. rows.Select((row, i) =>
                new PickItem(i, row.Name, Detail: ItemBankShelf.Origins(row.Entry)) { Tag = $"×{row.Entry.Count}" })]);
            if (picked is null) return;
            var entry = rows[picked.Id].Entry;
            if (blocked)
            {
                await EditorMenu.ShowAsync(host, entry.Name, $"×{entry.Count}{Environment.NewLine}{ItemBankShelf.Origins(entry)}", "OK");
                continue;
            }

            const string send = "Put in a game's bag…";
            const string discard = "Throw away…";
            var choice = await EditorMenu.ShowAsync(host, entry.Name, $"×{entry.Count}{Environment.NewLine}{ItemBankShelf.Origins(entry)}",
                new PadOption(send, IconPath: "bag"), new PadOption(discard, IconPath: "delete"));
            if (choice == send)
            {
                if (await pickGame($"{entry.Name} goes into its bag.") is not { } game) continue;
                var why = await ReadAsync(game, session =>
                {
                    if (!ItemBankService.IsSupported(session)) return "PKForge cannot move items in this game's bag.";
                    return ItemBankOffers.ForPouch(new ItemBank([entry]), "", ItemBankService.Family(session),
                        ItemBankService.Places(session).GetValueOrDefault).FirstOrDefault()?.Reason;
                });
                if (why is not null)
                {
                    await EditorMenu.ShowAsync(host, entry.Name, why, "OK");
                    continue;
                }
                if (await AmountAsync(host, entry.Name, entry.Count) is not { } amount) continue;
                var result = await ItemBankTransfer.WithdrawAsync(store, Writer(game, viewModel), entry.Key, amount, entry.Name);
                await ReportAsync(host, viewModel, result);
            }
            else if (choice == discard)
            {
                if (await AmountAsync(host, $"Throw away {entry.Name}", entry.Count) is not { } amount) continue;
                if (!await PadMenu.ConfirmAsync(host, $"Throw away {entry.Name} ×{amount}?", "They are gone for good. No game is changed.", "Throw away")) continue;
                await ReportAsync(host, viewModel, ItemBankTransfer.Discard(store, entry.Key, amount, entry.Name));
            }
        }
    }

    private sealed record BagRow(string Pouch, int Id, int Count, string Name, string? Kept);

    private static async Task PutInAsync(Grid host, BoxBrowserViewModel viewModel, IItemBankStore store, Func<string, Task<ItemBankGame?>> pickGame)
    {
        if (await pickGame("Its bag's items go into the Item Bank.") is not { } game) return;
        while (true)
        {
            var bag = await ReadAsync(game, session =>
            {
                if (!ItemBankService.IsSupported(session)) return null;
                var names = session.GetItemNames();
                return session.GetBag().SelectMany(pouch => pouch.Items.Where(item => item.Id > 0 && item.Count > 0)
                    .Select(item => new BagRow(pouch.Name, item.Id, item.Count,
                        item.Id < names.Count && names[item.Id].Length > 0 ? names[item.Id] : $"#{item.Id}",
                        ItemBankService.WhyKept(session, pouch.Name, item.Id))))
                    .OrderBy(row => row.Kept is null ? 0 : 1).ToList();
            });
            if (bag is null || bag.Count == 0)
            {
                await PadMenu.ShowAsync(host, Title, bag is null ? "PKForge cannot move items in this game's bag." : "This bag is empty.", "OK");
                return;
            }
            var picked = await PickerMenu.ShowAsync(host, $"From {game.Label}", [.. bag.Select((row, i) =>
                new PickItem(i, row.Name, Detail: row.Kept ?? Spaced(row.Pouch)) { Tag = $"×{row.Count}", Muted = row.Kept is not null })]);
            if (picked is null) return;
            var item = bag[picked.Id];
            if (item.Kept is not null)
            {
                await EditorMenu.ShowAsync(host, item.Name, item.Kept, "OK");
                continue;
            }
            if (await AmountAsync(host, item.Name, item.Count) is not { } amount) continue;
            await ReportAsync(host, viewModel, await ItemBankTransfer.DepositAsync(store, Writer(game, viewModel), item.Pouch, item.Id, amount));
        }
    }

    private static async Task MakeAsync(Grid host, IItemBankStore store)
    {
        while (true)
        {
            var families = ItemBankCatalog.Families;
            var game = await PickerMenu.ShowAsync(host, "Make items of", [.. families.Select((f, i) => new PickItem(i, f.Label, Detail: f.Games))]);
            if (game is null) return;
            var items = await Task.Run(() => ItemBankGenerator.Filter(ItemBankCatalog.Items(families[game.Id]), i => i.Recipe.Name, i => i.Pouch, null, null));
            while (await PickerMenu.ShowAsync(host, families[game.Id].Label,
                       [.. items.Select((item, i) => new PickItem(i, item.Recipe.Name, Detail: Spaced(item.Pouch)))]) is { } picked)
            {
                var recipe = items[picked.Id].Recipe;
                var bank = store.Read();
                if (ItemBankGenerator.Refusal(bank, recipe) is { } refusal)
                {
                    await EditorMenu.ShowAsync(host, recipe.Name, refusal, "OK");
                    continue;
                }
                if (await AmountAsync(host, recipe.Name, ItemBankGenerator.Most(bank, recipe)) is not { } amount) continue;
                store.Update(current => ItemBankGenerator.Make(current, recipe, amount));
                await EditorMenu.ShowAsync(host, Title, $"{recipe.Name} ×{amount} made. They wait in the Item Bank.", "OK");
            }
        }
    }

    /// <summary>Asks how many, 1 to <paramref name="most"/>; null cancels. A single one is not asked about.</summary>
    private static async Task<int?> AmountAsync(Grid host, string title, int most)
    {
        if (most <= 1) return most;
        return await StatsPopup.ShowSingleAsync(host, title, most, most, $"1 to {most}") is { } amount && amount > 0 ? amount : null;
    }

    private static async Task ReportAsync(Grid host, BoxBrowserViewModel viewModel, ItemBankMoveResult result)
    {
        AppLog.Info("item-bank", result.Message);
        viewModel.Status = result.Message;
        await EditorMenu.ShowAsync(host, Title, result.Message, "OK");
    }

    private static ISaveEngineSession Open() =>
        IPlatformApplication.Current?.Services.GetService<ISaveSessionService>()?.CurrentSession
        ?? throw new InvalidOperationException("No game is connected.");

    private static TransferService Transfers => IPlatformApplication.Current!.Services.GetRequiredService<TransferService>();

    private static Task<T> ReadAsync<T>(ItemBankGame game, Func<ISaveEngineSession, T> read) =>
        game.Other is { } other ? Task.Run(() => Transfers.ReadAsync(other, read)) : Task.FromResult(read(Open()));

    private static Func<Func<ISaveEngineSession, GenerationOutcome>, Task<TransferStep>> Writer(ItemBankGame game, BoxBrowserViewModel viewModel) =>
        edit => game.Other is not { } other
            ? viewModel.RunMutationStepAsync(edit, Math.Max(0, viewModel.SelectedSlot), refreshSlot: false, action: Action)
            : HardcoreMode.Blocks(Action, out var status)
                ? Task.FromResult(TransferStep.Refused(status))
                : Task.Run(() => Transfers.EditAsync(other, edit));

    /// <summary>"KeyItems" as the pouch pills say it: "Key Items".</summary>
    private static string Spaced(string pouch) =>
        string.Concat(pouch.Select((c, i) => i > 0 && char.IsUpper(c) && !char.IsUpper(pouch[i - 1]) ? $" {c}" : $"{c}"));
}

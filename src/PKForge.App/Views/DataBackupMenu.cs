using PKForge.App.Services;
using PKForge.Domain;
using PKForge.Infrastructure;

namespace PKForge.App.Views;

/// <summary>
/// PKForge's own data as one .zip (<see cref="DataArchive"/>): a backup to keep, or the way to
/// another device. Exporting reads the archive back before sharing it; importing says what it will
/// do, keeps a safety copy of what is here, then adds without overwriting. The Pokédex connection
/// and the 3DS address never leave this device.
/// </summary>
public static class DataBackupMenu
{
    private const string Title = "PKForge's data";
    private const string Export = "Export everything";
    private const string Import = "Import a backup";

    public static async Task ShowAsync(Grid host, Action<string> report, Func<Task> linkEmulator)
    {
        var waiting = AppDataTransfer.ToRelink;
        var relink = $"Folders to link again ({waiting.Count})";
        var options = new List<PadOption>
        {
            new(Export, IconPath: "export", Detail: "To keep, or for another device."),
            new(Import, IconPath: "import", Detail: "Added to what is here."),
        };
        if (waiting.Count > 0) options.Add(new(relink, IconPath: "link"));
        var choice = await PadMenu.ShowAsync(host, Title,
            "The Bank, Item Bank, restore points, presets, save names, gift markers, event receipts, Pokémon History and settings. " +
            "Your games' saves are not in it, nor is the Pokédex connection.", [.. options]);
        if (choice == Export) await ExportAsync(host, report);
        else if (choice == Import) await ImportAsync(host, report);
        else if (choice == relink) await RelinkAsync(host, waiting, linkEmulator);
    }

    private static async Task ExportAsync(Grid host, Action<string> report)
    {
        try
        {
            string path;
            var overlay = LoadingOverlay.Show(host, "Packing…", "Copying PKForge's data, then reading the copy back.");
            try { path = await Task.Run(AppDataTransfer.ExportForSharing); }
            finally { overlay.Close(); }
            AppLog.Info("transfer", "Player exported all PKForge data");
            await Share.Default.RequestAsync(new ShareFileRequest("PKForge data", new ShareFile(path, "application/zip")));
            report($"{Path.GetFileName(path)} is ready.");
        }
        catch (DataArchiveException refused)
        {
            await PadMenu.ShowAsync(host, Export, refused.Message, "OK");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            AppLog.Error("transfer", "Exporting PKForge data failed", error);
            await PadMenu.ShowAsync(host, Export, $"The data could not be packed. {ErrorText.Plain(error)}", "OK");
        }
    }

    private static async Task ImportAsync(Grid host, Action<string> report)
    {
        var pick = await FilePicker.Default.PickAsync(new PickOptions { PickerTitle = "Pick a PKForge data .zip" });
        if (pick is null) return;

        var services = IPlatformApplication.Current!.Services;
        var bank = services.GetRequiredService<IBankService>();
        DataArchiveReader? reader = null;
        Stream? file = null;
        var safe = false;
        try
        {
            (reader, file) = await AppDataTransfer.OpenAsync(pick);
            var archive = reader;
            var preview = await Task.Run(() => DataArchive.Preview(archive, FileSystem.AppDataDirectory, bank, AppDataTransfer.ToRelink));
            if (!await PadMenu.ConfirmAsync(host, "Import this backup?", Describe(preview), "Import")) return;

            DataImportResult result;
            var overlay = LoadingOverlay.Show(host, "Importing…", "Keeping a safety copy first.");
            try
            {
                result = await Task.Run(() =>
                {
                    AppDataTransfer.WriteSafetyArchive();
                    safe = true;
                    var restored = DataArchive.Restore(archive, FileSystem.AppDataDirectory, bank,
                        services.GetRequiredService<ISaveIdentityStore>(), services.GetRequiredService<InjectedGiftHistory>(),
                        BankBoxDecor.Names, BankBoxDecor.Wallpapers, services.GetRequiredService<ItemBankStore>(),
                        services.GetRequiredService<IEventReceiptStore>() as JsonEventReceiptStore);
                    AppDataTransfer.ApplyPreferences(archive.Preferences, restored.BankKeptLayout);
                    AppDataTransfer.SetToRelink(preview.ToRelink);
                    return restored;
                });
            }
            finally { overlay.Close(); }
            AppLog.Info("transfer", $"Player imported PKForge data: {result}");
            report($"{result.BankImported} Pokémon added to the Bank.");
            await PadMenu.ShowAsync(host, "Backup imported",
                $"{result.BankImported} Pokémon added to the Bank, {result.RestorePoints} restore points, {result.ItemPresets} item presets, {result.ItemBankItems} Item Bank items.\n\n"
                + (preview.ToRelink.Count > 0 ? "Link your emulator folders again: Settings › Misc › Back up PKForge's data.\n\n" : "")
                + "Close and reopen PKForge so every setting takes effect.", "OK");
        }
        catch (DataArchiveException refused)
        {
            await PadMenu.ShowAsync(host, Import, refused.Message, "OK");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or InvalidDataException or FormatException or OverflowException)
        {
            AppLog.Error("transfer", "Importing PKForge data failed", error);
            await PadMenu.ShowAsync(host, Import, $"The import stopped. {ErrorText.Plain(error)}\n" + (safe
                ? "What was already added stays; nothing here was overwritten. A safety copy from before the import is in PKForge's storage."
                : "Nothing was changed."), "OK");
        }
        finally
        {
            reader?.Dispose();
            file?.Dispose();
        }
    }

    private static string Describe(DataImportPreview preview)
    {
        var bankLine = $"Bank: {preview.BankNew} Pokémon";
        if (preview.BankDuplicates > 0) bankLine += $", {preview.BankDuplicates} already here skipped";
        if (preview.BankKeepsLayout && preview.BankNew > 0) bankLine += " (in their boxes, with names, locks and groups)";
        return $"Made by PKForge {preview.Manifest.AppVersion} on {preview.Manifest.CreatedUtc.ToLocalTime():d}.\n\n"
            + "Added to what is here (nothing is overwritten):\n"
            + $"• {bankLine}\n"
            + $"• Restore points: {preview.RestorePointsNew}\n"
            + $"• Item Bank items: {preview.ItemBankNew}\n"
            + $"• Item presets: {preview.ItemPresetsNew}\n"
            + $"• Save names and colors: {preview.SaveIdentitiesNew}\n"
            + $"• Received gifts: {preview.GiftsNew} · event receipts: {preview.EventReceiptsNew}\n"
            + $"• Pokémon History: {preview.HistoryNew}\n\n"
            + $"Replaced: {preview.Preferences} settings (modes, trainer profiles, Poképark).\n"
            + (preview.ToRelink.Count > 0 ? $"To link again: {string.Join(", ", preview.ToRelink.Select(r => r.DisplayName))}.\n" : "")
            + "\nA safety copy of what is here is kept first.";
    }

    private static async Task RelinkAsync(Grid host, IReadOnlyList<WatchedRoot> waiting, Func<Task> linkEmulator)
    {
        const string link = "Link an emulator";
        const string forget = "Forget the list";
        var choice = await PadMenu.ShowAsync(host, "Folders to link again",
            "An Android folder permission stays on the device that gave it. Link these again here:\n"
            + string.Join("\n", waiting.Select(r => $"• {r.Kind} · {r.DisplayName}")), link, forget, "Close");
        if (choice == link) await linkEmulator();
        else if (choice == forget) AppDataTransfer.SetToRelink([]);
    }
}

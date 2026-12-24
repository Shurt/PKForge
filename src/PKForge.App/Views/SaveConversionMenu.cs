using PKForge.App.Services;
using PKForge.App.ViewModels;
using PKForge.Domain;
using PKForge.Engine;

namespace PKForge.App.Views;

/// <summary>
/// The open save as another emulator's file (<see cref="SaveContainerConversion"/>): .sav, .srm
/// or .dsv, offered only when converting back gives the very bytes the save has now. The result is
/// always a new file, beside the original or shared; the original is only ever read.
/// </summary>
public static class SaveConversionMenu
{
    private const string Title = "Convert for another emulator";
    private const string Beside = "Save next to the original";
    private const string ShareIt = "Share the file";

    public static async Task ShowAsync(Grid host, BoxBrowserViewModel viewModel)
    {
        var services = IPlatformApplication.Current!.Services;
        if (services.GetRequiredService<ISaveSessionService>().Current is not { } open) return;
        try
        {
            var bytes = await services.GetRequiredService<ISaveFileAccess>().ReadAsync(open.Document.DocumentId);
            var name = open.Document.DisplayName;
            var generation = open.Snapshot.Generation;
            var options = await Task.Run(() => SaveContainerConversion.Options(bytes.Span, name, generation));
            var now = await Task.Run(() => SaveContainerConversion.Detect(bytes.Span, name));
            var choice = await PadMenu.ShowAsync(host, Title, $"{name} is {Describe(now)}. The original is not touched.",
                [.. options.Select(o => new PadOption(Describe(o.Target), IconPath: "file", Detail: o.Result.FileName ?? o.Result.Refusal))]);
            var picked = options.FirstOrDefault(o => Describe(o.Target) == choice);
            if (picked.Result is null) return;
            if (picked.Result is not { FileName: { } fileName, Bytes: { } converted })
            {
                await PadMenu.ShowAsync(host, Title, picked.Result.Refusal ?? "This save cannot be converted.", "OK");
                return;
            }

            var how = await PadMenu.ShowAsync(host, fileName, "A new file. Nothing is overwritten.",
                new PadOption(Beside, IconPath: "sdcard"), new PadOption(ShareIt, IconPath: "export"));
            if (how == Beside)
            {
                var written = await services.GetRequiredService<IFolderFileAccess>().WriteBesideAsync(open.Document.DocumentId, fileName, converted);
                AppLog.Info("convert", $"Converted the open save to {picked.Target}");
                viewModel.Status = $"Written as {written}, next to {name}.";
            }
            else if (how == ShareIt)
            {
                var path = Path.Combine(FileSystem.CacheDirectory, "export", fileName);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllBytesAsync(path, converted);
                await Share.Default.RequestAsync(new ShareFileRequest { Title = fileName, File = new ShareFile(path) });
            }
        }
        catch (NotSupportedException error)
        {
            await PadMenu.ShowAsync(host, Title, $"{ErrorText.Plain(error)} Share the file instead.", "OK");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
        {
            AppLog.Error("convert", "Converting a save failed", error);
            await PadMenu.ShowAsync(host, Title, $"The new file could not be written. {ErrorText.Plain(error)}", "OK");
        }
    }

    private static string Describe(SaveContainer container) => container switch
    {
        SaveContainer.RetroArch => "RetroArch (.srm)",
        SaveContainer.DeSmuME => "DraStic / DeSmuME (.dsv)",
        _ => "a plain save (.sav)",
    };
}

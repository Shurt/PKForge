using PKForge.App.Views;
using PKForge.Engine;

namespace PKForge.App.Services;

/// <summary>
/// The transfer preview's confirm step, shared by every send-to-game call site: the
/// conversion diff, the legality verdict, and the user's call. Sending over an
/// Illegal verdict or a backwards (downgrade) conversion is allowed - the user is the
/// boss - but never silently: every warning is listed and the primary option becomes
/// "Send anyway".
/// </summary>
public static class TransferPreviewPrompt
{
    private const int LinesPerPage = 5;

    /// <summary>
    /// Shows <paramref name="preview"/> and asks whether to send. True when the user
    /// picked the send option (or "Send anyway" over an illegal verdict); false when
    /// they cancelled, backed out, or the transfer cannot happen at all - the failure
    /// is explained on screen first.
    /// </summary>
    public static async Task<bool> ConfirmAsync(
        Grid host, TransferPreviewOutcome preview, string nickname, string targetLabel)
    {
        if (!preview.Success || preview.Preview is null)
        {
            await PadMenu.ShowAsync(host, "Transfer", preview.Message, "OK");
            return false;
        }

        var detail = preview.Preview;
        var lines = detail.Warnings.Select(w => $"Warning · {w}")
            .Concat(detail.Changes.Select(c => $"Change · {c}")).ToArray();
        var pages = Math.Max(1, (lines.Length + LinesPerPage - 1) / LinesPerPage);
        var risky = detail.Legality == TransferLegality.Illegal || detail.Backwards || detail.Warnings.Count > 0;
        var send = risky ? "Send anyway" : "Send";
        var page = 0;
        while (true)
        {
            var title = pages == 1 ? "Transfer preview" : $"Transfer preview · {page + 1}/{pages}";
            var summary = $"{nickname} → {targetLabel}\n{detail.Verdict}";
            if (pages > 1) summary += $"\n{detail.Warnings.Count} warnings · {detail.Changes.Count} changes";
            var message = string.Join('\n', lines.Skip(page * LinesPerPage).Take(LinesPerPage).Prepend(summary));
            var options = new List<string>();
            if (page + 1 < pages) options.Add("Next page");
            if (page > 0) options.Add("Previous page");
            options.Add(send);
            options.Add("Cancel");
            var choice = await PadMenu.ShowAsync(host, title, message, options.ToArray());
            if (choice == "Next page") page++;
            else if (choice == "Previous page") page--;
            else return choice == send;
        }
    }
}

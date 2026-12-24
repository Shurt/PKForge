using PKForge.App.Services;
using PKForge.App.Theme;
using PKForge.App.ViewModels;
using PKForge.Domain;
using PKForge.Engine;

namespace PKForge.App.Views;

/// <summary>
/// The Hall of Fame a game keeps (<see cref="HallOfFameService"/>): every inducted team, the
/// party added as a new one, a team removed, the clear counter. What a generation does not
/// store is not offered. Always readable; the writes are trainer data and Hardcore refuses them.
/// </summary>
public static class HallOfFameEditor
{
    private const string Title = "Hall of Fame";
    private const string AddParty = "Add the party";
    private const string ClearCount = "Times champion…";
    private const string Empty = "Empty the Hall of Fame";
    private const string Remove = "Remove this team";
    private const SaveAction Action = SaveAction.EditTrainer;

    public static async Task ShowAsync(Grid host, ISaveEngineSession session, BoxBrowserViewModel viewModel)
    {
        while (true)
        {
            var info = HallOfFameService.Get(session);
            var blocked = HardcoreMode.Blocks(Action, out var status);
            var summary = info.Teams.Count == 0 ? "No team yet." : $"{info.Teams.Count} of {info.Capabilities.TeamSlots} teams.";
            if (info.ClearCount is { } clears) summary += $" Champion {clears} time{(clears == 1 ? "" : "s")}.";
            if (blocked) summary += Environment.NewLine + status;

            var options = new List<PadOption>();
            if (!blocked)
            {
                if (info.Capabilities.CanRecordParty) options.Add(new(AddParty, IconPath: "create", Accent: UiTokens.Green, Detail: "Today's party, as the game would."));
                if (info.Capabilities.StoresClearCount) options.Add(new(ClearCount, IconPath: "records"));
                if (info.Teams.Count > 0) options.Add(new(Empty, IconPath: "clear"));
            }
            var labels = info.Teams.Select(team => $"{team.Index + 1:00} · {team.Label}").ToArray();
            options.AddRange(info.Teams.Select((team, i) => new PadOption(labels[i],
                Detail: string.Join(", ", team.Members.Select(m => m.SpeciesName)))));
            if (options.Count == 0) options.Add(new("OK"));

            var choice = await EditorMenu.ShowAsync(host, Title, summary, options.ToArray());
            switch (choice)
            {
                case null or "OK": return;
                case AddParty:
                    if (await PadMenu.ConfirmAsync(host, "Add the party?", "The current party enters with today's date.", "Add")
                        && !await WorldEventsMenu.WriteAsync(viewModel, s =>
                        {
                            HallOfFameService.RecordParty(s, DateOnly.FromDateTime(DateTime.Today));
                            return "Party added to the Hall of Fame.";
                        }, Action)) return;
                    continue;
                case ClearCount:
                {
                    var now = info.ClearCount ?? 0;
                    if (await StatsPopup.ShowSingleAsync(host, "Times champion", now, 255) is not { } value || value == now) continue;
                    if (!await WorldEventsMenu.WriteAsync(viewModel, s =>
                        $"Champion {HallOfFameService.SetClearCount(s, value).ClearCount} times.", Action)) return;
                    continue;
                }
                case Empty:
                    if (await PadMenu.ConfirmAsync(host, "Empty the Hall of Fame?", "Restore points can undo it.", "Empty")
                        && !await WorldEventsMenu.WriteAsync(viewModel, s => { HallOfFameService.ClearAll(s); return "Hall of Fame emptied."; }, Action)) return;
                    continue;
            }

            var index = Array.IndexOf(labels, choice);
            if (index < 0) continue;
            var picked = info.Teams[index];
            PadOption[] actions = !blocked && info.Capabilities.CanDeleteTeams ? [new(Remove, IconPath: "clear"), new("Close", IconPath: "close")] : [new("Close", IconPath: "close")];
            if (await EditorMenu.ShowAsync(host, picked.Label, Describe(picked), actions) != Remove) continue;
            if (!await PadMenu.ConfirmAsync(host, $"Remove {picked.Label}?", "Restore points can undo it.", "Remove")) continue;
            if (!await WorldEventsMenu.WriteAsync(viewModel, s => { HallOfFameService.DeleteTeam(s, picked.Index); return $"{picked.Label} removed."; }, Action)) return;
        }
    }

    private static string Describe(HallOfFameTeam team)
    {
        var lines = team.Members.Select(m =>
        {
            var name = string.IsNullOrWhiteSpace(m.Nickname) || m.Nickname.Equals(m.SpeciesName, StringComparison.OrdinalIgnoreCase)
                ? m.SpeciesName : $"{m.Nickname} ({m.SpeciesName})";
            return name + (m.Level is { } level ? $" Lv. {level}" : "") + (m.IsShiny == true ? " ★" : "")
                + (string.IsNullOrWhiteSpace(m.OriginalTrainer) ? "" : $" · OT {m.OriginalTrainer}");
        });
        return string.Join(Environment.NewLine, team.Date is { } date ? lines.Prepend(date.ToString("d")) : lines);
    }
}

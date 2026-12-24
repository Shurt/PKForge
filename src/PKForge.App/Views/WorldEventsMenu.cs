using PKForge.App.Services;
using PKForge.App.Theme;
using PKForge.App.ViewModels;
using PKForge.Domain;
using PKForge.Engine;

namespace PKForge.App.Views;

/// <summary>
/// SAVE DATA → "World &amp; events": every in-game world editor the open game supports, in one
/// list - clocks, roamers, one-time encounters, gadgets (Apricorn Box, Pokéwalker, Entralink),
/// honey trees, key items, and what one game alone keeps (raid dens, Pal Park, the Underground,
/// Zygarde Cells, Festival Plaza, Super Training, the Hall of Fame, treat cases, e-Reader). Only what this game stores is listed.
/// Each editor shows its state in Hardcore mode and refuses writes there.
/// </summary>
public static class WorldEventsMenu
{
    private const string Clock = "Clock repair";
    private const string Roamers = "Roaming legendaries";
    private const string Resets = "Re-arm one-time encounters";
    private const string Entralink = "Entralink & Dream World";
    private const string Apricorns = "Apricorn Box";
    private const string Walker = "Pokéwalker";
    private const string Honey = "Honey trees";
    private const string KeyItems = "Key item events";
    private const string Raids = "Raid dens";
    private const string PalPark = "Pal Park";
    private const string Underground = "The Underground";
    private const string Cells = "Zygarde Cells";
    private const string Plaza = "Festival Plaza";
    private const string Training = "Super Training";
    private const string Fame = "Hall of Fame";
    private const string Treats = "Poffins & Pokéblocks";
    private const string EReader = "e-Reader";

    /// <summary>True when the open game has anything to show here (the SAVE DATA entry is hidden otherwise).</summary>
    public static bool HasAny(ISaveEngineSession session) => Options(session).Length != 0;

    public static async Task ShowAsync(Grid host, ISaveEngineSession session, BoxBrowserViewModel viewModel)
    {
        while (true)
        {
            // A write that failed reopened the save: from then on only its new session counts.
            session = Live(session);
            var options = Options(session);
            if (options.Length == 0) return;
            var note = HardcoreMode.IsOn ? HardcoreMode.StatusFor(SaveAction.EditWorld) : "Every change makes a restore point first.";
            var choice = await PadMenu.ShowAsync(host, "World & events", note, options);
            switch (choice)
            {
                case Clock: await ClockRepairEditor.ShowAsync(host, session, viewModel); break;
                case Roamers: await RoamerEditor.ShowAsync(host, session, viewModel); break;
                case Resets: await EventResetEditor.ShowAsync(host, session, viewModel); break;
                case Entralink: await EntralinkEditor.ShowAsync(host, session, viewModel); break;
                case Apricorns: await HgssGadgetsEditor.ShowApricornsAsync(host, session, viewModel); break;
                case Walker: await HgssGadgetsEditor.ShowPokewalkerAsync(host, session, viewModel); break;
                case Honey: await HoneyTreeEditor.ShowAsync(host, session, viewModel); break;
                case KeyItems: await KeyItemEventsEditor.ShowAsync(host, session, viewModel); break;
                case Raids: await RaidEditor.ShowAsync(host, session, viewModel); break;
                case PalPark: await PalParkEditor.ShowAsync(host, session, viewModel); break;
                case Underground: await SinnohUndergroundEditor.ShowAsync(host, session, viewModel); break;
                case Cells: await ZygardeCellEditor.ShowAsync(host, session, viewModel); break;
                case Plaza: await FestivalPlazaEditor.ShowAsync(host, session, viewModel); break;
                case Training: await SuperTrainingSaveEditor.ShowAsync(host, session, viewModel); break;
                case Fame: await HallOfFameEditor.ShowAsync(host, session, viewModel); break;
                case Treats: await ContestTreatsEditor.ShowAsync(host, session, viewModel); break;
                case EReader: await EReaderEditor.ShowAsync(host, session, viewModel); break;
                default: return;
            }
        }
    }

    private static PadOption[] Options(ISaveEngineSession session)
    {
        var options = new List<PadOption>();
        if (ClockRepairService.IsSupported(session)) options.Add(new(Clock, IconPath: "calendar", Detail: "Berries and daily events frozen? Fix the clock"));
        if (RoamerService.IsSupported(session)) options.Add(new(Roamers, IconPath: "map", Detail: "Species, IVs, PID, shiny - legal rerolls"));
        if (EventResetService.IsSupported(session)) options.Add(new(Resets, IconPath: "restore", Detail: "Bring back legendaries and one-time gifts"));
        if (EntralinkService.IsSupported(session)) options.Add(new(Entralink, IconPath: "game", Detail: "Entree Forest, Pass Powers, Funfest missions"));
        if (ApricornService.IsSupported(session)) options.Add(new(Apricorns, IconPath: "ball", Detail: "Apricorns for Kurt's balls"));
        if (PokewalkerService.IsSupported(session)) options.Add(new(Walker, IconPath: "records", Detail: "Steps, watts and courses"));
        if (HoneyTreeService.IsSupported(session)) options.Add(new(Honey, IconPath: "tree"));
        if (KeyItemEventService.IsSupported(session)) options.Add(new(KeyItems, IconPath: "key"));
        if (RaidService.IsSupported(session)) options.Add(new(Raids, IconPath: "map", Detail: "Light dens, clear them, redo 7-star raids"));
        if (PalParkService.IsSupported(session)) options.Add(new(PalPark, IconPath: "tree", Detail: "The six waiting for the Catching Show, and the transfer lock"));
        if (SinnohUndergroundService.IsSupported(session)) options.Add(new(Underground, IconPath: "underground", Detail: "Goods, traps, treasures, spheres, records"));
        if (ZygardeCellService.IsSupported(session)) options.Add(new(Cells, IconPath: "item", Detail: "Every spot, picked up or not"));
        if (FestivalPlazaService.IsSupported(session)) options.Add(new(Plaza, IconPath: "game", Detail: "Coins, rank, rewards, facilities"));
        if (SuperTrainingService.IsSupported(session)) options.Add(new(Training, IconPath: "stats", Detail: "Bags, regimens, best times"));
        if (HallOfFameService.IsSupported(session)) options.Add(new(Fame, IconPath: "records", Detail: "The teams that beat the League"));
        if (TreatCaseService.GetKind(session) != TreatCaseKind.None) options.Add(new(Treats, IconPath: "item", Detail: "What is in the case"));
        if (EReaderService.IsSupported(session)) options.Add(new(EReader, IconPath: "file", Detail: "The e-Reader berry and trainer"));
        return options.ToArray();
    }

    /// <summary>The one write path for the world editors: Hardcore guard, restore point and
    /// verified write through <see cref="BoxBrowserViewModel.RunMutationAsync"/>. The edit returns
    /// the confirmation line; an exception becomes a refused write with its message.</summary>
    internal static Task<bool> WriteAsync(BoxBrowserViewModel viewModel, Func<ISaveEngineSession, string> edit,
        SaveAction action = SaveAction.EditWorld) =>
        viewModel.RunMutationAsync(s =>
        {
            try
            {
                return new GenerationOutcome(true, edit(s));
            }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException)
            {
                return new GenerationOutcome(false, ex.Message);
            }
        }, Math.Max(0, viewModel.SelectedSlot), refreshSlot: false, action: action);

    /// <summary>The open save's session as it is now: a refused or failed write reopens the save
    /// from its last written bytes, and what an editor held before then is out of date.</summary>
    internal static ISaveEngineSession Live(ISaveEngineSession held) =>
        IPlatformApplication.Current?.Services.GetService<ISaveSessionService>()?.CurrentSession ?? held;

    /// <summary>State-only view for Hardcore mode: shows <paramref name="detail"/> and the block reason.</summary>
    internal static async Task<bool> BlockedAsync(Grid host, string title, string detail, SaveAction action = SaveAction.EditWorld)
    {
        if (!HardcoreMode.Blocks(action, out var status)) return false;
        await EditorMenu.ShowAsync(host, title, detail + Environment.NewLine + status, "OK");
        return true;
    }

    internal static Color? Good(bool on) => on ? UiTokens.Green : null;
}

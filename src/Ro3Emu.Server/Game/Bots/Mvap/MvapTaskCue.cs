using System.Globalization;
using Rap.Mvap;
using Romsg;
using Ro3Emu.Server.Game.Bots;
using static Ro3Emu.Server.Game.TaskService;

namespace Ro3Emu.Server.Game;

internal static class MvapTaskCue
{
    internal static bool Active(TaskService service, TaskDomainService domains, GameSession session, Cue cue)
    {
        if (cue == Cue.Landmark) return false;
        bool root = cue == Cue.StarterArea;
        long task = root ? MvapOptions.RootTask : MvapOptions.PlotTask;
        int region = root ? MvapOptions.RootRegion : MvapOptions.PlotRegion;
        if (session.Tasks is not { } tasks || tasks.CompleteTaskNum.GetValueOrDefault(task) != 0 ||
            !tasks.Infos.TryGetValue(task, out var info) || info.Status != TaskState.Running || info.CompleteNum.Count != 1 ||
            info.CompleteNum[0] != 0 || !service.Defs().TryGetValue(task, out var def) || def.Targets.Length != 1)
            return false;
        bool target = root
            ? def.Targets[0] is [TArea, MvapOptions.SouthGate, MvapOptions.RootRegion] && def.Award == 31101 && def.Exp == 0
            : def.Targets[0] is [TPlot, MvapOptions.Plot] && def.Award == 31102 && def.Exp == 6 &&
                tasks.CompleteTaskNum.GetValueOrDefault(MvapOptions.RootTask) == 1 && domains.MvapPlotPinned();
        return target && def.Track.Any(t => t.Length == 4 && t[0] == "142" && t[1] == "10111" &&
            t[2] == region.ToString(CultureInfo.InvariantCulture) && t[3] == "-1");
    }
}

public sealed partial class TaskDomainService
{
    internal bool MvapPlotPinned() =>
        PlotRegions().TryGetValue(MvapOptions.Plot, out var region) &&
        region == (MvapOptions.SouthGate, MvapOptions.PlotRegion) && PlotRegionFallbackDelay >= TimeSpan.FromSeconds(60);

    internal void ScanMvapPlot(GameSession session)
    {
        if (!OperatingSystem.IsLinux()) return;
        var actor = session.Mvap!;
        actor.ScanPlot(session, PlotRegionFallbackDelay, () => _loop.PostOwned(session,
            async () =>
            {
                try
                {
                    await tasks.ProgressAsync(session, TPlot, t => t is [TPlot, MvapOptions.Plot] ? 1 : 0,
                        d => d.Id == MvapOptions.PlotTask, guard: () => OperatingSystem.IsLinux() && actor.EnterQuest(session, Cue.PlotRegion));
                }
                finally { if (OperatingSystem.IsLinux()) await actor.PlotDoneAsync(); }
            },
            "mvap quest plot dwell", () => { if (OperatingSystem.IsLinux()) _loop.Post(actor.PlotDoneAsync); }));
    }
}

using Ro3Emu.Server.Diagnostics;

namespace Ro3Emu.Server.Game.Bots;

internal sealed record MvapTimings(HistogramSnapshot ProjectionAndGuards, HistogramSnapshot Policy,
    HistogramSnapshot Navigation, HistogramSnapshot Checkpoint);

internal sealed class MvapMeasurements
{
    internal readonly FixedHistogram ProjectionAndGuards = new();
    internal readonly FixedHistogram Policy = new();
    internal readonly FixedHistogram Navigation = new();
    internal readonly FixedHistogram Checkpoint = new();

    internal MvapTimings Read() => new(ProjectionAndGuards.Snapshot(), Policy.Snapshot(),
        Navigation.Snapshot(), Checkpoint.Snapshot());
}

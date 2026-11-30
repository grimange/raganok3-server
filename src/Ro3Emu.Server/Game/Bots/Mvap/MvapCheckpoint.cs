using System.Diagnostics;
using System.Runtime.Versioning;
using Rap.Mvap;

namespace Ro3Emu.Server.Game.Bots;

/// <summary>One loop-owned checkpoint lane for the bound role. Critical writes carry only the durable memory.</summary>
[SupportedOSPlatform("linux")]
internal sealed class MvapCheckpoint(RoleJournal journal, RoleState loaded, TimeProvider clock, MvapMeasurements measurements)
{
    internal static readonly TimeSpan ExperienceInterval = TimeSpan.FromSeconds(5);
    private RoleState _durable = loaded;
    private long _lastElective = clock.GetTimestamp();

    internal RoleState State { get; private set; } = loaded;
    internal bool Due => State.Memory != _durable.Memory && clock.GetElapsedTime(_lastElective) >= ExperienceInterval;

    internal async Task ValidateDurableAsync(CancellationToken stop)
    {
        var saved = await journal.LoadAsync(stop);
        if (saved.Generation != _durable.Generation || saved.Pending != _durable.Pending ||
            !saved.Memory.SequenceEqual(_durable.Memory) || !saved.Results.SequenceEqual(_durable.Results))
            throw new IOException("The enrolled role checkpoint changed outside its controller.");
    }

    internal void Remember(Experience experience, DateTimeOffset now) => State = State.Record(experience, now);

    internal async Task SaveCriticalAsync(RoleState proposed, CancellationToken stop)
    {
        _durable = await SaveAsync(proposed with { Memory = _durable.Memory }, stop);
        State = _durable with { Memory = State.Memory };
    }

    internal async Task FlushAsync(bool detaching = false)
    {
        if (State.Memory == _durable.Memory || (!detaching && !Due)) return;
        State = await SaveAsync(State, CancellationToken.None);
        _durable = State;
        _lastElective = clock.GetTimestamp();
    }

    private async Task<RoleState> SaveAsync(RoleState proposed, CancellationToken stop)
    {
        long start = Stopwatch.GetTimestamp();
        try { return await journal.SaveAsync(proposed, stop); }
        finally { measurements.Checkpoint.RecordSince(start); }
    }
}

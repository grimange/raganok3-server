using Romsg;
using Ro3Emu.Server.Content;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

internal sealed class CrfDungeonRun(CrfDungeonDefinition definition, InstanceService.Room room,
    InstanceService.Member member, DateTimeOffset deadline, TimeProvider clock)
{
    internal CrfDungeonDefinition Definition { get; } = definition;
    internal InstanceService.Room Room { get; } = room;
    internal RuntimeMapKey Map { get; } = RuntimeMapKey.Private(room.SceneEntry, room.Id);
    internal InstanceService.Member Member { get; } = member;
    internal List<MonsterUnit> Wave { get; } = [];
    internal int WaveIndex { get; set; }
    internal bool WaveReady { get; set; }
    internal bool Entering { get; set; }
    internal bool Preparing { get; set; }
    internal bool Closing { get; set; }
    internal bool ClearCommitted { get; set; }
    internal bool Returning { get; set; }
    internal bool Expired => clock.GetUtcNow() >= deadline;
    internal bool IsLive => !Closing && !ClearCommitted && !Room.Closed && !Expired
        && IsMember(Member.Session) && !Member.Session.Dead;

    internal bool IsMember(GameSession session) => ReferenceEquals(session, Member.Session)
        && session.RuntimeMap == Map && ReferenceEquals(session.Role, Member.Role)
        && ReferenceEquals(session.Attachment, Member.Lease) && Member.Lease?.Cancelled != true;
}

/// <summary>CRF solo room lifecycle. Room destruction and the admitted clear transaction use different owners.</summary>
internal sealed partial class CrfDungeonService(InstanceService instances, CharacterService character, GameCalendar calendar, GameLoop loop)
    : IGameTicker
{
    // Bound independent solo rooms including admissions waiting for a writer or scene handoff.
    private const int RoomLimit = 16;
    private const int DungeonSceneReason = 3;
    private readonly Dictionary<long, CrfDungeonRun> _runs = [];
    private int _admitting;

    internal bool CanEnter(GameSession session) => session.InstanceId == 0 && !session.SceneLoading
        && session.Handoff == null && session.WorldState.QueueScene == 0 && !session.Dead && _runs.Count + _admitting < RoomLimit;

    internal async Task<bool> EnterAsync(GameSession session, CrfDungeonDefinition definition, Func<bool> authorized)
    {
        if (!CanEnter(session) || !authorized()) return false;
        var deadline = calendar.Clock.GetUtcNow().AddSeconds(definition.DurationSeconds);
        bool Current() => authorized() && calendar.Clock.GetUtcNow() < deadline
            && session.WorldState.QueueScene == 0 && !session.Dead;

        InstanceService.Room? room;
        _admitting++;
        try { room = await instances.CreateCrfAsync(definition.Scene, session, Current); }
        finally { _admitting--; }
        if (room == null) return false;

        var run = new CrfDungeonRun(definition, room, room.Members.Single(), deadline, calendar.Clock);
        run.Entering = true;
        _runs.Add(room.Id, run);
        try { return await instances.EnterAsync(room, session, DungeonSceneReason); }
        finally { run.Entering = false; }
    }

    public void Tick(GameTime time)
    {
        if (_runs.Count == 0) return;
        foreach (var run in _runs.Values.ToArray())
        {
            if (run.Room.Closed) { _runs.Remove(run.Room.Id); continue; }

            var session = run.Member.Session;
            if (run.Expired || !run.Entering && !run.IsLive) Close(run);
            if (run.Entering || !run.IsMember(session) || session.SceneLoading || session.Handoff != null) continue;
            if (run.Closing)
            {
                if (run.Returning || session.WorldState.QueueScene != 0 || session.TransportLost) continue;
                run.Returning = true;
                loop.TrackRuntimeDetached("CRF dungeon return", () => ReturnAsync(run));
            }
            else if (!run.Preparing && (!run.WaveReady || FirstWaveDefeated(run)))
            {
                run.Preparing = true;
                loop.TrackRuntimeDetached("CRF dungeon wave", () => PrepareWaveAsync(run));
            }
        }
    }

    private static bool FirstWaveDefeated(CrfDungeonRun run) => run.WaveIndex == 0 && run.Wave.All(actor => actor.Dead && actor.DeathDurable);

    private async Task PrepareWaveAsync(CrfDungeonRun run)
    {
        try
        {
            if (!run.IsLive) return;
            if (run.WaveReady)
            {
                run.WaveReady = false;
                await instances.ClearMonstersAsync(run.Room);
                if (!run.IsLive) return;
                run.Wave.Clear();
                run.WaveIndex++;
            }
            var wave = run.Definition.Waves[run.WaveIndex];
            foreach (var point in wave.Points)
            {
                if (!run.IsLive) return;
                if (await instances.SpawnCrfAsync(run, wave.MonsterTemplateId, point) is not { } actor)
                {
                    Close(run);
                    return;
                }
                run.Wave.Add(actor);
            }
            run.WaveReady = run.IsLive;
        }
        catch { Close(run); throw; }
        finally { run.Preparing = false; }
    }

    internal async Task LeaveRequestAsync(GameSession session, uint id, ReadOnlyMemory<byte> body)
    {
        var run = _runs.GetValueOrDefault(session.InstanceId);
        bool valid = run != null && run.IsMember(session) && !session.SceneLoading && session.Handoff == null;
        if (valid && run != null) Close(run);
        await session.SendGameAsync(DungeonService.Leave, new LeaveDungeonRsp { Result = valid ? 0 : ErrorCodes.SceneMissing });
    }

    internal void OnPlayerDefeated(GameSession session)
    {
        if (_runs.TryGetValue(session.InstanceId, out var run) && run.IsMember(session))
            Close(run);
    }

    private void Close(CrfDungeonRun run)
    {
        if (run.Closing) return;
        run.Closing = true; // combat closes before any actor, scene or economic await
        loop.TrackRuntimeDetached("CRF dungeon clear actors", async () =>
        {
            await Task.Yield(); // leave the closing transition before starting room removal
            await instances.ClearMonstersAsync(run.Room);
        });
    }

    private async Task ReturnAsync(CrfDungeonRun run)
    {
        try { await instances.LeaveAsync(run.Member.Session, recoverDeadOnReturn: true); }
        finally { run.Returning = false; }
    }
}

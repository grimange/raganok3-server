using Romsg;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Content;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

internal sealed class CrfDungeonParticipant(InstanceService.Member member)
{
    internal InstanceService.Member Member { get; } = member;
    internal GameSession Session => Member.Session;
    internal bool Departed { get; set; }
    internal bool Returning { get; set; }
}

internal sealed class CrfDungeonRun(CrfDungeonDefinition definition, InstanceService.Room room,
    DateTimeOffset started, TimeProvider clock)
{
    internal CrfDungeonDefinition Definition { get; } = definition;
    internal InstanceService.Room Room { get; } = room;
    internal RuntimeMapKey Map { get; } = RuntimeMapKey.Private(room.SceneEntry, room.Id);
    internal CrfDungeonParticipant[] Participants { get; } = [.. room.Members.Select(m => new CrfDungeonParticipant(m))];
    internal InstanceService.Member Member => Participants[0].Member;
    internal List<MonsterUnit> Wave { get; } = [];
    internal int WaveIndex { get; set; }
    internal bool WaveReady { get; set; }
    internal bool Entering { get; set; }
    internal bool Preparing { get; set; }
    internal bool Closing { get; set; }
    internal bool ClearCommitted { get; set; }
    internal bool Expired => clock.GetUtcNow() >= started.AddSeconds(Definition.DurationSeconds);
    internal long ElapsedMs => Math.Max(0, (clock.GetUtcNow() - started).Ticks / TimeSpan.TicksPerMillisecond);
    internal bool IsLive => !Closing && !ClearCommitted && !Room.Closed && !Expired
        && Participants.Any(p => !p.Departed && IsPresent(p) && !p.Session.Dead);

    internal CrfDungeonParticipant? Participant(GameSession session) =>
        Array.Find(Participants, p => ReferenceEquals(session, p.Session));

    internal bool IsMember(GameSession session) => Participant(session) is { Departed: false } p && IsPresent(p);

    internal bool IsPresent(CrfDungeonParticipant p) => p.Session.RuntimeMap == Map && !p.Session.TransportLost
        && ReferenceEquals(p.Session.Role, p.Member.Role) && ReferenceEquals(p.Session.Attachment, p.Member.Lease)
        && p.Member.Lease?.Cancelled != true && ReferenceEquals(Room.MemberFor(p.Session), p.Member);
}

/// <summary>CRF private room lifecycle. Room destruction and the admitted clear transaction use different owners.</summary>
internal sealed partial class CrfDungeonService(InstanceService instances, CharacterService character, GameCalendar calendar, GameLoop loop,
    DungeonObligationStore obligations, ILogger<CrfDungeonService> log)
    : IGameTicker
{
    // Bound independent rooms including admissions waiting for a writer or scene handoff.
    private const int RoomLimit = 16;
    private const int DungeonSceneReason = 3;
    private readonly Dictionary<long, CrfDungeonRun> _runs = [];
    private int _admitting;

    internal bool CanEnter(GameSession session) => session.InstanceId == 0 && !session.SceneLoading
        && session.Handoff == null && session.WorldState.QueueScene == 0 && !session.Dead && _runs.Count + _admitting < RoomLimit;

    internal async Task<bool> EnterAsync(GameSession[] participants, CrfDungeonDefinition definition, Func<bool> authorized)
    {
        if (participants.Length != definition.PartySize || !participants.All(CanEnter) || !authorized()) return false;
        var started = calendar.Clock.GetUtcNow();
        bool Current() => authorized() && calendar.Clock.GetUtcNow() < started.AddSeconds(definition.DurationSeconds)
            && participants.All(s => s.WorldState.QueueScene == 0 && !s.Dead);

        InstanceService.Room? room;
        _admitting++;
        try { room = await instances.CreateCrfAsync(definition.Scene, participants, Current); }
        finally { _admitting--; }
        if (room == null) return false;

        var run = new CrfDungeonRun(definition, room, started, calendar.Clock) { Entering = true };
        _runs.Add(room.Id, run);
        return await EnterMembersAsync(run);
    }

    private async Task<bool> EnterMembersAsync(CrfDungeonRun run)
    {
        bool entered = false;
        try
        {
            foreach (var p in run.Participants)
            {
                if (run.Expired) return false;
                if (!p.Departed && await instances.EnterAsync(run.Room, p.Session, DungeonSceneReason)) continue;
                if (!p.Departed) return false;
                await instances.AbandonAsync(run.Room, p.Session);
            }
            return entered = run.Participants.Any(p => !p.Departed);
        }
        finally
        {
            run.Entering = false;
            if (!entered)
            {
                Close(run);
                foreach (var p in run.Participants)
                    if (!run.IsPresent(p)) await instances.AbandonAsync(run.Room, p.Session);
            }
        }
    }

    public void Tick(GameTime time)
    {
        if (_runs.Count == 0) return;
        foreach (var run in _runs.Values.ToArray())
        {
            if (run.Room.Closed) { _runs.Remove(run.Room.Id); continue; }

            if (run.Entering) continue;
            if (!run.IsLive) Close(run);
            foreach (var p in run.Participants)
            {
                if (!run.IsPresent(p)) p.Departed = true;
                if (run.Closing || p.Departed) ScheduleReturn(run, p);
            }
            if (!run.Closing && !run.Preparing && (!run.WaveReady || FirstWaveDefeated(run))
                && run.Participants.All(p => p.Departed || !p.Session.SceneLoading && p.Session.Handoff == null))
            {
                run.Preparing = true;
                loop.TrackRuntimeDetached("CRF dungeon wave", () => PrepareWaveAsync(run));
            }
        }
    }

    private static bool FirstWaveDefeated(CrfDungeonRun run) => run.WaveIndex < run.Definition.Waves.Length - 1 && run.Wave.All(actor => actor.Dead && actor.DeathDurable);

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
        bool valid = run?.Participant(session) is { Departed: false } participant && run.IsPresent(participant)
            && !session.SceneLoading && session.Handoff == null;
        if (valid && run?.Participant(session) is { } leaving)
        {
            if (run.Definition.PartySize == 1) Close(run);
            else Depart(run, leaving);
        }
        await session.SendGameAsync(DungeonService.Leave, new LeaveDungeonRsp { Result = valid ? 0 : ErrorCodes.SceneMissing });
    }

    internal void OnPlayerDefeated(GameSession session)
    {
        if (_runs.TryGetValue(session.InstanceId, out var run) && run.IsMember(session) && !run.IsLive)
            Close(run);
    }

    internal bool RequiresFreshLogin(GameSession session) => FindCooperativeSeat(session) != null;

    internal void OnRoleHandover(GameSession session)
    {
        var run = FindCooperativeSeat(session);
        if (run?.Participant(session) is { } participant) Depart(run, participant);
    }

    private CrfDungeonRun? FindCooperativeSeat(GameSession session)
    {
        // A frozen member can still be on the public map while the party's scene handoffs are in progress.
        var run = session.InstanceId == 0
            ? _runs.Values.FirstOrDefault(r => r.Entering && r.Room.MemberFor(session) != null)
            : _runs.GetValueOrDefault(session.InstanceId);
        return run is { Definition.PartySize: > 1 } && run.Room.MemberFor(session) is { } member
            && ReferenceEquals(session.Role, member.Role) && ReferenceEquals(session.Attachment, member.Lease) ? run : null;
    }

    private void Depart(CrfDungeonRun run, CrfDungeonParticipant participant)
    {
        participant.Departed = true;
        if (!run.Entering && !run.IsLive) Close(run);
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

    private void ScheduleReturn(CrfDungeonRun run, CrfDungeonParticipant participant)
    {
        var session = participant.Session;
        if (participant.Returning || !run.IsPresent(participant) || session.SceneLoading
            || session.Handoff != null || session.WorldState.QueueScene != 0) return;
        participant.Returning = true;
        loop.TrackRuntimeDetached("CRF dungeon return", () => ReturnAsync(participant));
    }

    private async Task ReturnAsync(CrfDungeonParticipant participant)
    {
        try { await instances.LeaveAsync(participant.Session, recoverDeadOnReturn: true); }
        finally { participant.Returning = false; }
    }
}

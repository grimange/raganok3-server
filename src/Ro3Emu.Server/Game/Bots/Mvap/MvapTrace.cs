using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Rap.Mvap;

namespace Ro3Emu.Server.Game.Bots;

internal sealed record MvapDecision(Opportunity Opportunity, Place Position, bool Eligible, bool Moving,
    bool Dwelling, bool StoryComplete, Commitment? Commitment, IntentKind? IntentKind, long? Handle,
    Goal? Deferred, double? Advantage, Reason? StepReason);

internal sealed record MvapEvent(long Sequence, DateTimeOffset At, string Kind, string Reason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] MvapDecision? Decision,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] QuestResult? Result,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Experience? Memory,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? Intent,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] double ElapsedMs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Belief? Belief = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Score? Score = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Opportunity = null);

internal sealed record MvapStatus(
    string Epoch, string State, long Role, bool ReceiverEligible, bool ViewerShowsActor, string Scene,
    long Attachment, long First, long Latest, long Dropped, int MemoryCount, bool Pending, DateTimeOffset Updated,
    ImmutableArray<Experience> Memory, ImmutableArray<QuestResult> RecoverableResults);

internal sealed record MvapSnapshot(MvapStatus Status, ImmutableArray<MvapEvent> Events);

internal sealed class MvapTrace
{
    private const int Limit = 256;
    private const int MaterialReserve = 32;
    private readonly string _epoch = Guid.NewGuid().ToString("N");
    private readonly Queue<MvapEvent> _events = new(Limit);
    private MvapSnapshot? _published;
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(15);
    private long _sequence, _dropped;

    internal MvapSnapshot? Read() => Volatile.Read(ref _published);

    internal void Add(DateTimeOffset now, string kind, string reason, Observation? observation = null, Choice? choice = null,
        QuestResult? result = null, Experience? memory = null, Guid? intent = null, double elapsedMs = 0)
    {
        if (observation is not { } frame || choice is not { } selected)
        {
            Append(new(++_sequence, now, kind, reason, null, result, memory, intent, elapsedMs));
            return;
        }
        if (selected.Intent is null && _events.Count + frame.Beliefs.Length >= Limit - MaterialReserve)
        {
            _sequence++;
            _dropped++;
            return;
        }
        var summary = new MvapDecision(frame.Key, frame.Position, frame.Eligible, frame.Moving, frame.Dwelling,
            frame.StoryComplete, selected.Commitment, selected.Intent?.Kind, selected.Intent?.Handle,
            selected.Deferred, selected.SwitchAdvantage, selected.StepReason);
        Append(new(++_sequence, now, kind, reason, summary, result, memory, intent, elapsedMs));
        foreach (var belief in frame.Beliefs)
            Append(new(++_sequence, now, "belief", belief.Cue.ToString(), null, null, null, null, 0,
                belief, selected.Scores.FirstOrDefault(score => score.Handle == belief.Handle), frame.Key.Sequence));
    }

    private void Append(MvapEvent item)
    {
        if (_events.Count == Limit)
        {
            _events.Dequeue();
            _dropped++;
        }
        _events.Enqueue(item);
    }

    internal void Publish(DateTimeOffset now, string state, long role, bool receiver, bool shows, long attachment, RoleState? memory)
    {
        while (_events.TryPeek(out var old) && now - old.At > Retention)
        {
            _events.Dequeue();
            _dropped++;
        }
        var status = new MvapStatus(_epoch, state, role, receiver, shows, "South Gate", attachment,
            _events.TryPeek(out var first) ? first.Sequence : _sequence + 1, _sequence, _dropped,
            memory?.Memory.Length ?? 0, memory?.Pending != null, now, memory?.Memory ?? [], memory?.Results ?? []);
        Volatile.Write(ref _published, new(status, [.. _events]));
    }
}

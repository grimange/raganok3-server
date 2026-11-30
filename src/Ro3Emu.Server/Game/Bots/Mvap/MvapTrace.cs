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
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Opportunity = null,
    bool Material = false);

internal sealed record MvapStatus(
    string Epoch, string State, long Role, bool ReceiverEligible, bool ViewerShowsActor, string Scene,
    long Attachment, long First, long Latest, long Dropped, long MaterialDropped, long CoalescedDecisions, int MemoryCount, bool Pending, DateTimeOffset Updated,
    ImmutableArray<Experience> Memory, ImmutableArray<QuestResult> RecoverableResults,
    MvapOperatorAudit OperatorAudit, MvapTimings Timings);

internal sealed record MvapSnapshot(MvapStatus Status, ImmutableArray<MvapEvent> Events);

internal sealed class MvapTrace
{
    private const int Limit = 256;
    private const int MaterialReserve = 32;
    private readonly string _epoch = Guid.NewGuid().ToString("N");
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RoutineDecisionInterval = TimeSpan.FromSeconds(5);
    private readonly Queue<MvapEvent[]> _material = new();
    private readonly Queue<MvapEvent[]> _elective = new();
    private MvapSnapshot? _published;
    private int _materialCount, _electiveCount;
    private long _sequence, _dropped, _materialDropped, _coalesced, _materialOpportunity;
    private DecisionKey? _lastDecision;
    private DateTimeOffset _nextRoutineDecision;

    internal MvapSnapshot? Read() => Volatile.Read(ref _published);

    internal void Add(DateTimeOffset now, string kind, string reason, QuestResult? result = null,
        Experience? memory = null, Guid? intent = null, double elapsedMs = 0,
        long? opportunity = null, bool? material = null)
    {
        bool significant = material ?? (opportunity is { } key
            ? key == _materialOpportunity
            : kind is "lifecycle" or "settlement" or "recovery" or "memory" or "action" or "refusal");
        Append([new(++_sequence, now, kind, reason, null, result, memory, intent, elapsedMs,
            Opportunity: opportunity, Material: significant)], significant);
    }

    internal void AddDecision(DateTimeOffset now, Observation frame, Choice selected, double elapsedMs = 0)
    {
        var decision = new DecisionKey(frame.Key.Attachment, Target(selected.Commitment), selected.Intent?.Kind,
            selected.Intent is null ? selected.StepReason ?? selected.Reason : null);
        bool retain = decision != _lastDecision;
        _lastDecision = decision;
        _materialOpportunity = retain ? frame.Key.Sequence : 0;
        if (!retain && now < _nextRoutineDecision)
        {
            _coalesced++;
            return;
        }
        _nextRoutineDecision = now + RoutineDecisionInterval;
        var summary = new MvapDecision(frame.Key, frame.Position, frame.Eligible, frame.Moving, frame.Dwelling,
            frame.StoryComplete, selected.Commitment, selected.Intent?.Kind, selected.Intent?.Handle,
            selected.Deferred, selected.SwitchAdvantage, selected.StepReason);
        int length = 1 + frame.Beliefs.Length;
        if (length > 8)
        {
            _sequence += length;
            Lost(length, retain);
            return;
        }
        var parts = new MvapEvent[length];
        parts[0] = new(++_sequence, now, "decision", selected.Reason.ToString(), summary, null, null, null, elapsedMs,
            Opportunity: frame.Key.Sequence, Material: retain);
        for (int i = 0; i < frame.Beliefs.Length; i++)
        {
            var belief = frame.Beliefs[i];
            parts[i + 1] = new(++_sequence, now, "belief", belief.Cue.ToString(), null, null, null, null, 0,
                belief, selected.Scores.FirstOrDefault(score => score.Handle == belief.Handle), frame.Key.Sequence, retain);
        }
        Append(parts, retain);
    }

    private static (Goal Goal, Cue Cue, int Subject, int Approach)? Target(Commitment? commitment) =>
        commitment is { } value ? (value.Goal, value.Cue, value.Subject, value.Approach) : null;

    private void Append(MvapEvent[] parts, bool material)
    {
        Expire(parts[0].At);
        if (parts.Length > (material ? Limit : Limit - MaterialReserve))
        {
            Lost(parts.Length, material);
            return;
        }
        if (material)
        {
            while (_electiveCount + _materialCount + parts.Length > Limit)
                Drop(_electiveCount == 0);
            _material.Enqueue(parts);
            _materialCount += parts.Length;
        }
        else
        {
            int capacity = Math.Min(Limit - MaterialReserve, Limit - _materialCount);
            if (parts.Length > capacity)
            {
                Lost(parts.Length, false);
                return;
            }
            while (_electiveCount + parts.Length > capacity) Drop(false);
            _elective.Enqueue(parts);
            _electiveCount += parts.Length;
        }
    }

    private void Expire(DateTimeOffset now)
    {
        while (_material.TryPeek(out var oldMaterial) && now - oldMaterial[0].At > Retention) Drop(true);
        while (_elective.TryPeek(out var oldElective) && now - oldElective[0].At > Retention) Drop(false);
    }

    private void Drop(bool material)
    {
        int count = (material ? _material : _elective).Dequeue().Length;
        if (material) _materialCount -= count;
        else _electiveCount -= count;
        Lost(count, material);
    }

    private void Lost(int count, bool material)
    {
        _dropped += count;
        if (material) _materialDropped += count;
    }

    internal void Publish(DateTimeOffset now, string state, long role, bool receiver, bool shows, long attachment,
        RoleState? memory, MvapOperatorAudit operatorAudit, MvapTimings timings)
    {
        Expire(now);
        var events = ImmutableArray.CreateBuilder<MvapEvent>(_materialCount + _electiveCount);
        var material = _material.GetEnumerator();
        var elective = _elective.GetEnumerator();
        bool moreMaterial = material.MoveNext(), moreElective = elective.MoveNext();
        while (moreMaterial || moreElective)
        {
            if (moreMaterial && (!moreElective || material.Current[0].Sequence < elective.Current[0].Sequence))
            {
                events.AddRange(material.Current);
                moreMaterial = material.MoveNext();
            }
            else
            {
                events.AddRange(elective.Current);
                moreElective = elective.MoveNext();
            }
        }
        var status = new MvapStatus(_epoch, state, role, receiver, shows, "South Gate", attachment,
            events.Count > 0 ? events[0].Sequence : _sequence + 1, _sequence, _dropped, _materialDropped, _coalesced,
            memory?.Memory.Length ?? 0, memory?.Pending != null, now, memory?.Memory ?? [], memory?.Results ?? [],
            operatorAudit, timings);
        Volatile.Write(ref _published, new(status, events.MoveToImmutable()));
    }

    private sealed record DecisionKey(Guid Attachment, (Goal, Cue, int, int)? Target, IntentKind? Intent, Reason? Hold);
}

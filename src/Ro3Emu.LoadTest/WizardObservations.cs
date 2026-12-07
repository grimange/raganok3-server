using System.Diagnostics;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server.Game;

namespace Ro3Emu.LoadTest;

/// <summary>Correlates the caster's own timeline and hit notifications by skill and cast session.
/// Hit targets and death flags describe the wire event, independent of rewards or settlement.</summary>
internal sealed class WizardObservations
{
    private const int RetainedCasts = 64;
    private readonly object _gate = new();
    private readonly Dictionary<(long Session, int Skill), long> _castStarts = [];
    private readonly Queue<(long Session, int Skill)> _order = new();
    private readonly FixedLatency _chant = new(), _action = new(), _firstHit = new();
    private long _hitPackets, _targets, _deathFlags;
    private int _maxTargets;

    public void Observe(BotEvent message, long roleId, int skill)
    {
        long now = Stopwatch.GetTimestamp();
        if (message.IsGame(CombatService.UseInSkill) || message.IsGame(CombatService.UseInSkillHigh))
        {
            var info = UseInSkillInfo.Parser.ParseFrom(message.Body);
            if (info.SrcID != roleId || info.SkillID != skill || info.SessionId == 0) return;
            lock (_gate)
            {
                var key = (info.SessionId, info.SkillID);
                if (!_castStarts.TryAdd(key, now)) return;
                _order.Enqueue(key);
                if (_order.Count > RetainedCasts) _castStarts.Remove(_order.Dequeue());
                _chant.Add(info.ChantMs);
                _action.Add(info.SkillMs);
            }
        }
        else if (message.IsGame(CombatService.SkillHit))
        {
            var info = SkillHitInfo.Parser.ParseFrom(message.Body);
            if (info.SkillId != skill) return;
            lock (_gate)
            {
                var key = (info.SessionId, info.SkillId);
                if (!_castStarts.TryGetValue(key, out long start)) return;
                if (start != 0)
                {
                    _firstHit.Add(Stopwatch.GetElapsedTime(start, now).TotalMilliseconds);
                    _castStarts[key] = 0;
                }
                _hitPackets++;
                _targets += info.Dsts.Count;
                _deathFlags += info.Dsts.Count(x => x.IsDead);
                _maxTargets = Math.Max(_maxTargets, info.Dsts.Count);
            }
        }
    }

    public WizardSample Snapshot()
    {
        lock (_gate)
            return new(_chant.Snapshot(), _action.Snapshot(), _firstHit.Snapshot(), _hitPackets, _targets, _deathFlags, _maxTargets);
    }
}

public sealed record WizardSample(LatencySummary ChantMs, LatencySummary ActionMs, LatencySummary TimelineToFirstHitMs,
    long HitPackets, long TargetEntries, long DeathFlags, int MaxTargetsPerHit);

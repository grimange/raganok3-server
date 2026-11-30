#if MVAP
using System.Text.Json;
using Rap.Mvap;
using Ro3Emu.Server.Game.Bots;

namespace Ro3Emu.Tests;

public sealed class MvapRetentionTests
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private static readonly DateTimeOffset Start = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void WalkingPressurePreservesCausalGroupsAndReportsRealLoss()
    {
        if (!OperatingSystem.IsLinux()) return;
        var trace = new MvapTrace();
        var source = new QuestSource(MvapOptions.RootTask, 1, 0, 0);
        var proof = new QuestResult(Guid.NewGuid(), source, Outcome.Committed, 7, 0);
        trace.Add(Start, "settlement", "Committed", result: proof, intent: proof.IntentId);
        var attachment = Guid.NewGuid();
        for (int i = 1; i <= 40; i++)
            Walk(trace, i, attachment, 0);
        trace.Add(Start.AddSeconds(41), "recovery", "ProvenUnchanged", result: proof with { Outcome = Outcome.ProvenUnchanged });
        for (int i = 42; i <= 260; i++)
            Walk(trace, i, attachment, 1, applied: false);
        var snapshot = Publish(trace, 261);
        Assert.InRange(snapshot.Events.Length, 1, 256);
        Assert.Equal(0, snapshot.Status.MaterialDropped);
        Assert.True(snapshot.Status.Dropped > 0);
        Assert.True(snapshot.Status.CoalescedDecisions > 0);
        Assert.Equal(1, snapshot.Status.First);
        Assert.Equal(proof, snapshot.Events[0].Result);
        Assert.Contains(snapshot.Events, e => e.Kind == "recovery" && e.Material);
        foreach (int sequence in new[] { 1, 42 })
        {
            var group = snapshot.Events.Where(e => e.Opportunity == sequence).ToArray();
            Assert.Equal(8, group.Length);
            Assert.All(group, e => Assert.True(e.Material));
            Assert.NotNull(group[0].Decision);
            Assert.All(group.Skip(1).Take(6), e =>
            {
                Assert.NotNull(e.Belief);
                Assert.NotNull(e.Score);
            });
            Assert.Equal(sequence == 1 ? "Walk" : "walk_not_applied", group[^1].Reason);
        }

        long cursor = 0;
        bool gap = false;
        var collected = new List<MvapEvent>();
        while (cursor < snapshot.Status.Latest)
        {
            var page = MvapPanelSource.Page(snapshot, cursor);
            Assert.InRange(page.Events.Count, 0, 25);
            Assert.True(page.Next > cursor);
            Assert.False(page.OversizeMaterial);
            Assert.All(page.Events, e => Assert.InRange(
                JsonSerializer.SerializeToUtf8Bytes(e, Wire).Length, 1, 1024));
            collected.AddRange(page.Events);
            gap |= page.Gap;
            cursor = page.Next;
        }
        Assert.Equal(snapshot.Events.ToArray(), collected.ToArray());
        Assert.True(gap);

        for (int i = 262; i < 530; i++)
            trace.Add(Start.AddSeconds(i), "lifecycle", "fence");
        snapshot = Publish(trace, 530);
        Assert.Equal(256, snapshot.Events.Length);
        Assert.True(snapshot.Status.MaterialDropped > 0);
        Assert.True(MvapPanelSource.Page(snapshot, 0).Gap);
        Assert.Empty(Publish(trace, 1500).Events);
    }

    private static MvapSnapshot Publish(MvapTrace trace, int second)
    {
        trace.Publish(Start.AddSeconds(second), "active_observed", 11, true, true, 1, null,
            new(0, 0, []), new MvapMeasurements().Read());
        return trace.Read()!;
    }

    private static void Walk(MvapTrace trace, int i, Guid attachment, int approach, bool applied = true)
    {
        var now = TimeSpan.FromSeconds(i);
        var key = new Opportunity(attachment, 1, 1, new(10111, 1, 0), i, 1, now, now.Add(TimeSpan.FromSeconds(1)));
        var beliefs = Enumerable.Range(1, 6).Select(handle => new Belief(handle, Cue.StarterArea, MvapOptions.RootRegion,
            handle - 1, new(20, 0, 10), EvidenceKind.TaskTrack, i, key.Deadline, true, false, false, .9));
        var frame = new Observation(key, default, true, false, false, false, [.. beliefs]);
        var choice = new Choice(key, [.. frame.Beliefs.Select(b => new Score(Goal.Story, b.Cue, b.Subject,
            b.Handle, .9, 1, .9, .925, null))], new(Goal.Story, Cue.StarterArea, MvapOptions.RootRegion, approach, now, now),
            new(key, IntentKind.Walk, approach + 1), Reason.RetainedCommitment, Goal.Explore, .2);
        trace.AddDecision(Start.Add(now), frame, choice);
        trace.Add(Start.Add(now), applied ? "action" : "refusal", applied ? "Walk" : "walk_not_applied", opportunity: i);
    }
}
#endif

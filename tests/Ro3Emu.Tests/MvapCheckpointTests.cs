#if MVAP
using System.Runtime.Versioning;
using Microsoft.Extensions.Time.Testing;
using Rap.Mvap;
using Ro3Emu.Server.Game.Bots;
using Xunit.Abstractions;

namespace Ro3Emu.Tests;

public sealed class MvapCheckpointTests(ITestOutputHelper output)
{
    [Fact]
    [SupportedOSPlatform("linux")]
    public async Task ExperienceWritesCoalesceWhileCriticalProofAndGracefulDetachRemainDurable()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("rap8-checkpoint-");
        try
        {
            var clock = new FakeTimeProvider();
            var journal = new RoleJournal(root.FullName, new("fixture", "bot-mvap-fixture", 17));
            await Assert.ThrowsAnyAsync<IOException>(() => journal.LoadAsync(default));
            Assert.False(Directory.Exists(Path.Combine(root.FullName, "mvap")));
            var timings = new MvapMeasurements();
            var checkpoint = new MvapCheckpoint(journal, await journal.InitializeAsync(default), clock, timings);
            int elective = 0;
            for (int second = 1; second <= 11; second++)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
                var now = clock.GetUtcNow();
                checkpoint.Remember(new(Cue.StarterArea, MvapOptions.RootRegion, 0, ApproachResult.Refused,
                    Guid.NewGuid(), now, now.AddHours(1)), now);
                if (second == 6)
                {
                    var pending = new PendingQuest(Guid.NewGuid(),
                        new(Guid.NewGuid(), 1, 1, new(10111, 1, 0), 1, 1, TimeSpan.Zero, TimeSpan.FromSeconds(1)),
                        new(MvapOptions.RootTask, 1, 0, 0), 0, 0, 0);
                    await checkpoint.SaveCriticalAsync(checkpoint.State with { Pending = pending }, default);
                    var durable = await journal.LoadAsync(default);
                    Assert.Equal(pending, durable.Pending);
                    Assert.Equal(now.AddSeconds(-1), Assert.Single(durable.Memory).ObservedAt);
                    var unknown = new QuestResult(pending.IntentId, pending.Source, Outcome.Unknown, 0, 0);
                    await checkpoint.SaveCriticalAsync(checkpoint.State.Finish(unknown), default);
                    durable = await journal.LoadAsync(default);
                    Assert.Equal(unknown, Assert.Single(durable.Results));
                    Assert.Equal(pending, durable.Pending);
                    var committed = unknown with { Outcome = Outcome.Committed, Operation = 7 };
                    await checkpoint.SaveCriticalAsync(checkpoint.State.Finish(committed), default);
                    durable = await journal.LoadAsync(default);
                    Assert.Null(durable.Pending);
                    Assert.Equal(committed, Assert.Single(durable.Results));
                    Assert.Equal(now.AddSeconds(-1), Assert.Single(durable.Memory).ObservedAt);
                    Assert.Equal(now, Assert.Single(checkpoint.State.Memory).ObservedAt);
                }

                var generation = checkpoint.State.Generation;
                await checkpoint.FlushAsync();
                bool wrote = checkpoint.State.Generation > generation;
                Assert.Equal(second is 5 or 10, wrote);
                if (wrote) elective++;
            }
            Assert.Equal(2, elective);
            Assert.Equal(5, (await journal.LoadAsync(default)).Generation);
            await checkpoint.FlushAsync(detaching: true);
            var reopened = await journal.LoadAsync(default);
            Assert.Equal(6, reopened.Generation);
            Assert.Equal(clock.GetUtcNow(), Assert.Single(reopened.Memory).ObservedAt);
            Assert.Equal(Outcome.Committed, Assert.Single(reopened.Results).Outcome);
            var checkpointTimings = timings.Read().Checkpoint;
            Assert.Equal(6, checkpointTimings.Count);
            output.WriteLine($"Checkpoint count={checkpointTimings.Count}, max={checkpointTimings.Max:F3} ms, p99={checkpointTimings.P99:F3} ms");
        }
        finally { root.Delete(recursive: true); }
    }
}
#endif

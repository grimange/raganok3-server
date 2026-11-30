#if MVAP
using Google.Protobuf;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Rap.Mvap;
using Romsg;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game.Bots;

namespace Ro3Emu.Tests;

public sealed class MvapReceiptTests
{
    private static readonly string Account = "bot-mvap-fixture";
    private const string Label = "economy/cd13e/quest-award";

    [Theory]
    [InlineData("ack", 1)]
    [InlineData("ack", 2)]
    [InlineData("abort", 1)]
    [InlineData("abort", 2)]
    [InlineData("ambiguous", 1)]
    [InlineData("ambiguous", 2)]
    public async Task RecoveryResolvesOnlyDurableBoundEvidence(string cut, int repetition)
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Directory.CreateTempSubdirectory("rap8-writer-");
        try
        {
            using var accounts = new AccountStore(Options.Create(new ServerOptions
                { DataDir = directory.FullName, GameDataDir = SyntheticData.Dir }));
            var roles = new RoleStore(accounts);
            var role = roles.Create(Account, 1, $"Fixture{repetition}", 1, 1000, 1);
            Assert.NotNull(role);
            var tasks = new DBTaskInfo();
            roles.SaveTasks(role.Id, tasks.ToByteArray());
            var vector = await accounts.ReadAsync<RoleRevisionVector>(new RoleRevisionReadPlan(role.Id));
            var binding = new RoleBinding(roles.RewardRealmId, Account, role.Id);
            var journal = new RoleJournal(directory.FullName, binding);
            var initial = await journal.InitializeAsync(default);
            var key = new Opportunity(Guid.NewGuid(), 1, 1, new(10111, 1, 0), 1, 1, TimeSpan.Zero, TimeSpan.FromSeconds(1));
            var pending = new PendingQuest(Guid.NewGuid(), key, new(MvapOptions.PlotTask, 1, 0, 0),
                vector.Revision("tasks"), vector.Revision(RevisionStore.Progress), vector.Epoch);
            await journal.SaveAsync(initial with { Pending = pending }, default);

            bool interrupted = false;
            if (cut == "ack")
            {
                accounts.AfterWriterCommitForTest = label =>
                {
                    if (label != Label) return;
                    interrupted = true;
                    throw new IOException("Fixture lost acknowledgment after commit.");
                };
                // Discard the normal owned recovery response as if the actor stopped at this cut.
                await Record.ExceptionAsync(() => CommitAsync(roles, binding, pending, true));
                accounts.AfterWriterCommitForTest = null;
            }
            else if (cut == "abort")
            {
                accounts.BeforeOwnedCommitForTest = label =>
                {
                    if (label != Label) return Task.CompletedTask;
                    interrupted = true;
                    throw new IOException("Fixture failed transaction before commit.");
                };
                await Assert.ThrowsAnyAsync<Exception>(() => CommitAsync(roles, binding, pending, true));
                accounts.BeforeOwnedCommitForTest = null;
            }
            else
            {
                // An ordinary delivery with the same natural source lacks MVAP causal lineage.
                await CommitAsync(roles, binding, pending, false);
            }

            Assert.Equal(cut != "ambiguous", interrupted);
            var attached = new RoleJournal(directory.FullName, binding);
            var restored = await attached.LoadAsync(default);
            Assert.Equal(pending, restored.Pending);
            var proof = await accounts.ReadAsync<QuestResult>(new MvapReceiptRead(binding, pending));
            var final = await attached.SaveAsync(restored.Finish(proof), default);
            Assert.Equal(cut == "ack" ? Outcome.Committed : cut == "abort" ? Outcome.ProvenUnchanged : Outcome.Unknown, proof.Outcome);

            if (cut == "ambiguous")
            {
                Assert.Equal(pending, final.Pending);
                Assert.Equal(0, proof.Operation);
                Assert.Equal(6, roles.LoadProgress(role.Id).Exp);
                return;
            }

            Assert.Null(final.Pending);
            if (cut == "abort")
            {
                Assert.Equal(0, roles.LoadProgress(role.Id).Exp);
                var retry = pending with { IntentId = Guid.NewGuid(), Opportunity = key with { Attachment = Guid.NewGuid() } };
                final = await attached.SaveAsync(final with { Pending = retry }, default);
                await CommitAsync(roles, binding, retry, true);
                proof = await accounts.ReadAsync<QuestResult>(new MvapReceiptRead(binding, retry));
                final = await attached.SaveAsync(final.Finish(proof), default);
                Assert.Equal(Outcome.Unknown, (await accounts.ReadAsync<QuestResult>(new MvapReceiptRead(binding, pending))).Outcome);
            }
            Assert.Equal(Outcome.Committed, proof.Outcome);
            Assert.Equal(6, proof.BaseExp);
            Assert.Null(final.Pending);
            Assert.Equal(6, roles.LoadProgress(role.Id).Exp);
            Assert.Equal(1, DBTaskInfo.Parser.ParseFrom(roles.LoadTasks(role.Id)).CompleteTaskNum[pending.Source.Task]);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static Task CommitAsync(RoleStore roles, RoleBinding binding, PendingQuest pending, bool causal)
    {
        var progress = roles.LoadProgress(binding.RoleId);
        var evidence = new EconomyRewardEvidence(progress.Level, progress.Exp, progress.Level, progress.Exp + 6,
            progress.JobLevel, progress.JobExp, progress.JobLevel, progress.JobExp, 6, 0);
        progress.Exp += 6;
        var next = new DBTaskInfo();
        next.CompleteTaskNum[pending.Source.Task] = 1;
        object outcome = causal
            ? new { Version = 1, pending.Source.Task, pending.Source.Count, AwardId = 10031102L, MvapIntent = pending.IntentId }
            : new { Version = 1, pending.Source.Task, pending.Source.Count, AwardId = 10031102L };
        var reward = new EconomyMutation(pending.IntentId.ToString("N"), Account, binding.RoleId,
            "cd13e/quest-award", "fixture", pending.Source.Key(binding.RoleId), 1, [], [],
            JsonSerializer.SerializeToUtf8Bytes(outcome), evidence);
        var transaction = roles.NewTransaction();
        transaction.ItemDelta(binding.RoleId, [], []);
        transaction.Add(new RoleAwardStatePlan(binding.RoleId, progress, next.ToByteArray(),
            "{}"u8.ToArray(), null, null, null, false));
        transaction.WithEconomy(reward);
        return roles.CommitAsync(transaction, Label);
    }
}
#endif

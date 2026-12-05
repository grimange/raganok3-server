using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;
using static Ro3Emu.Tests.TestServer;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    [Fact]
    public async Task GenerateMvpQuestState()
    {
        string path = Assert.IsType<string>(Environment.GetEnvironmentVariable("RO3EMU_CRF_MVP_OUTPUT"));
        using var pack = new PackFixture(quest: true);
        await using var host = await StartSyntheticAsync(pack.Configure, dataDir: path);

        await using (var active = await host.InWorldAsync("MvpActive"))
        {
            long role = (long)active.Self!.Uuid;
            await QuestNotice(host, active, AcceptQuest, "Quest progress 0/2.");
            await HuntPackMonster(host, active);
            Assert.Equal(new CrfQuestProgress(1, false), await QuestProgress(host, role));
        }
        await using (var complete = await host.InWorldAsync("MvpComplete"))
        {
            long role = (long)complete.Self!.Uuid;
            await QuestNotice(host, complete, AcceptQuest, "Quest progress 0/2.");
            await HuntPackMonster(host, complete);
            await HuntPackMonster(host, complete);
            await QuestNotice(host, complete, TurnInQuest, "Quest completed.");
            Assert.Equal(new CrfQuestProgress(2, true), await QuestProgress(host, role));
            Assert.Equal(3, DurableQuestReward(host, role));
            string source = FormattableString.Invariant($"crf-quest/{role}/{QuestKey}");
            Assert.True(await host.Service<RoleStore>().RewardSourceCommittedAsync(source));
        }
    }
}

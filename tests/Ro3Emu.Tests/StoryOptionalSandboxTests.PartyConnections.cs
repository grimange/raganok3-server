using MessagePack;
using Phonest.Proto;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Panel;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;
using static Ro3Emu.Tests.TestServer;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    [Theory]
    [InlineData(BotDrop.Graceful)]
    [InlineData(BotDrop.Abrupt)]
    [InlineData(BotDrop.HalfOpen)]
    public async Task CooperativeDungeonTransportLossRequiresPublicRelogin(BotDrop drop)
    {
        using var fixture = new DungeonFixture(CrossingKeep);
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var leader = await host.InWorldAsync("KeepStayer");
        await using var partner = await host.InWorldAsync("KeepLeaver");
        await PrepareKeepParty(host, leader, partner);
        Assert.True(await partner.CompleteGateAuthAsync());
        await WalkAt(host, partner, 12);
        var departed = host.Session(partner);
        var outside = departed.RuntimeMap;
        var point = departed.Position.Clone();
        float face = departed.Face;
        long partnerId = KeepRole(partner), leaderId = KeepRole(leader);
        var opening = CellarEconomy(host, fixture);
        var run = await EnterKeep(host, leader, partner);
        var boss = await OpenKeepGate(host, leader, run);

        await partner.DropGameAsync(drop);
        if (drop != BotDrop.HalfOpen)
            await host.UntilAsync(() => !run.IsMember(departed), "the dropped connection lost its seat");
        else
        {
            Assert.Equal(ConnectServerResp.Types.RespType.ReconnectRefused,
                await partner.TryReconnectGateAsync(auth: MessagePackSerializer.Serialize(new string('0', 32))));
            Assert.True(run.IsMember(departed));
        }
        await partner.ReconnectMicroAsync();
        Assert.Equal(ConnectServerResp.Types.RespType.ReconnectRefused, await partner.TryReconnectGateAsync());
        if (drop == BotDrop.HalfOpen)
        {
            var kick = await partner.Inbox.WaitAsync(e => e.Kind == BotEventKind.Disconnect && e.Name == "retired", DefaultWait);
            Assert.Equal(ReconnectService.ReasonLogicError, DisconnectClientInfo.Parser.ParseFrom(kick.Body).Reason);
        }
        await host.UntilAsync(() => departed.Role == null, "the old role detached before fresh login");

        await using var fresh = await host.InWorldAsync("KeepLeaver", create: false);
        Assert.Equal(outside, host.Session(fresh).RuntimeMap);
        Assert.Equal(point, host.Session(fresh).Position);
        Assert.Equal(face, host.Session(fresh).Face);
        Assert.False(run.IsMember(host.Session(fresh)));
        await AssertOutsideLineHit(host, fresh, boss);
        await DefeatKeepBoss(host, leader, run, boss);
        await AssertKeepReturn(host, run, outside, leader);
        Assert.Equal(3, WatchSupply(host, leaderId));
        Assert.Equal(0, WatchSupply(host, partnerId));
        Assert.Empty(host.Service<DungeonObligationStore>().PendingRoom(run.Room.Id));
        AssertKeepLedger(host, fixture, opening, run.Room.Id, leaderId);
    }

    [Fact]
    public Task CooperativeDungeonLogoutForfeitsSeat() => AssertKeepSessionExit(async (_, _, partner) =>
    {
        await partner.SendGameAsync(MsgId.Logout, new LogoutReq());
        await NextAsync(partner, MsgId.Logout, LogoutResp.Parser);
    });

    [Fact]
    public Task CooperativeDungeonRoleSwitchForfeitsSeat() => AssertKeepSessionExit((_, _, partner) => partner.SwitchRoleAsync());

    [Fact]
    public Task CooperativeDungeonAccountReplacementForfeitsSeat() => AssertKeepSessionExit(async (_, fresh, partner) =>
    {
        await fresh.LoginAsync(Assert.IsType<string>(partner.Account), "pw");
        await fresh.EnterGateAsync();
    }, accountReplaced: true);

    [Fact]
    public Task CooperativeDungeonPanelKickForfeitsSeat() => AssertKeepSessionExit(async (host, _, partner) =>
    {
        var result = await host.Service<IPanelOperations>().CharacterActionAsync("keep-admin", KeepRole(partner), new("kick"));
        Assert.True(result.Done, result.Message);
    });

    private static async Task AssertKeepSessionExit(Func<TestServer, BotClient, BotClient, Task> exit, bool accountReplaced = false)
    {
        using var fixture = new DungeonFixture(CrossingKeep);
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var leader = await host.InWorldAsync("KeepStayer");
        await using var partner = await host.InWorldAsync("KeepLeaver");
        await using var fresh = host.NewBot();
        await PrepareKeepParty(host, leader, partner);
        Assert.True(await partner.CompleteGateAuthAsync());
        var departed = host.Session(partner);
        var outside = departed.RuntimeMap;
        var point = departed.Position.Clone();
        long partnerId = KeepRole(partner), leaderId = KeepRole(leader);
        var opening = CellarEconomy(host, fixture);
        var run = await EnterKeep(host, leader, partner);
        var boss = await OpenKeepGate(host, leader, run);

        await exit(host, fresh, partner);
        Assert.True(run.Participant(departed)?.Departed);
        if (!accountReplaced) await fresh.LoginAsync(Assert.IsType<string>(partner.Account), "pw");
        Assert.Equal(ConnectServerResp.Types.RespType.ReconnectRefused,
            await fresh.TryReconnectGateAsync(partner.ReconnectMailbox, partner.ReconnectAuth));
        if (!accountReplaced) await fresh.EnterGateAsync();
        await fresh.EnterWorldAsync(partnerId);
        Assert.Equal(outside, host.Session(fresh).RuntimeMap);
        Assert.Equal(point, host.Session(fresh).Position);
        await AssertOutsideLineHit(host, fresh, boss);
        await DefeatKeepBoss(host, leader, run, boss);
        await AssertKeepReturn(host, run, outside, leader);
        Assert.Equal(0, WatchSupply(host, partnerId));
        AssertKeepLedger(host, fixture, opening, run.Room.Id, leaderId);
    }

    [Fact]
    public async Task CooperativeDungeonHalfOpenReconnectDuringEntryKeepsOtherSeat()
    {
        using var fixture = new DungeonFixture(CrossingKeep);
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var leader = await host.InWorldAsync("KeepStayer");
        await using var partner = await host.InWorldAsync("KeepLeaver");
        await PrepareKeepParty(host, leader, partner);
        Assert.True(await partner.CompleteGateAuthAsync());
        var entrant = host.Session(leader);
        var leaving = host.Session(partner);
        var outside = leaving.RuntimeMap;
        var entering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var pause = host.Service<SceneService>().Leaving.Subscribe(s =>
        {
            if (s != entrant || !entering.TrySetResult()) return Task.CompletedTask;
            return release.Task;
        });
        var entry = SelectKeep(host, leader);
        try
        {
            await entering.Task.WaitAsync(DefaultWait);
            Assert.Equal(outside, leaving.RuntimeMap);
            await partner.DropGameAsync(BotDrop.HalfOpen);
            Assert.Equal(ConnectServerResp.Types.RespType.ReconnectRefused, await partner.TryReconnectGateAsync());
        }
        finally { release.TrySetResult(); }
        await entry;
        await LoadCellarScene(host, leader, packet => packet.SceneID != outside.WorldScene);
        var run = await AwaitKeepWave(host, leader);
        Assert.True(run.Participant(leaving)?.Departed);
        Assert.Single(run.Room.ActiveMembers);
        await DefeatKeepBoss(host, leader, run, await OpenKeepGate(host, leader, run));
        await AssertKeepReturn(host, run, outside, leader);
        Assert.Equal(3, WatchSupply(host, KeepRole(leader)));
        Assert.Equal(0, WatchSupply(host, KeepRole(partner)));
    }

    [Fact]
    public async Task CooperativeDungeonHalfOpenReconnectPreservesAdmittedRewards()
    {
        using var fixture = new DungeonFixture(CrossingKeep);
        await using var host = await StartSyntheticAsync(fixture.Configure, CreateFakeClock());
        await using var leader = await host.InWorldAsync("KeepStayer");
        await using var partner = await host.InWorldAsync("KeepLeaver");
        await PrepareKeepParty(host, leader, partner);
        Assert.True(await partner.CompleteGateAuthAsync());
        var leaving = host.Session(partner);
        var outside = leaving.RuntimeMap;
        long partnerId = KeepRole(partner), leaderId = KeepRole(leader);
        var opening = CellarEconomy(host, fixture);
        var run = await EnterKeep(host, leader, partner);
        var boss = await OpenKeepGate(host, leader, run);
        var accounts = host.Service<AccountStore>();
        var freezing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        accounts.BeforeCommitForTest = label =>
        {
            if (label != "dungeon-obligation/freeze") return;
            freezing.TrySetResult();
            release.Task.WaitAsync(DefaultWait).GetAwaiter().GetResult();
        };
        var defeat = DefeatKeepBoss(host, leader, run, boss);
        try
        {
            await freezing.Task.WaitAsync(DefaultWait);
            await partner.DropGameAsync(BotDrop.HalfOpen);
            Assert.Equal(ConnectServerResp.Types.RespType.ReconnectRefused, await partner.TryReconnectGateAsync());
            Assert.True(run.Participant(leaving)?.Departed);
            Assert.False(run.ClearCommitted);
        }
        finally
        {
            release.TrySetResult();
            accounts.BeforeCommitForTest = null;
        }
        await defeat;
        await AssertKeepReturn(host, run, outside, leader);
        Assert.Equal(0, WatchSupply(host, partnerId));
        Assert.Equal(partnerId, Assert.Single(host.Service<DungeonObligationStore>().Pending(partnerId)).RoleId);
        await using var fresh = await host.InWorldAsync("KeepLeaver", create: false);
        Assert.Equal(outside, host.Session(fresh).RuntimeMap);
        await host.UntilAsync(() => WatchSupply(host, partnerId) == 3 && WatchSupply(host, leaderId) == 3,
            "each previously admitted reward was delivered");
        Assert.Empty(host.Service<DungeonObligationStore>().PendingRoom(run.Room.Id));
        AssertKeepLedger(host, fixture, opening, run.Room.Id, leaderId, partnerId);
    }
}

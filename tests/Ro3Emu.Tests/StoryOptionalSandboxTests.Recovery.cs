using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Microsoft.Data.Sqlite;
using Phonest.Proto;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.LoadTest;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game;
using static Ro3Emu.Tests.TestServer;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    [Fact]
    public async Task LevelGainKeepsAllThreeWireProjections()
    {
        using var catalogue = new Catalogue();
        await using var host = await StartSyntheticAsync(o => Configure(o, catalogue, true));
        await using var player = await host.InWorldAsync("Projection");
        await AssertSandboxSync(player, TaskService.FirstTask, guide: 0);
        uint[] ids = [TaskService.TaskInfoSync, GuideService.GuideInfoSync, FunctionService.FunctionOpenSync];
        var session = host.Session(player);
        var before = await host.OnLoopAsync(() => Task.FromResult(ids.Select(id => session.Synced[id].ToByteString()).ToArray()));
        int cursor = player.Inbox.Snapshot().Count;
        await WalkFightAndSortBag(host, player);
        await player.SendGameAsync(MsgId.ClientEnterMainUi, new ClientEnterRes());
        await NextAsync(player, MsgId.ClientEnterMainUi, ClientEnterRes.Parser);
        var after = await host.OnLoopAsync(() => Task.FromResult(ids.Select(id => session.Synced[id].ToByteString()).ToArray()));
        Assert.Equal(before, after);
        Assert.DoesNotContain(player.Inbox.Snapshot().Skip(cursor), packet => ids.Any(id => packet.IsGame(id)));
        AssertEmptyTasks(host.Service<RoleStore>(), session.Role!.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyPassConversionOnSelection(bool sandbox)
    {
        const int Card = 990001, Voucher = AwardService.BlueCardPlaceholderItemId;
        using var catalogue = new Catalogue();
        const string itemsPath = "config/ItemConfig.json";
        var definitions = JsonNode.Parse(File.ReadAllText(Path.Combine(catalogue.Root, itemsPath)))!.AsObject();
        definitions[Voucher.ToString(CultureInfo.InvariantCulture)] = JsonNode.Parse("""{"_iID":1255010,"_iType":9,"_iSubType":900,"_iBagTab":1}""");
        definitions[Card.ToString(CultureInfo.InvariantCulture)] = JsonNode.Parse("""{"_iID":990001,"_iType":4,"_iSubType":400,"_iQuality":3,"_iStackLimit":999,"_iBagTab":3}""");
        catalogue.Write(itemsPath, definitions.ToJsonString());
        catalogue.Write("config/DropGroupConfig.json", """{"203000":[{"_iID":203000,"_iSerial":1,"_kDropItem":990001,"_iWeights":1,"_iMinNumber":1,"_iMaxNumber":1,"_iMaxLevelLimit":999}]}""");
        await using var host = await StartSyntheticAsync(o => Configure(o, catalogue, sandbox));
        var catalog = EconomyCatalog.Load(catalogue.Root);
        long role;
        await using (var fresh = await host.InWorldAsync("Passcheck"))
        {
            role = (long)fresh.Self!.Uuid;
            await host.UntilAsync(() => host.Session(fresh).Handoff == null, "initial selection ready");
            host.Service<ItemStore>().Insert(role, new InvItem { Entry = Voucher, Stack = 2, Pack = 1, Sort = 100 });
            var accounts = host.Service<AccountStore>();
            FixtureSql.Execute(accounts, $"CREATE TRIGGER refuse_cards BEFORE INSERT ON operation_receipt WHEN NEW.command_kind='{CharacterService.BlueCardMigrationEconomyKind}' BEGIN SELECT RAISE(ABORT,'refused conversion'); END");
            try
            {
                Task Load() => host.OnLoopAsync(async () =>
                {
                    var session = host.Session(fresh);
                    using var selection = await CharacterService.Lock(session);
                    await host.Service<RoleSystems>().LoadAsync(session);
                });
                if (sandbox) await Load();
                else await Assert.ThrowsAsync<SqliteException>(Load);
                Assert.Equal(2, host.Service<ItemStore>().Load(role).Single(i => i.Entry == Voucher).Stack);
                Assert.DoesNotContain(host.Session(fresh).Items, i => i.Entry == Card);
                Assert.DoesNotContain(host.Service<ItemStore>().Load(role), i => i.Entry == Card);
            }
            finally { FixtureSql.Execute(accounts, "DROP TRIGGER refuse_cards"); }
        }
        await WaitForLogout(host);
        var opening = S3EconomyReader.Read(host.DataDir, catalog);
        (int Vouchers, int Cards, int Receipts) Inventory()
        {
            var bag = host.Service<ItemStore>().Load(role);
            var ledger = S3EconomyReader.ReadLedger(host.DataDir, catalog, opening, S3EconomyReader.Read(host.DataDir, catalog));
            return (bag.Where(i => i.Entry == Voucher).Sum(i => i.Stack), bag.Where(i => i.Entry == Card).Sum(i => i.Stack),
                ledger!.Receipts.Count(r => r.CommandKind == CharacterService.BlueCardMigrationEconomyKind));
        }
        Assert.Equal((2, 0, 0), Inventory());
        var expected = sandbox ? (2, 0, 0) : (0, 2, 1);
        await using (var first = await host.InWorldAsync("Passcheck", create: false))
        {
            await host.UntilAsync(() => host.Session(first).Handoff == null, "selection ready");
            Assert.Equal(expected, Inventory());
            var session = host.Session(first);
            Assert.True(await first.CompleteGateAuthAsync());
            await first.DropGameAsync(BotDrop.HalfOpen);
            if (sandbox)
            {
                // Rebind and replay the live avatar. The standard client's subsequent all-assets query is closed here.
                await first.ReconnectMicroAsync();
                Assert.Equal(ConnectServerResp.Types.RespType.Reconnected, await first.TryReconnectGateAsync());
                Assert.True(await first.CompleteGateAuthAsync());
                await NextAsync(first, MsgId.LoginReconnect, UserLoginReconnectRsp.Parser);
                await first.SendGameAsync(MsgId.PlayerAsset, new PlayerAssetReq());
                await AssertRefused(first, MsgId.PlayerAsset);
            }
            else Assert.Equal(ConnectServerResp.Types.RespType.Reconnected, (await first.ReconnectGameAsync()).Result);
            Assert.Same(session, host.Session(first));
            Assert.Equal(expected, Inventory());
            await first.SwitchRoleAsync();
            await first.EnterWorldAsync(role);
            Assert.Equal(expected, Inventory());
            await first.SwitchRoleAsync();
        }
        await WaitForLogout(host);
        var firstResult = Inventory();
        await host.RestartAsync();
        await using (var second = await host.InWorldAsync("Passcheck", create: false))
            await host.UntilAsync(() => host.Session(second).Handoff == null, "selection after restart ready");
        await WaitForLogout(host);
        var secondResult = Inventory();
        Assert.Equal((expected, expected), (firstResult, secondResult));
    }

    [Fact]
    public async Task LastCheckpointExpiresWithoutRevivingLegacy()
    {
        using var catalogue = new Catalogue();
        const int Legacy = 97909, Earned = 97910;
        catalogue.Write("config/BuffConfig.json", """
            {"97909":{"_iID":97909,"_iBuffID":97909,"_iOffline":2,"_iTime":3600},
             "97910":{"_iID":97910,"_iBuffID":97910,"_iOffline":2,"_iTime":3600}}
            """);
        await using var host = await StartSyntheticAsync(o => Configure(o, catalogue, true), CreateFakeClock());
        long role;
        await using (var fresh = await host.InWorldAsync("Expiry"))
            role = (long)fresh.Self!.Uuid;
        await WaitForLogout(host);
        var legacy = $$"""{"FutureOwner":{"version":19},"Buffs":[{"ConfigId":97909,"ExpireMs":{{host.Clock.GetUtcNow().AddHours(1).ToUnixTimeMilliseconds()}},"DurationMs":3600000,"SourceId":{{role}},"PileCount":1,"Changes":[]}]}""";
        host.Service<RoleStore>().SaveOfflineBuffs(role, Encoding.UTF8.GetBytes(legacy));
        await using (var earned = await host.InWorldAsync("Expiry", create: false))
        {
            Assert.DoesNotContain(host.Session(earned).Buffs, b => b.ConfigId == Legacy);
            await host.OnLoopAsync(() => host.Service<BuffService>().AddAsync(host.Session(earned), Earned, 60000, role));
        }
        await WaitForLogout(host);
        var first = JsonNode.Parse(host.Service<RoleStore>().LoadOfflineBuffs(role)!)!;
        Assert.Single(first["SandboxBuffs"]!.AsArray());
        host.FakeClock!.Advance(TimeSpan.FromMinutes(2));
        await host.RestartAsync();
        await using (var again = await host.InWorldAsync("Expiry", create: false))
            Assert.DoesNotContain(host.Session(again).Buffs, b => b.ConfigId is Legacy or Earned);
        await WaitForLogout(host);
        var second = JsonNode.Parse(host.Service<RoleStore>().LoadOfflineBuffs(role)!)!;
        Assert.Empty(second["SandboxBuffs"]!.AsArray());
        second.AsObject().Remove("SandboxBuffs");
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(legacy), second));
    }
}

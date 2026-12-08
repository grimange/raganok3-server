using System.Text.Json.Nodes;
using Romsg;
using Ro3Emu.Bot;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Tests;

public sealed class OrdinaryMonsterSwingTests
{
    public enum Victim { Player, TowerPet, Companion }

    private const int Npc = 16320001, PetId = 792341;
    private const int FirstSwingMs = 300, IntervalMs = 600, ImpactMs = 1000, TickMs = 50;
    private const int SwingDamage = 200;
    private const long LastingHp = 10_000;

    [Theory]
    [InlineData(Victim.Player)]
    [InlineData(Victim.TowerPet)]
    [InlineData(Victim.Companion)]
    public async Task OrdinarySwingCadenceAndDelayedDamageUseTheMapTick(Victim kind)
    {
        await using var fight = await Fight.StartAsync(kind);
        long start = fight.Loop.NowMs;
        var (monster, targetId) = await fight.EngageAsync(kind);
        long hp = await fight.ReadHpAsync();
        Assert.Equal(start + FirstSwingMs, monster.NextSwingMs);
        await fight.AdvanceAsync(FirstSwingMs - TickMs);
        Assert.False(await fight.HasPendingAsync(monster));
        await fight.AdvanceAsync(TickMs);
        Assert.True(await fight.HasPendingAsync(monster));
        Assert.Equal(start + FirstSwingMs + IntervalMs, monster.NextSwingMs);
        Assert.Equal(MonsterService.Angle(monster.X, monster.Z, fight.TargetX, fight.TargetZ), monster.Face);

        await fight.AdvanceAsync(IntervalMs);
        Assert.Equal(start + FirstSwingMs + 2 * IntervalMs, monster.NextSwingMs);
        Assert.Equal(hp, await fight.ReadHpAsync());
        await fight.AdvanceAsync(ImpactMs - IntervalMs - TickMs);
        Assert.Equal(hp, await fight.ReadHpAsync());
        await fight.AdvanceAsync(TickMs);
        var hit = await fight.HitAsync(monster);
        if (kind != Victim.Player)
        {
            var timeline = await fight.TimelineAsync(monster);
            Assert.Equal(targetId, timeline.TargetId);
            Assert.Equal(hit.SessionId, timeline.SessionId);
            Assert.Equal(start + FirstSwingMs, timeline.StartTime);
        }
        Assert.Equal(targetId, Assert.Single(hit.Dsts).DstID);
        Assert.Equal(SwingDamage, Assert.Single(hit.Dsts).Damage);
        Assert.Equal(hp - SwingDamage, await fight.ReadHpAsync());
        await fight.AdvanceAsync(IntervalMs);
        var second = await fight.HitAsync(monster);
        Assert.NotEqual(hit.SessionId, second.SessionId);
        Assert.Equal(targetId, Assert.Single(second.Dsts).DstID);
        Assert.Equal(hp - 2 * SwingDamage, await fight.ReadHpAsync());
    }

    [Fact]
    public async Task RefusedTowerPetSwingStillSpendsTheDueInterval()
    {
        await using var fight = await Fight.StartAsync(Victim.TowerPet);
        var (monster, _) = await fight.EngageAsync(Victim.TowerPet);
        long due = monster.NextSwingMs;
        await fight.SetTowerPetRegisteredAsync(false);
        await fight.AdvanceAsync(FirstSwingMs);
        Assert.Equal(due + IntervalMs, monster.NextSwingMs);
        Assert.False(await fight.HasPendingAsync(monster));

        await fight.SetTowerPetRegisteredAsync(true);
        await fight.AdvanceAsync(IntervalMs - TickMs);
        Assert.False(await fight.HasPendingAsync(monster));
        await fight.AdvanceAsync(TickMs);
        Assert.True(await fight.HasPendingAsync(monster));
        await fight.AdvanceAsync(ImpactMs);
        var hit = await fight.HitAsync(monster);
        Assert.Equal(SwingDamage, Assert.Single(hit.Dsts).Damage);
        Assert.Equal(LastingHp - SwingDamage, await fight.ReadHpAsync());
    }

    [Theory]
    [InlineData(Victim.Player)]
    [InlineData(Victim.TowerPet)]
    [InlineData(Victim.Companion)]
    public async Task BusyHoldStopsAChaseWithoutConsumingTheSwing(Victim kind)
    {
        await using var fight = await Fight.StartAsync(kind);
        var (monster, _) = await fight.EngageAsync(kind, offset: 8);
        Assert.False(await fight.HasPendingAsync(monster));
        await fight.AdvanceAsync(TickMs);
        Assert.True(monster.Moving);

        long swing = monster.NextSwingMs;
        long busyUntil = fight.Loop.NowMs + FirstSwingMs + TickMs;
        await fight.SetBusyAsync(monster, busyUntil);
        await fight.AdvanceAsync(FirstSwingMs);
        Assert.False(monster.Moving);
        Assert.Equal(swing, monster.NextSwingMs);
        Assert.False(await fight.HasPendingAsync(monster));
        await fight.AdvanceAsync(TickMs);
        Assert.True(monster.Moving);
    }

    [Theory]
    [InlineData(Victim.Player)]
    [InlineData(Victim.TowerPet)]
    [InlineData(Victim.Companion)]
    public async Task DeadSourceCannotLandItsPendingSwing(Victim kind)
    {
        await using var fight = await Fight.StartAsync(kind);
        var (monster, _) = await fight.EngageAsync(kind);
        await fight.AdvanceAsync(FirstSwingMs);
        Assert.True(await fight.HasPendingAsync(monster));
        await fight.KillSourceAsync(monster);
        await fight.AdvanceAsync(ImpactMs);
        Assert.Equal(LastingHp, await fight.ReadHpAsync());
        Assert.False(await fight.HasPendingAsync(monster));
        Assert.False(await fight.HasHitAsync(monster));
    }

    [Theory]
    [InlineData(Victim.Player)]
    [InlineData(Victim.TowerPet)]
    [InlineData(Victim.Companion)]
    public async Task ATargetThatStepsAwayBeforeImpactKeepsItsHp(Victim kind)
    {
        await using var fight = await Fight.StartAsync(kind);
        var (monster, _) = await fight.EngageAsync(kind);
        await fight.AdvanceAsync(FirstSwingMs);
        Assert.True(await fight.HasPendingAsync(monster));
        await fight.StepAwayAsync(monster);
        await fight.AdvanceAsync(ImpactMs);
        Assert.Equal(LastingHp, await fight.ReadHpAsync());
        Assert.False(await fight.HasPendingAsync(monster));
        Assert.False(await fight.HasHitAsync(monster));
    }

    [Fact]
    public async Task ValidImpactStillHitsTheOriginalPlayerAfterThreatChanges()
    {
        await using var fight = await Fight.StartAsync(Victim.Player);
        await using var other = await fight.JoinPlayerAsync();
        var (monster, targetId) = await fight.EngageAsync(Victim.Player);
        await fight.AdvanceAsync(FirstSwingMs);
        await fight.ChangeThreatAsync(monster, other);
        await fight.AdvanceAsync(ImpactMs);
        var hit = await fight.HitAsync(monster);
        Assert.Equal(targetId, Assert.Single(hit.Dsts).DstID);
        Assert.Equal(LastingHp - SwingDamage, await fight.ReadHpAsync());
    }

    [Theory]
    [InlineData(Victim.Player, false)]
    [InlineData(Victim.Player, true)]
    [InlineData(Victim.TowerPet, false)]
    [InlineData(Victim.TowerPet, true)]
    [InlineData(Victim.Companion, false)]
    [InlineData(Victim.Companion, true)]
    public async Task RemovedSourceSwingDrainsWithoutDamage(Victim kind, bool readd)
    {
        await using var fight = await Fight.StartAsync(kind);
        var (monster, _) = await fight.EngageAsync(kind);
        long hp = await fight.ReadHpAsync();
        await fight.AdvanceAsync(FirstSwingMs);
        Assert.True(await fight.HasPendingAsync(monster));
        await fight.RemoveSourceAsync(monster, readd);
        await fight.AdvanceAsync(ImpactMs);
        Assert.Equal(hp, await fight.ReadHpAsync());
        Assert.False(await fight.HasPendingAsync(monster));
        Assert.False(await fight.HasHitAsync(monster));
    }

    [Theory]
    [InlineData(Victim.TowerPet)]
    [InlineData(Victim.Companion)]
    public async Task ReaddedVictimDoesNotInheritAnOldSwing(Victim kind)
    {
        await using var fight = await Fight.StartAsync(kind);
        var (monster, _) = await fight.EngageAsync(kind);
        long hp = await fight.ReadHpAsync();
        await fight.AdvanceAsync(FirstSwingMs);
        Assert.True(await fight.HasPendingAsync(monster));
        await fight.ReaddVictimAsync(monster);
        await fight.AdvanceAsync(ImpactMs);
        Assert.Equal(hp, await fight.ReadHpAsync());
        Assert.False(await fight.HasPendingAsync(monster));
        Assert.False(await fight.HasHitAsync(monster));
    }

    [Fact]
    public async Task ReplacementWithTheSameUidOnlyLandsItsOwnSwing()
    {
        await using var fight = await Fight.StartAsync(Victim.Player);
        var (monster, targetId) = await fight.EngageAsync(Victim.Player);
        await fight.AdvanceAsync(FirstSwingMs);
        Assert.True(await fight.HasPendingAsync(monster));
        var replacement = await fight.ReplaceSourceAsync(monster);
        await fight.AdvanceAsync(FirstSwingMs);
        await fight.AdvanceAsync(ImpactMs - FirstSwingMs);
        Assert.Equal(LastingHp, await fight.ReadHpAsync());
        Assert.False(await fight.HasHitAsync(monster));
        await fight.AdvanceAsync(FirstSwingMs);
        var hit = await fight.HitAsync(replacement);
        Assert.Equal(targetId, Assert.Single(hit.Dsts).DstID);
        Assert.Equal(LastingHp - SwingDamage, await fight.ReadHpAsync());
    }

    [Fact]
    public async Task APrivateRuntimeCanRetireWithANonOwningSwingStillPending()
    {
        await using var fight = await Fight.StartAsync(Victim.TowerPet);
        var (monster, _) = await fight.EngageAsync(Victim.TowerPet);
        await fight.AdvanceAsync(FirstSwingMs);
        Assert.True(await fight.HasPendingAsync(monster));
        await fight.RetireRoomAsync();
        await fight.AdvanceAsync(ImpactMs);
        Assert.False(await fight.HasPendingAsync(monster));
        Assert.Equal(LastingHp, await fight.ReadHpAsync());
        Assert.False(await fight.HasHitAsync(monster));
    }

    [Fact]
    public async Task RetiringOneHostActorDoesNotCancelASecondHostsSwing()
    {
        await using var first = await Fight.StartAsync(Victim.Player);
        await using var second = await Fight.StartAsync(Victim.Player);
        var (retiring, _) = await first.EngageAsync(Victim.Player);
        var (acting, targetId) = await second.EngageAsync(Victim.Player);
        Assert.Equal(retiring.Uid, acting.Uid);
        await first.AdvanceAsync(FirstSwingMs);
        await second.AdvanceAsync(FirstSwingMs);
        await first.RemoveSourceAsync(retiring, readd: true);
        await first.AdvanceAsync(ImpactMs);
        await second.AdvanceAsync(ImpactMs);
        Assert.Equal(LastingHp, await first.ReadHpAsync());
        var hit = await second.HitAsync(acting);
        Assert.Equal(targetId, Assert.Single(hit.Dsts).DstID);
        Assert.Equal(LastingHp - SwingDamage, await second.ReadHpAsync());
    }

    [Fact]
    public async Task RemovedSourceCannotCommitAfterAnAwaitedDamageAdjustment()
    {
        await using var fight = await Fight.StartAsync(Victim.Player);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await fight.PauseDamageAsync(entered, resume);
        var (monster, _) = await fight.EngageAsync(Victim.Player);
        try
        {
            await fight.AdvanceAsync(FirstSwingMs);
            await fight.SetBusyAsync(monster, long.MaxValue);
            await fight.AdvanceAsync(ImpactMs);
            await entered.Task.WaitAsync(TestServer.DefaultWait);
            await fight.RemoveSourceAsync(monster, readd: true);
        }
        finally
        {
            resume.TrySetResult();
        }
        await fight.WaitForImpactsAsync(monster);
        Assert.Equal(LastingHp, await fight.ReadHpAsync());
        Assert.False(await fight.HasHitAsync(monster));
    }

    private sealed class Fight(TestServer server, BotClient bot, GameSession player, string? petFixture) : IAsyncDisposable
    {
        private InstanceService.Room? _room;
        private CompanionUnit? _companion;
        private TowerPetUnit? _pet;

        public GameLoop Loop => server.Loop;
        public float TargetX => _companion?.X ?? _pet?.X ?? player.Position.X;
        public float TargetZ => _companion?.Z ?? _pet?.Z ?? player.Position.Z;
        private World World => server.Service<World>();
        private MonsterService Monsters => server.Service<MonsterService>();
        private CombatService Combat => server.Service<CombatService>();

        public static async Task<Fight> StartAsync(Victim kind)
        {
            string? petFixture = kind == Victim.TowerPet ? CopyPetFixture() : null;
            var server = await TestServer.StartSyntheticAsync(o => o.GameDataDir = petFixture ?? SyntheticData.Dir, TestServer.CreateFakeClock());
            var bot = await server.InWorldAsync("SwingTarget");
            var player = server.Service<SessionRegistry>().All().Single(s => s.Role != null);
            var fight = new Fight(server, bot, player, petFixture);
            await server.OnLoopAsync(async () =>
            {
                var characters = server.Service<CharacterService>();
                characters.MatchAttributes = _ => [(AttributeId.MaxHp, LastingHp)];
                player.CurrentHp = LastingHp;
                await characters.RefreshStatsAsync(player);
            });
            if (kind == Victim.TowerPet) await fight.EnterRoomAsync();
            return fight;
        }

        private static string CopyPetFixture()
        {
            string root = Directory.CreateTempSubdirectory("ro3emu-swing-pet-").FullName;
            foreach (string file in Directory.EnumerateFiles(SyntheticData.Dir, "*", SearchOption.AllDirectories))
            {
                string dest = Path.Combine(root, Path.GetRelativePath(SyntheticData.Dir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest);
            }
            string config = Path.Combine(root, "config");
            string npcPath = Path.Combine(config, "NPCConfig.json");
            var npcs = JsonNode.Parse(File.ReadAllText(npcPath))?.AsObject() ?? throw new InvalidOperationException();
            npcs["1981234"] = JsonNode.Parse("""{ "_iID": 1981234, "_iNPCType": 7, "_iAttributeVariated": 901, "_iCamp": 1 }""");
            File.WriteAllText(npcPath, npcs.ToJsonString());
            File.WriteAllText(Path.Combine(config, "PetBaseConfig.json"), """{ "792341": { "_iID": 792341, "_iMonster": 1981234 } }""");
            File.WriteAllText(Path.Combine(config, "PetStarConfig.json"), """{ "1": { "_iPetID": 792341, "_iStar": 1, "_iBaseAttr": 10000 } }""");
            string attrsPath = Path.Combine(config, "AttriMonsterConfig.json");
            var attrs = JsonNode.Parse(File.ReadAllText(attrsPath))?.AsObject() ?? throw new InvalidOperationException();
            attrs["901001"] = JsonNode.Parse("""{ "_iID": 901001, "_kAttri": [[101, 10000]] }""");
            File.WriteAllText(attrsPath, attrs.ToJsonString());
            return root;
        }

        private async Task EnterRoomAsync()
        {
            var instances = server.Service<InstanceService>();
            var room = await server.OnLoopAsync(() => Task.FromResult(instances.Create(player.SceneEntry, [player])));
            _room = room;
            Assert.True(await server.OnLoopAsync(() => instances.EnterAsync(room, player, reason: 3)));
            await bot.Inbox.WaitAsync(e => e.IsGame(MsgId.SwitchSceneLine) && SwitchSceneLineResp.Parser.ParseFrom(e.Body).SceneID == room.Id,
                TestServer.DefaultWait);
            using var ready = bot.Inbox.Expect(e => e.IsGame(MsgId.EntitySelf));
            await bot.SendGameAsync(MsgId.SceneLoaded, new SceneLoadedReq { SceneId = room.SceneEntry });
            await ready.WaitAsync(TestServer.DefaultWait);
            await server.OnLoopAsync(() =>
            {
                player.Instances.TowerAttempt = new TowerService.Attempt
                {
                    Room = room, Floor = default, SeasonId = 1, PlayBook = 1, Spawns = [], Loaded = true,
                };
            });
        }

        public Task<(MonsterUnit Monster, long TargetId)> EngageAsync(Victim kind, float offset = 2) => server.OnLoopAsync(async () =>
        {
            var template = Monsters.Template(Npc) ?? throw new InvalidOperationException("Missing fixture monster.");
            template = template with
            {
                Aggressive = false,
                RoamDistance = 0,
                SurroundDistance = 0,
                LeashDistance = 20,
                SpeedCm = 200,
                NormalSkill = 0,
                Atk = SwingDamage,
                AttackRange = 3,
                HitPointSeconds = ImpactMs / 1000f,
                SwingIntervalMs = IntervalMs,
            };
            var p = player.Position;
            var at = new MapPoint(p.X + offset, p.Y, p.Z + 1, 0);
            var monster = _room is { } room
                ? await server.Service<InstanceService>().SpawnAsync(room, Npc, at, customTemplate: template)
                : await Monsters.SpawnSingleAsync(player.RuntimeMap, Npc, at, customTemplate: template);
            Assert.NotNull(monster);
            return (monster, await EngageTargetAsync(monster, kind, template));
        });

        private async Task<long> EngageTargetAsync(MonsterUnit monster, Victim kind, MonsterTemplate template)
        {
            var p = player.Position;
            if (kind == Victim.Companion)
            {
                var kit = new CompanionUnit.Kit(Npc, template with { Camp = CompanionUnit.PlayerCamp, MaxHp = LastingHp }, [], 0, 100, 0, 0, 0);
                _companion = new CompanionUnit(kit, World, Combat)
                {
                    Uid = CompanionUnit.UidBase + 1, RuntimeMap = player.RuntimeMap, SceneEntry = player.SceneEntry,
                    Point = 1, X = p.X, Y = p.Y, Z = p.Z, HomeX = p.X, HomeZ = p.Z, Credit = () => player, Fell = _ => Task.CompletedTask,
                };
                await World.AddUnitAsync(_companion);
                Monsters.Engage(monster, _companion);
                return _companion.Uid;
            }
            if (kind == Victim.TowerPet)
            {
                var owned = new DBPetInfo();
                owned.ListPet.Add(PetId, new PetData { PetId = PetId, Level = 1, Star = 1 });
                _pet = TowerPetUnit.Create(server.Service<GameData>(), owned, player, World, Monsters, Combat,
                    TowerPetUnit.UidBase + 1, PetId, player.InstanceId, p.X, p.Y, p.Z);
                Assert.NotNull(_pet);
                var room = _room ?? throw new InvalidOperationException("Missing tower room.");
                Assert.True(await server.Service<InstanceService>().AddPropAsync(room, _pet));
                (player.Instances.TowerAttempt ?? throw new InvalidOperationException()).Pets.Add(_pet);
                Monsters.Engage(monster, _pet);
                return _pet.Uid;
            }
            Monsters.Engage(monster, player);
            return player.Role?.Id ?? throw new InvalidOperationException("No fixture role.");
        }

        public Task SetBusyAsync(MonsterUnit monster, long until) => server.OnLoopAsync(() => { monster.BusyUntilMs = until; });

        public Task SetTowerPetRegisteredAsync(bool registered) => server.OnLoopAsync(() =>
        {
            var pet = _pet ?? throw new InvalidOperationException("Missing fixture pet.");
            var attempt = player.Instances.TowerAttempt ?? throw new InvalidOperationException("Missing fixture tower attempt.");
            if (registered) attempt.Pets.Add(pet);
            else Assert.True(attempt.Pets.Remove(pet));
        });

        public Task<BotClient> JoinPlayerAsync() => server.InWorldAsync("SwingBystander");

        public Task ChangeThreatAsync(MonsterUnit monster, BotClient other) => server.OnLoopAsync(() =>
        {
            var session = server.Service<SessionRegistry>().All().Single(s => s.Account == other.Account);
            Monsters.AddHatred(monster, session, 10_000);
            Assert.Same(session, monster.Target);
        });

        public Task KillSourceAsync(MonsterUnit monster) => server.OnLoopAsync(() => Monsters.KillAsync(monster));

        public Task StepAwayAsync(MonsterUnit monster) => server.OnLoopAsync(() =>
        {
            monster.BusyUntilMs = long.MaxValue;
            if (_companion != null) _companion.X -= 6;
            else if (_pet != null) _pet.X -= 6;
            else player.Position.X -= 6;
        });

        public Task RemoveSourceAsync(MonsterUnit monster, bool readd) => server.OnLoopAsync(async () =>
        {
            monster.BusyUntilMs = long.MaxValue;
            await World.RemoveUnitAsync(monster);
            if (readd) await World.AddUnitAsync(monster);
        });

        public Task<MonsterUnit> ReplaceSourceAsync(MonsterUnit monster) => server.OnLoopAsync(async () =>
        {
            await World.RemoveUnitAsync(monster);
            var replacement = new MonsterUnit
            {
                Uid = monster.Uid, SceneEntry = monster.SceneEntry, RuntimeMap = monster.RuntimeMap,
                X = monster.X, Y = monster.Y, Z = monster.Z, Template = monster.Template, Hp = monster.Template.MaxHp,
                Group = monster.Group, Home = monster.Home, Brain = Monsters,
            };
            await World.AddUnitAsync(replacement);
            Monsters.Engage(replacement, player);
            return replacement;
        });

        public Task RetireRoomAsync() => server.OnLoopAsync(async () =>
        {
            var room = _room ?? throw new InvalidOperationException("Missing tower room.");
            await RemoveRoomMemberAsync(room);
        });

        private async Task RemoveRoomMemberAsync(InstanceService.Room room)
        {
            var instances = server.Service<InstanceService>();
            await instances.AbandonAsync(room, player);
            Assert.True(room.IsClosed);
            Assert.Null(instances.Find(room.Id));
        }

        public Task ReaddVictimAsync(MonsterUnit monster) => server.OnLoopAsync(async () =>
        {
            var victim = (WorldUnit?)_pet ?? _companion ?? throw new InvalidOperationException();
            monster.BusyUntilMs = long.MaxValue;
            await World.RemoveUnitAsync(victim);
            await World.AddUnitAsync(victim);
        });

        public Task PauseDamageAsync(TaskCompletionSource entered, TaskCompletionSource resume) => server.OnLoopAsync(() =>
        {
            Combat.IncomingDamageAdjusters.Subscribe(async (_, _, _, damage) =>
            {
                entered.TrySetResult();
                await resume.Task;
                return damage;
            });
        });

        public async Task WaitForImpactsAsync(MonsterUnit monster)
        {
            using var timeout = new CancellationTokenSource(TestServer.DefaultWait);
            using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
            while (await HasPendingAsync(monster))
                await poll.WaitForNextTickAsync(timeout.Token);
        }

        public async Task<bool> HasHitAsync(MonsterUnit monster)
        {
            // The game-channel fence arrives after any hit already sent by the loop.
            var role = player.Role ?? throw new InvalidOperationException();
            using var fence = bot.Inbox.Expect(e => e.IsGame(CharacterService.AoiAttrChange)
                && AOIAttrChange.Parser.ParseFrom(e.Body).EntityUuid == (ulong)role.Id);
            await server.OnLoopAsync(() => server.Service<CharacterService>().SetHpSpAsync(player, null, null));
            await fence.WaitAsync(TestServer.DefaultWait);
            return bot.Inbox.Snapshot().Any(e => IsHitFrom(e, monster));
        }

        private static bool IsHitFrom(BotEvent e, MonsterUnit monster) => e.IsGame(CombatService.SkillHit)
            && SkillHitInfo.Parser.ParseFrom(e.Body).SrcID == monster.Uid;

        public Task<long> ReadHpAsync() => server.OnLoopAsync(() =>
            Task.FromResult(_companion?.Hp ?? _pet?.Hp ?? player.CurrentHp ?? server.Service<CharacterService>().Stats(player)[AttributeId.Hp]));

        public Task<bool> HasPendingAsync(MonsterUnit monster) => server.OnLoopAsync(() =>
            Task.FromResult(Combat.HasPendingMapWork(monster.RuntimeMap)));

        public Task AdvanceAsync(int ms) => server.AdvanceAsync(TimeSpan.FromMilliseconds(ms));

        public async Task<SkillHitInfo> HitAsync(MonsterUnit monster)
        {
            var evt = await bot.Inbox.WaitAsync(e => IsHitFrom(e, monster), TestServer.DefaultWait);
            return SkillHitInfo.Parser.ParseFrom(evt.Body);
        }

        public async Task<UseInSkillInfo> TimelineAsync(MonsterUnit monster)
        {
            var evt = await bot.Inbox.WaitAsync(e => e.IsGame(CombatService.UseInSkill)
                && UseInSkillInfo.Parser.ParseFrom(e.Body).SrcID == monster.Uid, TestServer.DefaultWait);
            return UseInSkillInfo.Parser.ParseFrom(evt.Body);
        }

        public async ValueTask DisposeAsync()
        {
            await bot.DisposeAsync();
            await server.DisposeAsync();
            if (petFixture != null) Directory.Delete(petFixture, recursive: true);
        }
    }
}

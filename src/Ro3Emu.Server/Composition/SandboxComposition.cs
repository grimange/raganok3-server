using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Micro;

namespace Ro3Emu.Server;

/// <summary>CRF-3 gameplay owners. Constructing a feature can subscribe to scene, combat and clock events,
/// so the desktop registers its producers before DI builds the graph and never imports the standard feature modules.</summary>
internal static class SandboxComposition
{
    internal static void AddGameplay(IServiceCollection services)
    {
        CombatComposition.AddCombat(services);
        void Role<T>() where T : class, IRoleLifecycle
        {
            services.AddSingleton<T>();
            services.AddSingleton<IRoleLifecycle>(sp => sp.GetRequiredService<T>());
        }
        Role<CharacterService>();
        Role<FunctionService>();
        Role<GuideService>();
        Role<SkillService>();
        Role<TaskService>();
        Role<InstanceService>();
        services.AddSingleton<TeamService>();
        Role<DailyActivityService>();
        services.AddSingleton<ICombatRule>(sp => sp.GetRequiredService<TeamService>());
        services.AddSingleton<BagSortAdmission>(pack => pack == Romsg.PackType.Item);
        services.AddSingleton<CharacterInventoryService>();
        services.AddSingleton<CharacterStatsService>();
        services.AddSingleton<KillBagSync>();
        services.AddSingleton<PassiveSkills>();
        services.AddSingleton<StealthEffects>();
        services.AddSingleton<RewardService>();
        services.AddSingleton<CrfQuestService>();
        services.AddSingleton<CrfActionService>();
        services.AddSingleton<CrfWorkshopService>();
        services.AddSingleton<CrfEncounterService>();
        services.AddSingleton<CrfDungeonService>();
        services.AddSingleton<DungeonObligationStore>();
        services.AddSingleton<ShopService>();
        Role<CrfShopLifecycle>();
        services.AddSingleton<SeasonService>();
        services.AddSingleton<TestingSwitches>();
        services.AddSingleton<ActivityClock>();
        services.AddSingleton<TimedTodoSchedule>();
        services.AddSingleton<Game.MailService>();
        services.AddSingleton<ChatService>();
        services.AddSingleton<FeedbackService>();
        services.AddSingleton<ChatFloodGuard>();
        services.AddSingleton<FriendStore>();
        services.AddSingleton<GuildStore>();
        services.AddSingleton<AuctionStore>();
        services.AddSingleton<NightCycleService>();
    }

    internal static void AddTickers(IServiceProvider services, GameLoop loop)
    {
        void Add<T>() where T : class, IGameTicker => loop.Add(services.GetRequiredService<T>());
        Add<Deadlines>();
        Add<MonsterService>();
        Add<BuffService>();
        Add<CombatService>();
        Add<StealthEffects>();
        Add<PassiveSkills>();
        Add<TeamService>();
        Add<DailyActivityService>();
        Add<KillBagSync>();
        Add<WorldCoreService>();
        Add<NightCycleService>();
        Add<CrfShopLifecycle>();
        var encounters = services.GetRequiredService<CrfEncounterService>();
        if (encounters.HasDefinitions) loop.Add(encounters);
        if (services.GetRequiredService<CrfActionService>().HasDungeons) Add<CrfDungeonService>();
        Add<Game.Persistence.PositionPersistence>();
        Add<Game.Persistence.SettingsPersistence>();
        Add<Diagnostics.SessionCensus>();
    }

    internal static void WireGameplay(WebApplication app)
    {
        var services = app.Services;
        var quests = services.GetRequiredService<CrfQuestService>();
        var rewards = services.GetRequiredService<RewardService>();
        rewards.CrfQuests = quests;
        rewards.CrfEncounters = services.GetRequiredService<CrfEncounterService>();
        var dungeons = services.GetRequiredService<CrfDungeonService>();
        rewards.CrfDungeons = dungeons;
        services.GetRequiredService<CombatService>().PlayerDefeated.Subscribe(dungeons.OnPlayerDefeated);
        services.GetRequiredService<ReconnectService>().RequiresFreshLogin = dungeons.RequiresFreshLogin;
        services.GetRequiredService<Game.Ownership.RoleHandover>().Beginning += dungeons.OnRoleHandover;
        var scene = services.GetRequiredService<SceneService>();
        scene.AfterLoaded.Subscribe(dungeons.ScheduleDeliveryAsync);
        scene.CrfInstances = services.GetRequiredService<InstanceService>();
        scene.CrfQuests = quests;
        services.GetRequiredService<SkillService>().UseCrfPlans = true;
        var actions = services.GetRequiredService<CrfActionService>();
        scene.CrfActions = actions;
        services.GetRequiredService<ShopService>().CrfActions = actions;
        CombatComposition.WireCombat(app);
        services.GetRequiredService<WorldCoreService>().WireWorldHooks(
            services.GetRequiredService<MonsterService>(), services.GetRequiredService<ChatService>());
        services.GetRequiredService<SkillService>().Learned.Subscribe(services.GetRequiredService<CharacterService>().NotifyCareerCapacityAsync);
        CoreComposition.WireReconnectAndCrypto(app);
        services.GetRequiredService<PassiveSkills>();
        services.GetRequiredService<StealthEffects>();
    }
}

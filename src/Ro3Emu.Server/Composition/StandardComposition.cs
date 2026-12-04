namespace Ro3Emu.Server;

internal static class StandardComposition
{
    internal static void AddGameplay(IServiceCollection services, ServerOptions options)
    {
        CharacterComposition.AddCharacter(services);
        CombatComposition.AddCombat(services);
        ActivitiesComposition.AddActivities(services);
        GuildComposition.AddGuild(services);
        MarketComposition.AddMarket(services, options);
        DungeonComposition.AddDungeon(services);
        TerritoryComposition.AddTerritory(services);
        SocialComposition.AddSocial(services, options);
        services.AddSingleton<Game.CombatGmCommands>();
    }

    internal static void WireFeatures(WebApplication app)
    {
        CharacterComposition.WireCharacterHooks(app);
        ActivitiesComposition.WireActivities(app);
        GuildComposition.WireGuildEvents(app);
        CharacterComposition.WireWildAfk(app);
        SocialComposition.WireTeamService(app);
        ActivitiesComposition.WireMvp(app);
        TerritoryComposition.WireTerritoryCore(app);
        GuildComposition.WireGuildLeague(app);
        CombatComposition.WireCombat(app);
        CoreComposition.WireWorld(app);
        CharacterComposition.WireCharacterTaskHooks(app);
        DungeonComposition.WireDungeonTaskHooks(app);
        GuildComposition.WireGuildTaskHooks(app);
        TerritoryComposition.WireTerritoryTaskHooks(app);
        DungeonComposition.WireDungeonRunAndTowerTaskHooks(app);
        CharacterComposition.WireCharacterProgressionTaskHooks(app);
        ActivitiesComposition.WireActivityTaskHooks(app);
        GuildComposition.WireGuildSocialHooks(app);
        MarketComposition.WireMarketTaskHooks(app);
        SocialComposition.WireSocialTaskAndAchievementHooks(app);
        CharacterComposition.WireCharacterMountTaskHook(app);
        CoreComposition.WireReconnectAndCrypto(app);
        CharacterComposition.WireCharacterEffects(app);
    }

    internal static void RegisterGmModules(WebApplication app)
    {
        CoreComposition.RegisterWorldGm(app);
        CharacterComposition.RegisterCharacterGm(app);
        CombatComposition.RegisterCombatGm(app);
        ActivitiesComposition.RegisterActivitiesGm(app);
        GuildComposition.RegisterGuildGm(app);
        MarketComposition.RegisterMarketGm(app);
        DungeonComposition.RegisterDungeonGm(app);
        TerritoryComposition.RegisterTerritoryGm(app);
        SocialComposition.RegisterSocialGm(app);
    }
}

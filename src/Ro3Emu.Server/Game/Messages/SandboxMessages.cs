using Romsg;
using Ro3Emu.Server.Game.Messaging;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

/// <summary>Ordinary inventory, skill loadout, movement and public travel on either profile.</summary>
public sealed class PublicGameplayMessages(CharacterService character, SkillService skills, GuideService guides,
    World world, CombatService combat, SceneService scene) : IMessageModule
{
    public void Map(MessageRoutes routes)
    {
        routes.Map<ArrangeItemReq>(CharacterService.PackItems, "character", RouteAdmission.Role, character.SortAsync);
        routes.Map<SwitchPlanReq>(SkillService.SwitchPlan, "skills", RouteAdmission.Role, skills.SwitchPlanAsync);
        routes.Map<SkillPlanChangeNameReq>(SkillService.RenamePlan, "skills", RouteAdmission.Role, skills.RenamePlanAsync);
        routes.Map<SkillGrowthSkillPlanUpdateReq>(SkillService.PlanUpdate, "skills", RouteAdmission.Role, skills.PlanUpdateAsync);
        routes.Map<SkillQueueUpdateReq>(SkillService.QueueUpdate, "skills", RouteAdmission.Role, skills.QueueUpdateAsync);
        routes.Map<UpdateGuideReq>(GuideService.UpdateGuide, "guides", RouteAdmission.Role, guides.UpdateAsync);
        routes.Map<ChangeFaceReq>(MsgId.ChangeFace, "world", RouteAdmission.Role, async (session, req) =>
        {
            if (session.Role != null)
            {
                session.Face = req.Angle;
                await world.TurnAsync(session, session.Face);
            }
        });
        routes.Map<LockEnemyReq>(CombatService.LockEnemy, "combat", RouteAdmission.Role, combat.Lock);
        // Like 31102: InterruptAsync takes its own role admission after landing a shown hit outside it.
        routes.Map<SkillInterruptReq>(CombatService.SkillInterrupt, "combat", RouteAdmission.Economic, combat.InterruptAsync);
        routes.Map<GetSceneLineInfoReq>(MsgId.SceneLineInfo, "scene", RouteAdmission.Role, scene.LineInfoAsync);
        routes.Map<SwitchSceneLineReq>(MsgId.SwitchSceneLine, "scene", RouteAdmission.Default, scene.SwitchLineAsync);
        routes.Map<SceneTeleportReq>(SceneService.SceneTeleport, "scene", RouteAdmission.Role, scene.SceneTeleportAsync);
    }
}

/// <summary>On the desktop the shared cast, revive, guide and NPC requests have only their ordinary owners.</summary>
internal sealed class SandboxMessages(CombatService combat, GuideService guides, SceneService scene, ShopService shops,
    CrfDungeonService dungeons, TeamService teams) : IMessageModule
{
    public void Map(MessageRoutes routes)
    {
        PartyMessages.Map(routes, teams);
        routes.Map(DungeonService.Leave, "crf-dungeon", RouteAdmission.Runtime, dungeons.LeaveRequestAsync);
        routes.Map<CastSkillReq>(CombatService.UseSkill, "combat", RouteAdmission.Economic, combat.CastAsync);
        routes.Map<EntityReliveReq>(CombatService.Relive, "combat", RouteAdmission.Role, combat.ReviveAsync);
        routes.Map<ClientCompleteGuideReq>(GuideService.CompleteGuide, "guides", RouteAdmission.Role, guides.CompleteAsync);
        routes.Map<NpcInteractionReq>(SceneService.NpcInteraction, "scene", RouteAdmission.Role, scene.InteractAsync,
            economicWhen: (_, _, body) => scene.IsPartyDungeonSelection(NpcInteractionReq.Parser.ParseFrom(body.Span)));
        routes.Map<BuyCommodityReq>(ShopService.BuyCommodity, "shops", RouteAdmission.Role, shops.BuyAsync);
        routes.Map<BatchBuyCommodityReq>(ShopService.BatchBuyCommodity, "shops", RouteAdmission.Role, shops.BatchBuyAsync);
    }
}

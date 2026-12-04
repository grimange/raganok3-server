using Romsg;
using Ro3Emu.Server.Game.Messaging;

namespace Ro3Emu.Server.Game;

/// <summary>Original quest routes, administrative requests and feature stubs on the standard host.</summary>
public sealed class CoreMessages(
    ChatService chat,
    BuffService buffs,
    GmCommands gm,
    SceneService scene,
    TaskService tasks,
    DungeonService dungeons,
    Micro.RankService ranks) : IMessageModule
{
    private const uint EquipGetRank = 31470;
    private const string IgnoredReport = "dispatcher/ignored report";
    private const string EnterAreaOrigin = "dispatcher/31209";

    public void Map(MessageRoutes routes)
    {
        MapTasks(routes);
        MapStubs(routes);
        routes.Map<ClientRemoveBuffReq>(BuffService.ClientRemoveBuff, "buffs", RouteAdmission.Role, buffs.RemoveByRequestAsync);
        routes.Map<PlayerConfirmImmuneDeadReq>(BuffService.ImmuneDeathConfirm, "buffs", RouteAdmission.Default, buffs.ConfirmImmuneDeathAsync);
        routes.Map<GeneralGMProcReq>(GmCommands.GeneralProcGm, "gm", RouteAdmission.Default, gm.PanelAsync);
        // The menu's Feedback button (Ro3Emu.ClientHooks.FeedbackButton): the report text as UTF-8.
        routes.Map(FeedbackService.SubmitMsg, "feedback", RouteAdmission.Role, async (session, _, body) =>
        {
            if (session.Role == null) return;
            var text = System.Text.Encoding.UTF8.GetString(body.Span[..Math.Min(body.Length, 16 * 1024)]);
            await chat.Feedback.SubmitAsync(session, text, "button");
        });
    }

    private void MapTasks(MessageRoutes routes)
    {
        routes.Map<TaskResetReq>(TaskService.TaskReset, "tasks", RouteAdmission.Role, tasks.ResetAsync);
        routes.Map<TaskNpcChatReq>(TaskService.TaskNpcChat, "tasks", RouteAdmission.Role, tasks.NpcChatAsync);
        routes.Map<FinishPYDTaskReq>(TaskService.TaskFinishPyd, "tasks", RouteAdmission.Role, tasks.FinishPydAsync);
        routes.Map<SelectTaskQuestBranchReq>(TaskService.TaskSelectQuestBranch, "tasks", RouteAdmission.Role, tasks.SelectBranchAsync);
        routes.Map<LuckyTurnReq>(TaskService.TaskLuckyTurn, "tasks", RouteAdmission.Role, tasks.LuckyTurnAsync);
        routes.Map<TaskTrackTeleportReq>(TaskService.TaskTrackTeleport, "tasks", RouteAdmission.Default, tasks.TrackTeleportAsync);
        routes.Map<ClientNpcInteractReq>(SceneService.ClientNpcInteract, "tasks", RouteAdmission.Role, tasks.OnDialogAsync);
        routes.Map<ClientEnterAreaReq>(SceneService.ClientEnterArea, "tasks", RouteAdmission.Economic, EnterAreaAsync);
        routes.Map<TriggerTaskEventReq>(TaskService.TriggerTaskEvent, "tasks", RouteAdmission.Role, tasks.OnClientInteractAsync);
        routes.Map<PlotActingEndReq>(TaskService.PlotActingEnd, "tasks", RouteAdmission.Default, async (session, plotEnd) =>
        {
            await tasks.OnPlotEndAsync(session, plotEnd);
            await dungeons.PlotEndedAsync(session, plotEnd.PlotId); // a scripted scene's story
        });
        routes.Map<PlotActingTriggerReq>(DungeonService.PlotSceneEvent, "tasks", RouteAdmission.Default,
            (session, req) => dungeons.PlotEndedAsync(session, req.PlotId));
        routes.Map(SceneService.DialogueActionTrigger, "handler", RouteAdmission.Runtime, _ => { },
            runtimeOrigin: IgnoredReport);
        routes.Map(TaskService.ExitCutSceneState, "tasks", RouteAdmission.Default, tasks.ExitCutSceneAsync);
        routes.Map<TaskTrackReq>(TaskService.TaskTrack, "tasks", RouteAdmission.Role, tasks.TrackAsync);
        routes.Map(TaskService.GoodsStack, "tasks", RouteAdmission.Default, tasks.GoodsStackAsync);
        routes.Map<TaskFollowReq>(TaskService.TaskFollow, "tasks", RouteAdmission.Role, tasks.FollowAsync);
        routes.Map<TaskAcceptReq>(TaskService.TaskAccept, "tasks", RouteAdmission.Role, tasks.AcceptAsync);
        routes.Map<TaskDeliveryReq>(TaskService.TaskDelivery, "tasks", RouteAdmission.Role, tasks.DeliverAsync);
        routes.Map<TaskGiveUpReq>(TaskService.TaskGiveUp, "tasks", RouteAdmission.Role, tasks.GiveUpAsync);
    }

    /// <summary>
    /// 31209. An ordinary quest area report changes only this role, so it takes the role's admission instead of the
    /// realm. A region whose first action is server-hosted (613 EnterDungeon_Sever) enters a story dungeon and may
    /// bring the party, so it classifies the region before mutating quest state and runs quest progress, the region
    /// check and dungeon entry together under the realm. The test runs again under the role admission, because a
    /// queued operation can move the player into a hosted region meanwhile.
    /// </summary>
    private async Task EnterAreaAsync(GameSession session, ClientEnterAreaReq area)
    {
        if (session.Owners is not { } owners) { await EnterAreaCoreAsync(session, area); return; }
        if (session.Role is not { } role) return;
        bool handled = false;
        if (scene.ServerHostedRegion(session, area.AreaId) == null)
            await owners.RunSessionAsync(EnterAreaOrigin, [Ownership.ReservationKey.Role(role.Id)], session, async () =>
            {
                if (scene.ServerHostedRegion(session, area.AreaId) != null) return;
                handled = true;
                await tasks.OnAreaAsync(session, area);
            });
        if (!handled)
            await owners.RunSessionAsync(EnterAreaOrigin, [Ownership.ReservationKey.Realm], session,
                () => EnterAreaCoreAsync(session, area));
    }

    private async Task EnterAreaCoreAsync(GameSession session, ClientEnterAreaReq area)
    {
        await tasks.OnAreaAsync(session, area);
        if (scene.ServerHostedRegion(session, area.AreaId) is { } region)
            await dungeons.EnterFromRegionAsync(session, region);
    }

    private void MapStubs(MessageRoutes routes)
    {
        routes.Map(GuildChallengeService.Notify, "handler", RouteAdmission.Default, _ => { });
        routes.Map(WorldCoreService.TeleportObject, "handler", RouteAdmission.Default, (session, msgId, _) =>
        {
            if (scene.MovesOnSurface(session.SceneEntry)) return Task.CompletedTask;
            return WorldCoreService.ErrorAsync(session, msgId, ErrorCodes.Parameter);
        });
        routes.Map(LifeJobService.CheckCollect, "handler", RouteAdmission.Role,
            session => session.SendGameAsync(LifeJobService.CheckCollect, new CheckCanCollectNtf { Result = ErrorCodes.Parameter }));
        routes.Map(DungeonService.Result, "handler", RouteAdmission.Default, _ => { });
        routes.Map(DungeonService.ResultNotify, "handler", RouteAdmission.Default, _ => { });
        routes.Map(DungeonService.Event, "handler", RouteAdmission.Default, _ => { });
        routes.Map(DungeonService.AwardNotify, "handler", RouteAdmission.Default, _ => { });
        routes.Map(TowerService.Sweep, "handler", RouteAdmission.Role,
            session => session.SendGameAsync(TowerService.Sweep, new ClimTowerSweepRes { Result = ErrorCodes.FeatureUnavailable }));
        routes.Map(TowerService.End, "handler", RouteAdmission.Role, _ => { });
        routes.Map<WildAfkSaveChargeReq>(WildAfkService.SaveCharge, "handler", RouteAdmission.Default, (session, req) =>
        {
            if (session.Activities.WildAfk is { } state) state.PowerSaving = req.IsSaveCharge;
        });
        routes.Map(WildAfkService.OfflineReward, "handler", RouteAdmission.Default,
            session => session.SendGameAsync(WildAfkService.OfflineReward, new ReceiveOfflineRewardRsp { Result = ErrorCodes.AfkNoSummary }));
        routes.Map(WildAfkService.DungeonStart, "handler", RouteAdmission.Default,
            session => session.SendGameAsync(WildAfkService.DungeonStart, new AfkDungeonStartRsp { Result = ErrorCodes.FeatureUnavailable }));
        routes.Map<QueryEquipRankReq>(EquipGetRank, "handler", RouteAdmission.Role, async (session, rank) =>
        {
            await session.SendGameAsync(EquipGetRank, new QueryEquipRankRes
            {
                Rankid = rank.Rankid, Itemuid = rank.Itemuid,
                Rank = await ranks.EquipRankAsync(rank.Rankid, rank.Itemuid)
            });
        });
        routes.Map(AuctionService.Sync, "handler", RouteAdmission.Default, _ => { });
        routes.Map(AuctionService.Changed, "handler", RouteAdmission.Economic, _ => { });
        routes.Map(AuctionService.DungeonDone, "handler", RouteAdmission.Economic, _ => { });
        routes.Map(AuctionService.DungeonChanged, "handler", RouteAdmission.Economic, _ => { });
        routes.Map(AuctionService.HasAuto, "handler", RouteAdmission.Economic, _ => { });
        routes.Map(AuctionService.Reddot, "handler", RouteAdmission.Economic, _ => { });
    }
}

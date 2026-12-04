using Romsg;
using Ro3Emu.Server.Content;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

public sealed partial class SceneService
{
    internal CrfQuestService? CrfQuests { get; set; }

    internal static bool IsTravelInteraction(int id) => id is InteractPortal or InteractKafraTeleport;

    private async Task InteractCrfAsync(GameSession session, NpcInteractionReq request, WorldNpc npc, CrfNpcInput input)
    {
        var quests = CrfQuests;
        var command = quests?.Command(input.Action.Npc, request.InteractionId);
        var binding = command == null ? input : input with { InteractionId = request.InteractionId };
        var (result, action) = ResolveCrfAction(session, request, npc, binding);
        if (action != null) LogCrfAction(log, action.Npc.Pack, action.Npc.Id, action.Action);
        if (result == 0 && quests != null && command is { } questCommand)
        {
            var reply = await quests.ExecuteAsync(session, questCommand);
            result = reply.Result;
            if (result == 0) await SendCrfQuestNoticeAsync(session, reply);
        }
        await session.SendGameAsync(NpcInteraction, new NpcInteractionRsp { Result = result, Req = request });
    }

    private static Task SendCrfQuestNoticeAsync(GameSession session, CrfQuestReply reply)
    {
        string? status = reply.Progress switch
        {
            { Completed: true } => "Quest completed.",
            { } progress => FormattableString.Invariant($"Quest progress {progress.Kills}/{reply.KillCount}."),
            _ => null
        };
        string text = reply.Briefing == null ? status ?? "" : status == null ? reply.Briefing : reply.Briefing + "\n" + status;
        return session.SendGameAsync(MsgId.BroadcastNotify, new BroadCastNotify { Content = text });
    }

    // CRF action resolution validates the client adapter before dispatching the authored action.
    internal static (int Result, CrfNpcAction? Action) ResolveCrfAction(
        GameSession session, NpcInteractionReq request, WorldNpc npc, CrfNpcInput input)
    {
        if (session.Role == null || session.InstanceId != 0 || npc.SceneEntry != session.SceneEntry)
            return (ErrorCodes.NpcMissing, null);
        if (session.SceneLoading) return (ErrorCodes.SwitchingScenes, null);
        if (session.Dead) return (ErrorCodes.FeatureUnavailable, null);
        if (request.InteractionId != input.InteractionId || request.TargetSceneEntry != 0 || request.TargetScenePos != null
            || request.SceneConfigId != 0 && request.SceneConfigId != session.SceneEntry
            || request.Pos != null && !WorldCoreService.Finite(request.Pos))
            return (ErrorCodes.NpcParameter, null);

        // CRF requires speaking distance on the same floor, measured from the server's authoritative position.
        const float Range = 4f;
        float dx = session.Position.X - npc.X, dy = session.Position.Y - npc.Y, dz = session.Position.Z - npc.Z;
        return dx * dx + dy * dy + dz * dz <= Range * Range
            ? (0, input.Action)
            : (ErrorCodes.NpcTooFar, null);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Resolved CRF NPC action {Pack}/{Npc}/{Action}")]
    private static partial void LogCrfAction(ILogger logger, string pack, string npc, string action);
}

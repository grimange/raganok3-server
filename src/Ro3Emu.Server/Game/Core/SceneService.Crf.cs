using Romsg;
using Ro3Emu.Server.Content;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

public sealed partial class SceneService
{
    internal CrfQuestService? CrfQuests { get; set; }

    internal static bool IsTravelInteraction(int id) => id is InteractPortal or InteractKafraTeleport;

    internal Task CrfWalkedAsync(GameSession session)
    {
        if (CrfQuests is not { } quests || !quests.TracksExploration(session.SceneEntry)
            || session.RuntimeMap.Kind != RuntimeMapKind.PublicLine || WalkOnRide?.Invoke(session) == true
            || worldData.Map(session.SceneEntry)?.Nav is not { } nav) return Task.CompletedTask;
        var from = session.WorldState.PreviousPosition;
        var to = session.Position;
        if (from.X == to.X && from.Z == to.Z || WalkBridged?.Invoke(session, from, to) == true
            || nav.Layer(from.X, from.Y, from.Z) is not { } start || nav.Layer(to.X, to.Y, to.Z) is not { } end)
            return Task.CompletedTask;
        return quests.ExploreAsync(session, new Vec3 { X = from.X, Y = start.Height, Z = from.Z },
            new Vec3 { X = to.X, Y = end.Height, Z = to.Z });
    }

    private async Task InteractCrfAsync(GameSession session, NpcInteractionReq request, WorldNpc npc, CrfNpcInput input)
    {
        var quests = CrfQuests;
        var command = quests?.Command(input.Action.Npc, request.InteractionId);
        var binding = command == null ? input : input with { InteractionId = request.InteractionId };
        var (result, action) = ResolveCrfAction(session, request, npc, binding);
        if (action != null) LogCrfAction(log, action.Npc.Pack, action.Npc.Id, action.Action);
        if (result == 0 && quests != null && command is { } questCommand)
        {
            var reply = await quests.ExecuteAsync(session, questCommand, request.Timestamp);
            result = reply.Result;
            if (result == 0) await session.SendGameAsync(MsgId.BroadcastNotify, new BroadCastNotify { Content = reply.Notice ?? "" });
        }
        await session.SendGameAsync(NpcInteraction, new NpcInteractionRsp { Result = result, Req = request });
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

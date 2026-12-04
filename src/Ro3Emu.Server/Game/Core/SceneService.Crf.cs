using Romsg;
using Ro3Emu.Server.Content;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

public sealed partial class SceneService
{
    internal static bool IsTravelInteraction(int id) => id is InteractPortal or InteractKafraTeleport;

    private async Task InteractCrfAsync(GameSession session, NpcInteractionReq request, WorldNpc npc, CrfNpcInput input)
    {
        var (result, action) = ResolveCrfAction(session, request, npc, input);
        if (action != null) LogCrfAction(log, action.Npc.Pack, action.Npc.Id, action.Action);
        await session.SendGameAsync(NpcInteraction, new NpcInteractionRsp { Result = result, Req = request });
    }

    // CRF action resolution is read-only. The authored action is independent of the client interaction ID.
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

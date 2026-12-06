using Romsg;
using Ro3Emu.Server.Content;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

public sealed partial class SceneService
{
    internal CrfQuestService? CrfQuests { get; set; }
    internal CrfActionService? CrfActions { get; set; }
    internal InstanceService? CrfInstances { get; set; }

    private bool Sandbox => options.Value.StoryOptionalSpawnScene > 0;
    private bool InCrfRoom(GameSession session) => Sandbox && session.InstanceId != 0;

    private bool CanEnterCrfRoom(GameSession session, long scene, long id) =>
        CrfInstances?.Find(id) is { IsCrf: true } room && room.SceneEntry == scene && room.MemberFor(session) != null;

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

    internal bool IsPartyDungeonSelection(NpcInteractionReq request) =>
        worldData.Npc(request.NpcUid) is { CrfInput: { } input } && request.InteractionId != input.InteractionId
        && CrfActions?.Dialogue(input.Action.Npc) is { } dialogue
        && dialogue.ChoiceInputs.TryGetValue(request.InteractionId, out var choice)
        && CrfActionService.IsPartyChoice(dialogue, choice);

    private async Task InteractCrfAsync(GameSession session, NpcInteractionReq request, WorldNpc npc, CrfNpcInput input)
    {
        int result = await DispatchCrfAsync(session, request, npc, input);
        await session.SendGameAsync(NpcInteraction, new NpcInteractionRsp { Result = result, Req = request });
    }

    private async Task<int> DispatchCrfAsync(GameSession session, NpcInteractionReq request, WorldNpc npc, CrfNpcInput input)
    {
        int result = CrfActionService.CheckNpc(session, npc);
        if (result != 0 && result != ErrorCodes.NpcTooFar) return result;
        if (request.TargetSceneEntry != 0 || request.TargetScenePos != null
            || request.SceneConfigId != 0 && request.SceneConfigId != session.SceneEntry
            || request.Pos != null && !WorldCoreService.Finite(request.Pos)) return ErrorCodes.NpcParameter;

        bool open = request.InteractionId == input.InteractionId;
        if (CrfActions is { } actions && actions.Dialogue(input.Action.Npc) is { } dialogue)
        {
            if (open) return await SendDialogueAsync(session, actions, dialogue, new(npc.Uid));
            if (dialogue.ChoiceInputs.TryGetValue(request.InteractionId, out string? choice))
                return await SendDialogueAsync(session, actions, dialogue, new(npc.Uid, new(choice, request.Timestamp)),
                    CrfActionService.IsPartyChoice(dialogue, choice));
        }

        var quests = CrfQuests;
        var command = quests?.Command(input.Action.Npc, request.InteractionId);
        if (!open && command == null) return ErrorCodes.NpcParameter;
        if (result != 0) return result;
        var action = input.Action;
        LogCrfAction(log, action.Npc.Pack, action.Npc.Id, action.Action);
        if (quests != null && command is { } questCommand)
        {
            var reply = await quests.ExecuteAsync(session, questCommand, request.Timestamp);
            if (reply.Result == 0) await SendCrfNoticeAsync(session, reply.Notice ?? "");
            return reply.Result;
        }
        return 0;
    }

    // 32700 has no choice payload. The desktop notice supplies interaction IDs and an opaque timestamp token.
    private static async Task<int> SendDialogueAsync(GameSession session, CrfActionService actions, CrfDialogue dialogue, CrfActionRequest request, bool party = false)
    {
        var result = party ? await actions.ExecutePartyAsync(session, request) : await actions.ExecuteAsync(session, request);
        if (result.Dialogue is not { } view) return result.Error;
        List<string> lines = [view.Text];
        if (view.Offer != 0) lines.Add(FormattableString.Invariant($"Offer {view.Offer}."));
        foreach (var choice in view.Choices)
        {
            int id = dialogue.ChoiceInputs.Single(pair => pair.Value == choice.Id).Key;
            lines.Add(FormattableString.Invariant($"{choice.Id} [{id}]: {choice.Text}"));
            if (choice.Workshop is { } service)
            {
                string cost = string.Join(", ", service.Cost.Select(c => FormattableString.Invariant($"{c.Count} x {c.ItemId}")));
                string grant = service.Training is { } skill ? FormattableString.Invariant($"skill {skill.Group} rank {skill.Level}")
                    : FormattableString.Invariant($"{service.Output!.Count} x {service.Output.ItemId}");
                lines.Add($"Cost {cost} | Receive {grant}");
            }
        }
        if (result.Merchant is { } merchant)
        {
            lines.Add($"Merchant {merchant.Id.Qualified}.");
            foreach (var offer in merchant.Offers)
                lines.Add(FormattableString.Invariant($"Commodity {offer.CommodityId} | Currency {offer.CurrencyItemId} | Unit price {offer.UnitPrice}"));
        }
        await SendCrfNoticeAsync(session, string.Join('\n', lines));
        return result.Error;
    }

    private static Task SendCrfNoticeAsync(GameSession session, string content) =>
        session.SendGameAsync(MsgId.BroadcastNotify, new BroadCastNotify { Content = content });

    [LoggerMessage(Level = LogLevel.Information, Message = "Resolved CRF NPC action {Pack}/{Npc}/{Action}")]
    private static partial void LogCrfAction(ILogger logger, string pack, string npc, string action);
}

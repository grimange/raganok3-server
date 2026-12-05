using System.Security.Cryptography;
using Ro3Emu.Server.Content;
using Ro3Emu.Server.Game.Ownership;
using Ro3Emu.Server.Maps;
using Ro3Emu.Server.Net;

namespace Ro3Emu.Server.Game;

internal readonly record struct CrfActorContext(long RoleId, RuntimeMapKey Map, long SceneGeneration);
internal sealed record CrfActionSelection(string ChoiceId, long Offer);
internal sealed record CrfActionRequest(long NpcUid, CrfActionSelection? Selection = null);
internal enum CrfActionStatus { Refused, Observed, Committed }
internal enum CrfActionKind { ContinueDialogue, AcceptQuest, TurnInQuest }
internal sealed record CrfPermittedAction(string Id, string Text, CrfActionKind Kind, CrfContentId? Quest);
internal sealed record CrfDialogueView(CrfContentId Dialogue, string Node, string Text, long Offer, CrfPermittedAction[] Choices);
internal sealed record CrfActionResult(int Error, CrfActionStatus Status = CrfActionStatus.Refused, CrfDialogueView? Dialogue = null);

/// <summary>CRF NPC actions for an authenticated actor on the game loop under that actor's role reservation.</summary>
internal sealed partial class CrfActionService(WorldData world, OwnerRegistry owners, CrfQuestService quests, ILogger<CrfActionService> log)
{
    private sealed record Permitted(CrfDialogueChoice Choice, long Attempt);
    private sealed record Offer(long Token, CrfActorContext Actor, long NpcUid, string Entry,
        AttachmentLease? Attachment, IGameChannel Channel, Permitted[] Choices);
    private sealed record Evaluation(GameSession Session, int Level, Dictionary<string, CrfQuestProgress> Book);

    private readonly SessionSlot<Offer> _offer = new();
    private Dictionary<CrfContentId, CrfDialogue> _dialogues = [];

    internal void Publish(CrfDialogue[] dialogues) => _dialogues = dialogues.ToDictionary(d => d.Npc);
    internal CrfDialogue? Dialogue(CrfContentId npc) => _dialogues.GetValueOrDefault(npc);

    internal async Task<CrfActionResult> ExecuteAsync(GameSession session, CrfActionRequest request)
    {
        if (world.Npc(request.NpcUid) is not { CrfInput: { } input } npc || Dialogue(input.Action.Npc) is not { } dialogue)
            return new(ErrorCodes.NpcMissing);
        int error = CheckNpc(session, npc);
        if (error != 0) return new(error);
        if (session.Role is not { } role || !owners.IsCurrentAttachedTimer(session, session.Owner, session.Attachment) || session.TransportLost)
            return new(ErrorCodes.NpcMissing);
        var ownership = owners.Current ?? throw new InvalidOperationException("CRF actions require a role reservation.");
        ownership.AssertRole(role.Id);

        var actor = new CrfActorContext(role.Id, session.RuntimeMap, session.SceneGeneration);
        var channel = session.Channel;
        var attachment = session.Attachment;
        try
        {
            var book = await quests.ReadAsync(actor.RoleId);
            if (!owners.IsCurrentAttachedTimer(session, session.Owner, attachment) || session.TransportLost
                || session.Channel != channel || actor.Map != session.RuntimeMap || actor.SceneGeneration != session.SceneGeneration)
                return new(ErrorCodes.NpcMissing);
            error = CheckNpc(session, npc);
            if (error != 0 || session.Progress is not { } stats) return new(error != 0 ? error : ErrorCodes.TaskMissing);
            var state = new Evaluation(session, stats.Level, book);
            string entry = Entry(dialogue, state);
            return request.Selection is { } selection
                ? await SelectAsync(actor, npc, state, dialogue, entry, selection)
                : Present(actor, npc, state, dialogue, entry, entry, CrfActionStatus.Observed);
        }
        catch (Exception failure) when (CrfQuestService.IsQuestWriteFailure(failure))
        {
            LogFailure(log, actor.RoleId, failure);
            return new(ErrorCodes.Unknown);
        }
    }

    private async Task<CrfActionResult> SelectAsync(CrfActorContext actor, WorldNpc npc, Evaluation state,
        CrfDialogue dialogue, string entry, CrfActionSelection selection)
    {
        var session = state.Session;
        var offer = session.GetSlot(_offer);
        if (offer == null || offer.Token != selection.Offer || offer.Actor != actor || offer.NpcUid != npc.Uid
            || offer.Channel != session.Channel || offer.Attachment != session.Attachment)
            return new(ErrorCodes.NpcParameter);

        var allowed = Array.Find(offer.Choices, choice => choice.Choice.Id == selection.ChoiceId);
        if (allowed == null || offer.Entry != entry || Permit(state, allowed.Choice)?.Attempt != allowed.Attempt)
            return new(ErrorCodes.TaskRequirements);

        var status = CrfActionStatus.Observed;
        if (allowed.Choice.Action is { } action)
        {
            var reply = await quests.ExecuteOwnedAsync(session, actor.RoleId, state.Level, state.Book, action, allowed.Attempt);
            if (reply.Result != 0) return new(reply.Result);
            status = CrfActionStatus.Committed;
            if (!owners.IsCurrentAttachedTimer(session, session.Owner, offer.Attachment) || session.TransportLost
                || offer.Channel != session.Channel || actor.Map != session.RuntimeMap || actor.SceneGeneration != session.SceneGeneration)
                return new(0, status);
            entry = Entry(dialogue, state);
        }
        return Present(actor, npc, state, dialogue, entry, allowed.Choice.Next, status);
    }

    private CrfActionResult Present(CrfActorContext actor, WorldNpc npc, Evaluation state, CrfDialogue dialogue,
        string entry, string nodeId, CrfActionStatus status)
    {
        var node = dialogue.Nodes[nodeId];
        Permitted[] choices = [.. node.Choices.Select(choice => Permit(state, choice)).OfType<Permitted>()];
        long token = choices.Length == 0 ? 0 : NewToken();
        var session = state.Session;
        session.SetSlot(_offer, token == 0 ? null : new Offer(token, actor, npc.Uid, entry, session.Attachment, session.Channel, choices));
        return new(0, status, new(dialogue.Id, node.Id, node.Text, token, [.. choices.Select(c => Describe(c.Choice))]));
    }

    private static CrfPermittedAction Describe(CrfDialogueChoice choice) => new(choice.Id, choice.Text, choice.Action?.Command switch
    {
        CrfQuestCommand.Accept => CrfActionKind.AcceptQuest,
        CrfQuestCommand.TurnIn => CrfActionKind.TurnInQuest,
        _ => CrfActionKind.ContinueDialogue
    }, choice.Action?.Quest.Id);

    private string Entry(CrfDialogue dialogue, Evaluation state) => dialogue.Entries.First(entry => Matches(state, entry.When)).Node;

    private Permitted? Permit(Evaluation state, CrfDialogueChoice choice)
    {
        if (!Matches(state, choice.When)) return null;
        if (choice.Action == null) return new(choice, 0);
        return quests.DialogueAttempt(state.Session, state.Level, state.Book, choice.Action) is { } attempt ? new(choice, attempt) : null;
    }

    private bool Matches(Evaluation state, CrfDialogueCondition[] conditions) => conditions.All(condition => condition switch
    {
        CrfDialogueCondition.MinimumLevel minimum => state.Level >= minimum.Level,
        CrfDialogueCondition.Quest quest => quests.DialogueQuestMatches(state.Session, state.Level, state.Book, quest.Definition, quest.State),
        _ => false
    });

    private static long NewToken()
    {
        // Short-lived capability, scoped to one session, actor, NPC and scene generation.
        Span<byte> bytes = stackalloc byte[sizeof(long)];
        RandomNumberGenerator.Fill(bytes);
        return 1 + (BitConverter.ToInt64(bytes) & ((1L << 62) - 1));
    }

    internal static int CheckNpc(GameSession session, WorldNpc npc)
    {
        if (session.Role == null || session.InstanceId != 0 || session.RuntimeMap.Kind != RuntimeMapKind.PublicLine
            || npc.SceneEntry != session.SceneEntry) return ErrorCodes.NpcMissing;
        if (session.SceneLoading) return ErrorCodes.SwitchingScenes;
        if (session.Dead) return ErrorCodes.FeatureUnavailable;

        // CRF speaking distance, measured from the server's authoritative position on the same floor.
        const float Range = 4f;
        float dx = session.Position.X - npc.X, dy = session.Position.Y - npc.Y, dz = session.Position.Z - npc.Z;
        return dx * dx + dy * dy + dz * dz <= Range * Range ? 0 : ErrorCodes.NpcTooFar;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "CRF dialogue action failed for role {Role}")]
    private static partial void LogFailure(ILogger logger, long role, Exception error);
}

using Ro3Emu.Server.Content;
using Ro3Emu.Server.Game.Ownership;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

internal sealed partial class CrfActionService
{
    private sealed record PartyEntry(long Id, GameSession[] Sessions, long[] Roles);

    internal static bool IsPartyChoice(CrfDialogue dialogue, string choice) =>
        dialogue.Nodes.Values.Any(n => n.Choices.Any(c => c.Id == choice && c.Dungeon is { PartySize: 2 }));

    internal async Task<CrfActionResult> ExecutePartyAsync(GameSession leader, CrfActionRequest request)
    {
        var (error, sessions, id) = teams.MatchGroup(leader);
        if (error != 0) return new(error);
        if (id == 0 || sessions.Length != 2) return new(ErrorCodes.TaskRequirements);
        var roles = sessions.Select(s => s.Role?.Id ?? 0).ToArray();
        using var scope = await owners.EnterAsync("crf/party-dungeon-entry", [.. roles.Select(roleId => ReservationKey.Role(roleId))]);
        return await ExecuteAsync(leader, request, new PartyEntry(id, sessions, roles));
    }

    private async Task<CrfActionResult> EnterDungeonAsync(Evaluation leader, CrfDungeonDefinition definition, WorldNpc npc,
        Offer offer, PartyEntry? party)
    {
        bool Current() => IsCurrent(leader.Session, offer) && CheckNpc(leader.Session, npc) == 0;
        bool entered = definition.PartySize == 1
            ? await dungeons.EnterAsync([leader.Session], definition, Current)
            : party != null && await EnterPartyAsync(leader, definition, npc, party, Current);
        return entered ? new(0, CrfActionStatus.Committed) : new(ErrorCodes.TaskRequirements);
    }

    private async Task<bool> EnterPartyAsync(Evaluation leader, CrfDungeonDefinition definition, WorldNpc npc,
        PartyEntry party, Func<bool> leaderCurrent)
    {
        var follower = party.Sessions[1];
        var attachment = follower.Attachment;
        long generation = follower.SceneGeneration;
        bool Current() => leaderCurrent() && teams.MatchGroupValid(party.Roles[0], party.Id, party.Roles)
            && follower.Role?.Id == party.Roles[1] && follower.RuntimeMap == leader.Session.RuntimeMap
            && follower.SceneGeneration == generation && !follower.TransportLost && follower.Handoff == null
            && owners.IsCurrentAttachedTimer(follower, follower.Owner, attachment) && CheckNpc(follower, npc) == 0;
        if (!Current()) return false;
        var book = await quests.ReadAsync(party.Roles[1]);
        return Current() && follower.Progress is { } stats
            && Matches(new Evaluation(follower, stats.Level, book), definition.EntryWhen)
            && await dungeons.EnterAsync(party.Sessions, definition, Current);
    }
}

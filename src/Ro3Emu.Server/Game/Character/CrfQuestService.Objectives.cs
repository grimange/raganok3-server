using Ro3Emu.Server.Content;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

internal sealed partial class CrfQuestService
{
    private readonly Dictionary<long, List<(CrfQuestDefinition Quest, CrfExploreObjective Objective)>> _exploreByScene = [];
    private readonly HashSet<long> _objectiveScenes = [];

    private void RegisterObjectives(CrfQuestDefinition quest)
    {
        foreach (var objective in quest.Objectives.OfType<CrfNpcObjective>())
        {
            _actions.Add((objective.Input.Action.Npc, objective.Input.InteractionId), new(quest, CrfQuestCommand.Objective, objective));
            _objectiveScenes.Add(objective.Scene);
        }
        foreach (var objective in quest.Objectives.OfType<CrfExploreObjective>())
        {
            if (!_exploreByScene.TryGetValue(objective.Scene, out var targets)) _exploreByScene.Add(objective.Scene, targets = []);
            targets.Add((quest, objective));
            _objectiveScenes.Add(objective.Scene);
        }
    }

    internal bool RequiresVerifiedWalk(long scene) => _objectiveScenes.Contains(scene);
    internal bool TracksExploration(long scene) => _exploreByScene.ContainsKey(scene);

    private async Task<CrfQuestReply> AdvanceNpcObjectiveAsync(GameSession session, long role, Dictionary<string, CrfQuestProgress> book,
        CrfQuestDefinition quest, CrfNpcObjective objective, CrfQuestProgress? progress, long attempt, bool eligible)
    {
        if (progress == null || attempt != progress.Attempt) return new(ErrorCodes.TaskRequirements);
        if (StoredCount(progress, objective) >= objective.Count) return Reply(session, quest, progress, eligible);
        if (!eligible || progress.Completed) return new(ErrorCodes.TaskRequirements);

        if (objective is CrfDeliverObjective delivery)
        {
            if (await DeliverAsync(session, role, book, quest, delivery, progress) == null) return new(ErrorCodes.ItemsShort);
        }
        else
        {
            SetCount(progress, objective, objective.Count);
            await SaveAsync(role, book, "crf/quest-interact");
        }
        return Reply(session, quest, progress, eligible);
    }

    private Task<List<Accounts.InvItem>?> DeliverAsync(GameSession session, long role, Dictionary<string, CrfQuestProgress> book,
        CrfQuestDefinition quest, CrfDeliverObjective objective, CrfQuestProgress progress)
    {
        SetCount(progress, objective, objective.Count);
        (int Entry, long Count)[] costs = [(objective.ItemId, objective.Count)];
        string source = FormattableString.Invariant($"crf-quest-delivery/{role}/{quest.Id.Qualified}/attempt/{progress.Attempt}/{objective.Id}");
        return character.ExchangeLockedAsync(session, new ExchangeRequest
        {
            Cost = costs,
            Economy = character.EconomyForOwnedExchange(session, EconomyMutation.CrfQuestDelivery, source, costs, [],
                new { Quest = quest.Id.Qualified, progress.Attempt, Objective = objective.Id }),
            Persist = tx => Write(tx, role, book)
        });
    }

    // The walk route owns the role. Credit all active attempts reached by this committed book write.
    internal async Task ExploreAsync(GameSession session, Romsg.Vec3 from, Romsg.Vec3 to)
    {
        if (session.RuntimeMap.Kind != RuntimeMapKind.PublicLine || session.Role is not { } role || session.Progress is not { } stats
            || !_exploreByScene.TryGetValue(session.SceneEntry, out var targets)) return;

        var reached = targets.Where(x => !x.Objective.Contains(from.X, from.Y, from.Z) && x.Objective.Contains(to.X, to.Y, to.Z)).ToArray();
        if (reached.Length == 0) return;
        try
        {
            var book = await ReadAsync(role.Id);
            bool changed = false;
            foreach (var (quest, objective) in reached)
            {
                if (book.GetValueOrDefault(quest.Id.Qualified) is not { Completed: false } progress
                    || !Matches(quest, progress) || StoredCount(progress, objective) >= objective.Count || !Eligible(quest, stats.Level, book)) continue;
                SetCount(progress, objective, objective.Count);
                changed = true;
            }
            if (changed) await SaveAsync(role.Id, book, "crf/quest-explore");
        }
        catch (Exception error) when (IsQuestWriteFailure(error))
        {
            LogWriteFailure(log, CrfQuestCommand.Explore, role.Id, error);
        }
    }
}

using System.Text.Json;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Content;

internal sealed partial class CrfPackLoader
{
    private const int MaxObjectives = 8, MaxPrerequisites = 16;

    private sealed record AuthoredQuest(string Id, string NpcId, string Briefing, JsonElement[] Objectives,
        QuestReward Reward, AuthoredPresentation Presentation, Prerequisites? Prerequisites = null, bool Repeatable = false);
    private sealed record AuthoredPresentation(int BriefInteractionId, int AcceptInteractionId, int TurnInInteractionId);
    private sealed record Prerequisites(int MinimumLevel, string?[] CompletedQuests);
    private sealed record LoadedQuest(CrfQuestDefinition Definition, CrfPackLoader Loader, string Key);

    private void CheckQuestIds(VersionThree pack, HashSet<string> ids)
    {
        if (pack.Quests.Length > MaxEntries) throw Invalid("quests", $"at most {MaxEntries} quests are allowed");
        for (int i = 0; i < pack.Quests.Length; i++)
        {
            string key = Key("quests", i);
            var quest = pack.Quests[i] ?? throw Invalid(key, "expected a quest definition");
            AddId(pack.Id, quest.Id, key, ids);
            if (quest.Objectives.Length is < 1 or > MaxObjectives)
                throw Invalid(key + ".objectives", $"expected 1 to {MaxObjectives} objectives");
        }
    }

    private CrfQuestDefinition LoadAuthoredQuest(Pack pack, AuthoredQuest quest, Dictionary<string, Pack> catalogue, string key)
    {
        var id = new CrfContentId(pack.Manifest.Id, quest.Id);
        var npcId = Reference(pack, quest.NpcId, key + ".npcId");
        var (npc, template, input) = QuestNpc(npcId, catalogue, key + ".npcId");
        CheckBriefingAndReward(quest.Briefing, quest.Reward, key);
        var adapter = quest.Presentation;
        CheckQuestActions(template, adapter.BriefInteractionId, adapter.AcceptInteractionId, adapter.TurnInInteractionId, key + ".presentation");
        if (input.InteractionId == adapter.AcceptInteractionId || input.InteractionId == adapter.TurnInInteractionId)
            throw Invalid(key + ".presentation", "a mutating action cannot replace the NPC's default interaction");
        var objectives = LoadObjectives(pack, quest.Objectives, catalogue, npc.SceneEntry, key + ".objectives");
        var (level, requires) = LoadPrerequisites(pack, quest.Prerequisites, key + ".prerequisites");
        return new CrfQuestDefinition(id, npcId, quest.Briefing, objectives, quest.Reward.ItemId, quest.Reward.Count,
            adapter.BriefInteractionId, adapter.AcceptInteractionId, adapter.TurnInInteractionId, level, requires, quest.Repeatable,
            Legacy: false, Source: QuestSource(key));
    }

    private CrfQuestObjective[] LoadObjectives(Pack pack, JsonElement[] entries, Dictionary<string, Pack> catalogue, long scene, string path)
    {
        HashSet<string> ids = new(StringComparer.Ordinal);
        var objectives = new CrfQuestObjective[entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            string key = Key(path, i);
            var objective = LoadObjective(pack, entries[i], catalogue, scene, key);
            AddId(pack.Manifest.Id, objective.Id, key, ids);
            objectives[i] = objective;
        }
        return objectives;
    }

    private (int Level, CrfContentId[] Requires) LoadPrerequisites(Pack pack, Prerequisites? input, string key)
    {
        if (input == null) return (1, []);
        if (input.MinimumLevel < 1 || BaseLvConfig.Get(data, input.MinimumLevel) == null)
            throw Invalid(key + ".minimumLevel", "expected a positive level in BaseLvConfig");
        if (input.CompletedQuests.Length > MaxPrerequisites)
            throw Invalid(key + ".completedQuests", $"at most {MaxPrerequisites} prerequisites are allowed");
        HashSet<CrfContentId> seen = [];
        var requires = new CrfContentId[input.CompletedQuests.Length];
        for (int i = 0; i < requires.Length; i++)
        {
            string path = Key(key + ".completedQuests", i);
            var target = Reference(pack, input.CompletedQuests[i] ?? throw Invalid(path, "expected a quest reference"), path);
            if (!seen.Add(target)) throw Invalid(path, $"duplicate prerequisite '{target.Qualified}'");
            requires[i] = target;
        }
        return (input.MinimumLevel, requires);
    }

    private (WorldNpc Npc, NPCConfig Template, CrfNpcInput Input) QuestNpc(CrfContentId id, Dictionary<string, Pack> catalogue, string key)
    {
        var npc = catalogue[id.Pack].Placements.SelectMany(p => p.Npcs).SingleOrDefault(n => n.CrfInput?.Action.Npc == id);
        if (npc?.CrfInput is not { } input || NPCConfig.Get(data, npc.NpcId) is not { } template)
            throw Invalid(key, $"'{id.Qualified}' does not name an NPC in pack '{id.Pack}'");
        return (npc, template, input);
    }

    private CrfContentId QuestSpawn(Pack pack, string reference, Dictionary<string, Pack> catalogue, long scene, string key)
    {
        var spawn = Reference(pack, reference, key);
        if (!catalogue[spawn.Pack].Placements.Any(p => p.Scene == scene && p.Spawns.Any(s => s.CrfOwner == spawn)))
            throw Invalid(key, $"'{reference}' does not name a spawn in pack '{spawn.Pack}' in the quest NPC's public scene");
        return spawn;
    }

    private void CheckKillCount(int count, string key)
    {
        if (count is < 1 or > 1000) throw Invalid(key, "expected 1 to 1000 kills");
    }

    private void CheckBriefingAndReward(string briefing, QuestReward reward, string key)
    {
        if (string.IsNullOrWhiteSpace(briefing) || briefing.Length > 1000 || briefing.Any(c => char.IsControl(c) && c != '\n'))
            throw Invalid(key + ".briefing", "expected 1 to 1000 characters of text");
        CheckCrfReward(reward.ItemId, reward.Count, key);
    }

    private void CheckCrfReward(int itemId, int count, string key)
    {
        if (itemId is <= 0 or ItemId.BaseExp or ItemId.JobExp || ItemConfig.Get(data, itemId) == null)
            throw Invalid(key + ".reward.itemId", "expected a catalogue item or currency");
        if (count is < 1 or > 1000) throw Invalid(key + ".reward.count", "expected a positive reward count of at most 1000");
    }

    private void CheckQuestActions(NPCConfig template, int brief, int accept, int turnIn, string key)
    {
        if (brief == accept || brief == turnIn || accept == turnIn || !ValidInteraction(template, brief)
            || !ValidInteraction(template, accept) || !ValidInteraction(template, turnIn))
            throw Invalid(key, "expected distinct non-travel NPCInteractConfig actions listed on the quest NPC template");
    }

    private static (CrfQuestDefinition[] Quests, Dictionary<(CrfContentId, int), CrfQuestAction> Inputs) LoadQuests(
        List<Pack> ordered, Dictionary<string, Pack> catalogue)
    {
        Dictionary<CrfContentId, LoadedQuest> quests = [];
        Dictionary<(CrfContentId, int), CrfQuestAction> actions = [];
        foreach (var pack in ordered)
        {
            if (pack.Manifest.Quest is { } legacy) Add(pack.Loader.LoadQuest(pack, legacy, catalogue), pack.Loader, "quest");
            if (pack.Manifest is not VersionThree advanced) continue;
            for (int i = 0; i < advanced.Quests.Length; i++)
            {
                string key = Key("quests", i);
                var quest = advanced.Quests[i] ?? throw pack.Loader.Invalid(key, "expected a quest definition");
                Add(pack.Loader.LoadAuthoredQuest(pack, quest, catalogue, key), pack.Loader, key);
            }
        }
        ValidateQuestGraph(quests);
        return ([.. quests.Values.Select(q => q.Definition)], actions);

        void Add(CrfQuestDefinition quest, CrfPackLoader loader, string key)
        {
            AddInput(quest.BriefInteractionId, CrfQuestCommand.Brief);
            AddInput(quest.AcceptInteractionId, CrfQuestCommand.Accept);
            AddInput(quest.TurnInInteractionId, CrfQuestCommand.TurnIn);
            foreach (var objective in quest.Objectives.OfType<CrfNpcObjective>())
            {
                var binding = (objective.Input.Action.Npc, objective.Input.InteractionId);
                if (!actions.TryAdd(binding, new(quest, CrfQuestCommand.Objective, objective)))
                    throw loader.Invalid(key + ".objectives", $"objective '{objective.Id}' NPC action is already bound to '{actions[binding].Quest.Id.Qualified}'");
            }
            quests.Add(quest.Id, new LoadedQuest(quest, loader, key));

            void AddInput(int interaction, CrfQuestCommand command)
            {
                var binding = (quest.Npc, interaction);
                if (!actions.TryAdd(binding, new(quest, command)))
                    throw loader.Invalid(key + ".presentation",
                        $"NPC '{quest.Npc.Qualified}' interaction {interaction} is already bound to '{actions[binding].Quest.Id.Qualified}'");
            }
        }
    }

    private static void ValidateQuestGraph(Dictionary<CrfContentId, LoadedQuest> quests)
    {
        HashSet<CrfContentId> visiting = [], visited = [];
        foreach (var quest in quests.Values) Visit(quest);

        void Visit(LoadedQuest quest)
        {
            var definition = quest.Definition;
            if (visited.Contains(definition.Id)) return;
            visiting.Add(definition.Id);
            for (int i = 0; i < definition.Requires.Length; i++)
            {
                var target = definition.Requires[i];
                string key = Key(quest.Key + ".prerequisites.completedQuests", i);
                if (!quests.TryGetValue(target, out var prerequisite))
                    throw quest.Loader.Invalid(key, $"'{target.Qualified}' does not name a quest");
                if (visiting.Contains(target)) throw quest.Loader.Invalid(key, $"cyclic quest prerequisite '{target.Qualified}'");
                Visit(prerequisite);
            }
            visiting.Remove(definition.Id);
            visited.Add(definition.Id);
        }
    }
}

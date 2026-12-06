using System.Text.Json;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Content;

internal sealed partial class CrfPackLoader
{
    private sealed record AuthoredDialogue(string Id, string NpcId, Entry?[] Entries, Node?[] Nodes);
    private sealed record Entry(string Node, Condition?[] When);
    private sealed record Node(string Id, string Text, Choice?[] Choices);
    private sealed record Choice(string Id, string Text, string Next, int InteractionId, Condition?[] When, Effect? Action = null);
    private sealed record Condition(int? MinimumLevel = null, string? QuestId = null, string? State = null);
    private sealed record Effect(string Type, string? QuestId = null, string? MerchantId = null, CrfQuantity?[]? Cost = null,
        int? SkillRowId = null, CrfQuantity? Output = null, JsonElement EncounterId = default, JsonElement DungeonId = default);

    private void CheckDialogueIds(VersionFour pack, HashSet<string> ids)
    {
        if (pack.Dialogues.Length > MaxEntries) throw Invalid("dialogues", $"at most {MaxEntries} dialogues are allowed");
        for (int i = 0; i < pack.Dialogues.Length; i++)
        {
            string key = Key("dialogues", i);
            var dialogue = pack.Dialogues[i] ?? throw Invalid(key, "expected a dialogue definition");
            AddId(pack.Id, dialogue.Id, key, ids);
            if (dialogue.Nodes.Length is < 1 or > 16 || dialogue.Entries.Length is < 1 or > 8)
                throw Invalid(key, "expected 1 to 16 nodes and 1 to 8 entries");
        }
    }

    private static CrfDialogue[] LoadDialogues(List<Pack> ordered, DialogueReferences refs)
    {
        Dictionary<CrfContentId, CrfDialogue> dialogues = [];
        foreach (var pack in ordered.Where(p => p.Manifest is VersionFour))
        {
            var manifest = (VersionFour)pack.Manifest;
            for (int i = 0; i < manifest.Dialogues.Length; i++)
            {
                string key = Key("dialogues", i);
                var dialogue = pack.Loader.LoadDialogue(pack, manifest.Dialogues[i] ?? throw pack.Loader.Invalid(key, "expected a dialogue"), refs, key);
                if (!dialogues.TryAdd(dialogue.Npc, dialogue))
                    throw pack.Loader.Invalid(key + ".npcId", $"'{dialogue.Npc.Qualified}' already opens dialogue '{dialogues[dialogue.Npc].Id.Qualified}'");
            }
        }
        return [.. dialogues.Values];
    }

    private sealed record DialogueReferences(Dictionary<string, Pack> Packs, Dictionary<CrfContentId, CrfQuestDefinition> Quests,
        Dictionary<(CrfContentId, int), CrfQuestAction> QuestInputs, Dictionary<CrfContentId, CrfMerchant> Merchants,
        Dictionary<CrfContentId, CrfEncounterDefinition> Encounters, Dictionary<CrfContentId, CrfDungeonDefinition> Dungeons);

    private CrfDialogue LoadDialogue(Pack pack, AuthoredDialogue dialogue, DialogueReferences refs, string key)
    {
        var npcId = Reference(pack, dialogue.NpcId, key + ".npcId");
        var (npc, template, input) = QuestNpc(npcId, refs.Packs, key + ".npcId");
        if (refs.QuestInputs.TryGetValue((npcId, input.InteractionId), out var open) && open.Command != CrfQuestCommand.Brief)
            throw Invalid(key + ".npcId", "dialogue opening cannot replace a mutating NPC action");

        Dictionary<string, CrfDialogueNode> nodes = new(StringComparer.Ordinal);
        Dictionary<int, string> bindings = [];
        HashSet<string> choiceIds = new(StringComparer.Ordinal);
        for (int i = 0; i < dialogue.Nodes.Length; i++)
        {
            string path = Key(key + ".nodes", i);
            var node = dialogue.Nodes[i] ?? throw Invalid(path, "expected a dialogue node");
            CheckId(node.Id, path + ".id");
            CheckDialogueText(node.Text, 1000, path + ".text");
            if (node.Choices.Length > 8) throw Invalid(path + ".choices", "at most 8 choices are allowed");
            var choices = LoadChoices(pack, node.Choices, path + ".choices", refs, (npc, template, input));
            foreach (var (choice, interaction) in choices)
            {
                if (!choiceIds.Add(choice.Id)) throw Invalid(path + ".choices", $"duplicate choice ID '{choice.Id}'");
                if (!bindings.TryAdd(interaction, choice.Id)) throw Invalid(path + ".choices", $"interaction {interaction} has multiple choices");
            }
            if (!nodes.TryAdd(node.Id, new(node.Id, node.Text, [.. choices.Select(c => c.Choice)])))
                throw Invalid(path + ".id", $"duplicate node ID '{node.Id}'");
        }

        var entries = LoadEntries(pack, dialogue.Entries, refs.Quests, nodes, key + ".entries");
        foreach (var node in nodes.Values)
            foreach (var choice in node.Choices)
                CheckNodeReference(nodes, choice.Next, $"{key}.nodes/{node.Id}/choices/{choice.Id}.next");
        return new(new(pack.Manifest.Id, dialogue.Id), npcId, entries, nodes, bindings);
    }

    private (CrfDialogueChoice Choice, int Interaction)[] LoadChoices(Pack pack, Choice?[] choices, string key, DialogueReferences refs,
        (WorldNpc Npc, NPCConfig Template, CrfNpcInput Input) source)
    {
        var (npc, template, input) = source;
        var result = new (CrfDialogueChoice, int)[choices.Length];
        for (int i = 0; i < choices.Length; i++)
        {
            string path = Key(key, i);
            var choice = choices[i] ?? throw Invalid(path, "expected a dialogue choice");
            CheckId(choice.Id, path + ".id");
            CheckDialogueText(choice.Text, 160, path + ".text");
            int interaction = choice.InteractionId;
            if (interaction == input.InteractionId || !ValidInteraction(template, interaction))
                throw Invalid(path + ".interactionId", "expected a distinct non-travel interaction on the NPC template");
            var existing = refs.QuestInputs.GetValueOrDefault((input.Action.Npc, interaction));
            var merchant = LoadChoiceMerchant(pack, choice.Action, existing, refs, input.Action.Npc, path + ".action");
            var workshop = LoadWorkshop(pack, choice.Action, existing, path + ".action");
            var encounter = LoadEncounterEffect(pack, choice.Action, existing, refs.Encounters, npc.SceneEntry, path + ".action");
            var dungeon = LoadDungeonEffect(pack, choice.Action, existing, refs.Dungeons, path + ".action");
            var action = merchant == null && workshop == null && encounter == null && dungeon == null
                ? LoadChoiceAction(pack, choice.Action, existing, refs.Quests, path + ".action") : null;
            var when = LoadConditions(pack, choice.When, refs.Quests, path + ".when");
            result[i] = (new(choice.Id, choice.Text, choice.Next, when, action, merchant, workshop, encounter, dungeon), interaction);
        }
        return result;
    }

    private CrfQuestAction? LoadChoiceAction(Pack pack, Effect? effect, CrfQuestAction? binding,
        Dictionary<CrfContentId, CrfQuestDefinition> quests, string key)
    {
        if (effect == null)
        {
            if (binding != null) throw Invalid(key, "a navigation choice cannot replace an existing quest interaction");
            return null;
        }
        if (effect.QuestId == null || effect.MerchantId != null)
            throw Invalid(key, "a quest action requires questId");
        var quest = DialogueQuest(pack, effect.QuestId, quests, key + ".questId");
        var command = effect.Type switch
        {
            "acceptQuest" => CrfQuestCommand.Accept,
            "turnInQuest" => CrfQuestCommand.TurnIn,
            _ => throw Invalid(key + ".type", "expected acceptQuest or turnInQuest")
        };
        if (binding == null || binding.Quest.Id != quest.Id || binding.Command != command)
            throw Invalid(key, $"'{quest.Id.Qualified}' must use the matching quest interaction on its own NPC");
        return binding;
    }

    private CrfMerchant? LoadChoiceMerchant(Pack pack, Effect? effect, CrfQuestAction? existing, DialogueReferences refs,
        CrfContentId npc, string key)
    {
        if (effect is not { Type: "openMerchant" }) return null;
        if (pack.Manifest is not VersionFive || effect.MerchantId == null || effect.QuestId != null)
            throw Invalid(key, "openMerchant requires schema 5 and merchantId");
        if (existing != null) throw Invalid(key, "a merchant choice cannot replace an existing quest interaction");
        string path = key + ".merchantId";
        var id = Reference(pack, effect.MerchantId, path);
        if (!refs.Merchants.TryGetValue(id, out var merchant) || merchant.Npc != npc)
            throw Invalid(path, $"'{id.Qualified}' must name a merchant on this NPC");
        return merchant;
    }

    private CrfDialogueEntry[] LoadEntries(Pack pack, Entry?[] entries, Dictionary<CrfContentId, CrfQuestDefinition> quests,
        Dictionary<string, CrfDialogueNode> nodes, string key)
    {
        var result = new CrfDialogueEntry[entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            string path = Key(key, i);
            var entry = entries[i] ?? throw Invalid(path, "expected a dialogue entry");
            CheckNodeReference(nodes, entry.Node, path + ".node");
            var when = LoadConditions(pack, entry.When, quests, path + ".when");
            if ((when.Length == 0) != (i == entries.Length - 1))
                throw Invalid(path + ".when", "only the final entry must be unconditional");
            result[i] = new(entry.Node, when);
        }
        return result;
    }

    private CrfDialogueCondition[] LoadConditions(Pack pack, Condition?[] conditions, Dictionary<CrfContentId, CrfQuestDefinition> quests, string key)
    {
        if (conditions.Length > 8) throw Invalid(key, "at most 8 conditions are allowed");
        return [.. conditions.Select((condition, i) => LoadCondition(pack, condition, quests, Key(key, i)))];
    }

    private CrfDialogueCondition LoadCondition(Pack pack, Condition? condition, Dictionary<CrfContentId, CrfQuestDefinition> quests, string key)
    {
        if (condition is { MinimumLevel: { } level, QuestId: null, State: null })
        {
            if (level < 1 || BaseLvConfig.Get(data, level) == null)
                throw Invalid(key + ".minimumLevel", "expected a positive level in BaseLvConfig");
            return new CrfDialogueCondition.MinimumLevel(level);
        }
        if (condition is not { MinimumLevel: null, QuestId: { } questId, State: { } state })
            throw Invalid(key, "expected minimumLevel or questId and state");
        var quest = DialogueQuest(pack, questId, quests, key + ".questId");
        return new CrfDialogueCondition.Quest(quest, state switch
        {
            "available" => CrfDialogueQuestState.Available,
            "active" => CrfDialogueQuestState.Active,
            "ready" => CrfDialogueQuestState.Ready,
            "completed" => CrfDialogueQuestState.Completed,
            _ => throw Invalid(key + ".state", "expected available, active, ready or completed")
        });
    }

    private CrfQuestDefinition DialogueQuest(Pack pack, string reference, Dictionary<CrfContentId, CrfQuestDefinition> quests, string key)
    {
        var id = Reference(pack, reference, key);
        return quests.TryGetValue(id, out var quest) ? quest : throw Invalid(key, $"'{id.Qualified}' does not name a quest");
    }

    private void CheckNodeReference(Dictionary<string, CrfDialogueNode> nodes, string reference, string key)
    {
        if (!nodes.ContainsKey(reference)) throw Invalid(key, $"'{reference}' does not name a node in this dialogue");
    }

    private void CheckDialogueText(string text, int max, string key)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > max || text.Any(char.IsControl))
            throw Invalid(key, $"expected 1 to {max} characters of single-line text");
    }
}

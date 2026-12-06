using Ro3Emu.Server.Game;

namespace Ro3Emu.Server.Content;

internal enum CrfDialogueQuestState { Available, Active, Ready, Completed }

internal abstract record CrfDialogueCondition
{
    internal sealed record MinimumLevel(int Level) : CrfDialogueCondition;
    internal sealed record Quest(CrfQuestDefinition Definition, CrfDialogueQuestState State) : CrfDialogueCondition;
}

internal sealed record CrfDialogueEntry(string Node, CrfDialogueCondition[] When);
internal sealed record CrfDialogueNode(string Id, string Text, CrfDialogueChoice[] Choices);
internal sealed record CrfDialogueChoice(string Id, string Text, string Next, CrfDialogueCondition[] When,
    CrfQuestAction? Action, CrfMerchant? Merchant, CrfWorkshopAction? Workshop, CrfEncounterDefinition? Encounter, CrfDungeonDefinition? Dungeon);
internal sealed record CrfQuantity(int ItemId, int Count);
internal sealed record CrfSkillRank(int RowId, int Group, int Level);
internal sealed record CrfWorkshopAction(CrfQuantity[] Cost, CrfSkillRank? Training, CrfQuantity? Output);
internal sealed record CrfDialogue(CrfContentId Id, CrfContentId Npc, CrfDialogueEntry[] Entries,
    Dictionary<string, CrfDialogueNode> Nodes, Dictionary<int, string> ChoiceInputs);

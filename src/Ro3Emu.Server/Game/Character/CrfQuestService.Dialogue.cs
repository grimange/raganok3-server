using Ro3Emu.Server.Content;

namespace Ro3Emu.Server.Game;

internal sealed partial class CrfQuestService
{
    internal bool DialogueQuestMatches(GameSession session, int level, Dictionary<string, CrfQuestProgress> book,
        CrfQuestDefinition quest, CrfDialogueQuestState state)
    {
        var progress = book.GetValueOrDefault(quest.Id.Qualified);
        if (progress != null && !Matches(quest, progress)) return false;
        return state switch
        {
            CrfDialogueQuestState.Available => (progress == null || quest.Repeatable && progress.Completed)
                && AcceptAttempt(quest, progress) > 0 && Eligible(quest, level, book),
            CrfDialogueQuestState.Active => progress is { Completed: false },
            CrfDialogueQuestState.Ready => progress is { Completed: false } && Eligible(quest, level, book)
                && ObjectivesMet(session, quest, progress),
            CrfDialogueQuestState.Completed => progress != null && HasCompleted(quest, progress),
            _ => false
        };
    }

    internal long? DialogueAttempt(GameSession session, int level, Dictionary<string, CrfQuestProgress> book, CrfQuestAction action)
    {
        var state = action.Command == CrfQuestCommand.Accept ? CrfDialogueQuestState.Available : CrfDialogueQuestState.Ready;
        if (!DialogueQuestMatches(session, level, book, action.Quest, state)) return null;
        var progress = book.GetValueOrDefault(action.Quest.Id.Qualified);
        return action.Command == CrfQuestCommand.Accept ? AcceptAttempt(action.Quest, progress) : progress?.Attempt;
    }
}

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Content;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Server.Game;

internal enum CrfQuestCommand { Brief, Accept, TurnIn, Objective, Explore }
internal sealed record CrfQuestAction(CrfQuestDefinition Quest, CrfQuestCommand Command, CrfNpcObjective? Objective = null);
// The CRF-13 JSON field Kills also stores counts for newer objectives.
internal sealed record CrfObjectiveProgress(string Target, int Kills);
internal sealed record CrfQuestProgress(int Kills, bool Completed)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long Attempt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Repeatable { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, CrfObjectiveProgress>? Objectives { get; init; }

    internal static Dictionary<string, CrfQuestProgress> ReadBook(byte[] bytes) =>
        JsonSerializer.Deserialize<Dictionary<string, CrfQuestProgress>>(bytes)
            ?? throw new InvalidDataException("Expected a CRF quest progress book.");
}
internal sealed record CrfQuestReply(int Result, string? Notice = null);

/// <summary>CRF quest actions use the ordinary role reservation and settle through the owned writer.</summary>
internal sealed partial class CrfQuestService(RoleStore roles, CharacterService character, ILogger<CrfQuestService> log)
{
    internal const string AcceptLabel = "crf/quest-accept";
    private readonly Dictionary<(CrfContentId Npc, int Interaction), CrfQuestAction> _actions = [];
    private readonly Dictionary<CrfContentId, CrfQuestDefinition> _byId = [];
    internal CrfQuestDefinition[] Definitions { get; private set; } = [];

    internal void Publish(CrfQuestDefinition[] definitions)
    {
        foreach (var quest in definitions)
        {
            _byId.Add(quest.Id, quest);
            _actions.Add((quest.Npc, quest.BriefInteractionId), new(quest, CrfQuestCommand.Brief));
            _actions.Add((quest.Npc, quest.AcceptInteractionId), new(quest, CrfQuestCommand.Accept));
            _actions.Add((quest.Npc, quest.TurnInInteractionId), new(quest, CrfQuestCommand.TurnIn));
            RegisterObjectives(quest);
        }
        Definitions = definitions;
    }

    internal CrfQuestAction? Command(CrfContentId npc, int interaction) => _actions.GetValueOrDefault((npc, interaction));

    // The NPC route holds the role owner and has checked the live actor, action and distance.
    internal async Task<CrfQuestReply> ExecuteAsync(GameSession session, CrfQuestAction action, long attempt)
    {
        if (session.Role is not { } role || session.Progress is not { } stats) return new(ErrorCodes.TaskMissing);
        var quest = action.Quest;
        try
        {
            var book = await ReadAsync(role.Id);
            return await ExecuteOwnedAsync(session, role.Id, stats.Level, book, action, attempt);
        }
        catch (Exception error) when (IsQuestWriteFailure(error))
        {
            LogWriteFailure(log, action.Command, role.Id, error);
            return new(ErrorCodes.Unknown);
        }
    }

    internal async Task<CrfQuestReply> ExecuteOwnedAsync(GameSession session, long role, int level,
        Dictionary<string, CrfQuestProgress> book, CrfQuestAction action, long attempt)
    {
        var quest = action.Quest;
        var progress = book.GetValueOrDefault(quest.Id.Qualified);
        if (progress != null && !Matches(quest, progress)) return new(ErrorCodes.TaskRequirements);
        bool eligible = Eligible(quest, level, book);
        return action.Command switch
        {
            CrfQuestCommand.Brief => Reply(session, quest, progress, eligible, brief: true),
            CrfQuestCommand.Accept => await AcceptAsync(session, role, book, quest, progress, attempt, eligible),
            CrfQuestCommand.TurnIn => await TurnInAsync(session, role, book, quest, progress, attempt, eligible),
            CrfQuestCommand.Objective when action.Objective is { } objective =>
                await AdvanceNpcObjectiveAsync(session, role, book, quest, objective, progress, attempt, eligible),
            _ => new(ErrorCodes.NpcParameter)
        };
    }

    private async Task<CrfQuestReply> AcceptAsync(GameSession session, long role, Dictionary<string, CrfQuestProgress> book,
        CrfQuestDefinition quest, CrfQuestProgress? progress, long attempt, bool eligible)
    {
        if (!eligible || !quest.Legacy && (attempt <= 0 || attempt != AcceptAttempt(quest, progress)))
            return new(ErrorCodes.TaskRequirements);
        if (progress == null || quest.Repeatable && progress.Completed)
        {
            progress = new CrfQuestProgress(0, false);
            if (!quest.Legacy)
                progress = progress with
                {
                    Attempt = attempt,
                    Repeatable = quest.Repeatable,
                    Objectives = quest.Objectives.ToDictionary(o => o.Id, o => new CrfObjectiveProgress(o.StateTarget, 0), StringComparer.Ordinal)
                };
            book[quest.Id.Qualified] = progress;
            await SaveAsync(role, book, AcceptLabel);
        }
        return Reply(session, quest, progress, eligible);
    }

    private async Task<CrfQuestReply> TurnInAsync(GameSession session, long role, Dictionary<string, CrfQuestProgress> book,
        CrfQuestDefinition quest, CrfQuestProgress? progress, long attempt, bool eligible)
    {
        if (progress == null || !quest.Legacy && attempt != progress.Attempt) return new(ErrorCodes.TaskRequirements);
        if (progress.Completed) return Reply(session, quest, progress, eligible);
        if (!eligible || !ObjectivesMet(session, quest, progress)) return new(ErrorCodes.TaskRequirements);

        foreach (var collect in quest.Objectives.OfType<CrfCollectObjective>()) SetCount(progress, collect, collect.Count);
        progress = progress with { Completed = true };
        book[quest.Id.Qualified] = progress;
        string source = FormattableString.Invariant($"crf-quest/{role}/{quest.Id.Qualified}");
        if (quest.Repeatable) source += FormattableString.Invariant($"/attempt/{progress.Attempt}");
        var settlement = new RewardSettlement(source, EconomyMutation.CrfQuestTurnIn);
        await character.ExchangeLockedAsync(session, new ExchangeRequest
        {
            Goods = [(quest.ItemId, quest.RewardCount)],
            RewardSettlement = settlement,
            Persist = tx => Write(tx, role, book)
        });
        return settlement.Committed ? Reply(session, quest, progress, eligible) : new(ErrorCodes.BagFull);
    }

    private bool Eligible(CrfQuestDefinition quest, int level, Dictionary<string, CrfQuestProgress> book) =>
        level >= quest.MinimumLevel && quest.Requires.All(id =>
            _byId.TryGetValue(id, out var prerequisite) && book.GetValueOrDefault(id.Qualified) is { } progress
            && Matches(prerequisite, progress) && HasCompleted(prerequisite, progress));

    private static bool HasCompleted(CrfQuestDefinition quest, CrfQuestProgress progress) =>
        progress.Completed || quest.Repeatable && progress.Attempt > 1;

    private bool ObjectivesMet(GameSession session, CrfQuestDefinition quest, CrfQuestProgress progress) =>
        quest.Objectives.All(o => ProgressCount(session, progress, o) >= o.Count);

    private static bool Matches(CrfQuestDefinition quest, CrfQuestProgress progress) =>
        quest.StateShape.Incompatibility(progress) == null;

    private static int StoredCount(CrfQuestProgress progress, CrfQuestObjective objective) =>
        progress.Objectives?.GetValueOrDefault(objective.Id)?.Kills ?? progress.Kills;

    private int ProgressCount(GameSession session, CrfQuestProgress progress, CrfQuestObjective objective) =>
        !progress.Completed && objective is CrfCollectObjective collect
            ? (int)Math.Min(collect.Count, character.CountOf(session, collect.ItemId)) : StoredCount(progress, objective);

    private static void SetCount(CrfQuestProgress progress, CrfQuestObjective objective, int count)
    {
        if (progress.Objectives is { } objectives) objectives[objective.Id] = objectives[objective.Id] with { Kills = count };
    }

    private static long AcceptAttempt(CrfQuestDefinition quest, CrfQuestProgress? progress) => progress switch
    {
        null => 1,
        { Completed: true, Attempt: long.MaxValue } when quest.Repeatable => 0,
        { Completed: true } when quest.Repeatable => progress.Attempt + 1,
        _ => progress.Attempt
    };

    private CrfQuestReply Reply(GameSession session, CrfQuestDefinition quest, CrfQuestProgress? progress, bool eligible, bool brief = false)
    {
        if (quest.Legacy)
        {
            string? status = progress switch
            {
                { Completed: true } => "Quest completed.",
                { } p => FormattableString.Invariant($"Quest progress {p.Kills}/{quest.Objectives[0].Count}."),
                _ => null
            };
            return new(0, brief ? status == null ? quest.Briefing : quest.Briefing + "\n" + status : status);
        }

        List<string> lines = [quest.Id.Qualified];
        if (brief) lines.Add(quest.Briefing);
        if (progress != null)
        {
            lines.Add(FormattableString.Invariant($"Attempt {progress.Attempt}."));
            if (progress.Completed) lines.Add("Quest completed.");
            foreach (var objective in quest.Objectives)
                lines.Add(FormattableString.Invariant($"{objective.Id} {ProgressCount(session, progress, objective)}/{objective.Count}."));
        }
        if (eligible && (progress is not { Completed: true } || quest.Repeatable))
        {
            long next = AcceptAttempt(quest, progress);
            if (next > 0) lines.Add(FormattableString.Invariant($"Accept attempt {next}."));
        }
        return new(0, string.Join('\n', lines));
    }

    internal async Task<Dictionary<string, CrfQuestProgress>> ReadAsync(long role) =>
        await roles.ReadCrfQuestsAsync(role) is { } bytes
            ? CrfQuestProgress.ReadBook(bytes) : [];

    private static void Write(RoleItemPlanBuilder tx, long role, Dictionary<string, CrfQuestProgress> book) =>
        tx.RoleBlob(role, RoleStore.CrfQuestColumn, JsonSerializer.SerializeToUtf8Bytes(book));

    private async Task SaveAsync(long role, Dictionary<string, CrfQuestProgress> book, string label)
    {
        var tx = roles.NewTransaction();
        Write(tx, role, book);
        await roles.CommitAsync(tx, label);
    }

    internal static bool IsQuestWriteFailure(Exception error) =>
        error is IOException or SqliteException or DbQueueFullException or JsonException;

    [LoggerMessage(Level = LogLevel.Warning, Message = "CRF quest {Command} failed for role {Role}")]
    private static partial void LogWriteFailure(ILogger logger, CrfQuestCommand command, long role, Exception error);
}

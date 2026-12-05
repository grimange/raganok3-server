using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Content;
using Ro3Emu.Server.Economy;

namespace Ro3Emu.Server.Game;

internal enum CrfQuestCommand { Brief, Accept, TurnIn }
internal sealed record CrfQuestAction(CrfQuestDefinition Quest, CrfQuestCommand Command);
internal sealed record CrfObjectiveProgress(string Target, int Kills);
internal sealed record CrfQuestProgress(int Kills, bool Completed)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long Attempt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Repeatable { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, CrfObjectiveProgress>? Objectives { get; init; }
}
internal sealed record CrfQuestReply(int Result, string? Notice = null);

/// <summary>CRF quest actions use the ordinary role reservation and settle through the owned writer.</summary>
internal sealed partial class CrfQuestService(RoleStore roles, CharacterService character, ILogger<CrfQuestService> log)
{
    internal const string AcceptLabel = "crf/quest-accept";
    private readonly Dictionary<(CrfContentId Npc, int Interaction), CrfQuestAction> _actions = [];
    internal CrfQuestDefinition[] Definitions { get; private set; } = [];

    internal void Publish(CrfQuestDefinition[] definitions)
    {
        foreach (var quest in definitions)
        {
            _actions.Add((quest.Npc, quest.BriefInteractionId), new(quest, CrfQuestCommand.Brief));
            _actions.Add((quest.Npc, quest.AcceptInteractionId), new(quest, CrfQuestCommand.Accept));
            _actions.Add((quest.Npc, quest.TurnInInteractionId), new(quest, CrfQuestCommand.TurnIn));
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
            var progress = book.GetValueOrDefault(quest.Id.Qualified);
            if (progress != null && !Matches(quest, progress)) return new(ErrorCodes.TaskRequirements);
            bool eligible = Eligible(quest, stats.Level, book);
            return action.Command switch
            {
                CrfQuestCommand.Brief => Reply(quest, progress, eligible, brief: true),
                CrfQuestCommand.Accept => await AcceptAsync(role.Id, book, quest, progress, attempt, eligible),
                _ => await TurnInAsync(session, role.Id, book, quest, progress, attempt, eligible)
            };
        }
        catch (Exception error) when (error is IOException or SqliteException or DbQueueFullException or JsonException)
        {
            LogWriteFailure(log, action.Command, role.Id, error);
            return new(ErrorCodes.Unknown);
        }
    }

    private async Task<CrfQuestReply> AcceptAsync(long role, Dictionary<string, CrfQuestProgress> book,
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
                    Objectives = quest.Objectives.ToDictionary(o => o.Id, o => new CrfObjectiveProgress(o.Spawn.Qualified, 0), StringComparer.Ordinal)
                };
            book[quest.Id.Qualified] = progress;
            var tx = roles.NewTransaction();
            Write(tx, role, book);
            await roles.CommitAsync(tx, AcceptLabel);
        }
        return Reply(quest, progress, eligible);
    }

    private async Task<CrfQuestReply> TurnInAsync(GameSession session, long role, Dictionary<string, CrfQuestProgress> book,
        CrfQuestDefinition quest, CrfQuestProgress? progress, long attempt, bool eligible)
    {
        if (progress == null || !quest.Legacy && attempt != progress.Attempt) return new(ErrorCodes.TaskRequirements);
        if (progress.Completed) return Reply(quest, progress, eligible);
        if (!eligible || !quest.Objectives.All(o => Kills(progress, o) >= o.Count)) return new(ErrorCodes.TaskRequirements);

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
        return settlement.Committed ? Reply(quest, progress, eligible) : new(ErrorCodes.BagFull);
    }

    private static bool Eligible(CrfQuestDefinition quest, int level, Dictionary<string, CrfQuestProgress> book) =>
        level >= quest.MinimumLevel && quest.Requires.All(id =>
            book.GetValueOrDefault(id.Qualified) is { } state && (state.Completed || state is { Repeatable: true, Attempt: > 1 }));

    private static bool Matches(CrfQuestDefinition quest, CrfQuestProgress progress)
    {
        if (quest.Legacy) return progress is { Attempt: 0, Objectives: null, Repeatable: false };
        return progress.Attempt > 0 && progress.Repeatable == quest.Repeatable && progress.Objectives is { } objectives
            && objectives.Count == quest.Objectives.Length
            && quest.Objectives.All(o => objectives.GetValueOrDefault(o.Id)?.Target == o.Spawn.Qualified);
    }

    private static int Kills(CrfQuestProgress progress, CrfKillObjective objective) =>
        progress.Objectives?.GetValueOrDefault(objective.Id)?.Kills ?? progress.Kills;

    private static long AcceptAttempt(CrfQuestDefinition quest, CrfQuestProgress? progress) => progress switch
    {
        null => 1,
        { Completed: true, Attempt: long.MaxValue } when quest.Repeatable => 0,
        { Completed: true } when quest.Repeatable => progress.Attempt + 1,
        _ => progress.Attempt
    };

    private static CrfQuestReply Reply(CrfQuestDefinition quest, CrfQuestProgress? progress, bool eligible, bool brief = false)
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
                lines.Add(FormattableString.Invariant($"{objective.Id} {Kills(progress, objective)}/{objective.Count}."));
        }
        if (eligible && (progress is not { Completed: true } || quest.Repeatable))
        {
            long next = AcceptAttempt(quest, progress);
            if (next > 0) lines.Add(FormattableString.Invariant($"Accept attempt {next}."));
        }
        return new(0, string.Join('\n', lines));
    }

    private async Task<Dictionary<string, CrfQuestProgress>> ReadAsync(long role) =>
        await roles.ReadCrfQuestsAsync(role) is { } bytes
            ? JsonSerializer.Deserialize<Dictionary<string, CrfQuestProgress>>(bytes)
                ?? throw new InvalidDataException("Expected a CRF quest progress book.")
            : [];

    private static void Write(RoleItemPlanBuilder tx, long role, Dictionary<string, CrfQuestProgress> book) =>
        tx.RoleBlob(role, RoleStore.CrfQuestColumn, JsonSerializer.SerializeToUtf8Bytes(book));

    [LoggerMessage(Level = LogLevel.Warning, Message = "CRF quest {Command} failed for role {Role}")]
    private static partial void LogWriteFailure(ILogger logger, CrfQuestCommand command, long role, Exception error);
}

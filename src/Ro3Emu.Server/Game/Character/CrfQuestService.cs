using System.Text.Json;
using Microsoft.Data.Sqlite;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Content;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

internal enum CrfQuestCommand { Brief, Accept, TurnIn }
internal sealed record CrfQuestProgress(int Kills, bool Completed);
internal sealed record CrfQuestReply(int Result, string? Briefing = null, CrfQuestProgress? Progress = null, int KillCount = 0);

/// <summary>CRF quest state is stored under the ordinary role owner. A kill uses the existing
/// monster source claim, and a turn-in claims one source per role and authored quest.</summary>
internal sealed partial class CrfQuestService(RoleStore roles, CharacterService character, ILogger<CrfQuestService> log)
{
    internal const string AcceptLabel = "crf/quest-accept";
    internal CrfQuestDefinition? Definition { get; set; }

    internal CrfQuestCommand? Command(CrfContentId npc, int interaction) =>
        Definition is { } quest && npc == quest.Npc
            ? interaction == quest.BriefInteractionId ? CrfQuestCommand.Brief
                : interaction == quest.AcceptInteractionId ? CrfQuestCommand.Accept
                : interaction == quest.TurnInInteractionId ? CrfQuestCommand.TurnIn : null
            : null;

    // The NPC route has validated the actor, requested interaction and distance under the role owner.
    internal async Task<CrfQuestReply> ExecuteAsync(GameSession session, CrfQuestCommand command)
    {
        if (Definition is not { } quest || session.Role is not { } role)
            return new CrfQuestReply(ErrorCodes.TaskMissing);
        try
        {
            string key = Key(quest);
            var book = await ReadAsync(role.Id);
            var progress = book.GetValueOrDefault(key);
            if (command == CrfQuestCommand.Brief)
                return new CrfQuestReply(0, quest.Briefing, progress, quest.KillCount);
            if (command == CrfQuestCommand.Accept)
            {
                if (progress == null) progress = await AcceptAsync(role.Id, book, key);
                return new CrfQuestReply(0, Progress: progress, KillCount: quest.KillCount);
            }
            if (progress == null || !progress.Completed && progress.Kills < quest.KillCount)
                return new CrfQuestReply(ErrorCodes.TaskRequirements);
            if (!progress.Completed && !await TurnInAsync(session, role.Id, quest, book, progress))
                return new CrfQuestReply(ErrorCodes.BagFull);
            return new CrfQuestReply(0, Progress: progress with { Completed = true }, KillCount: quest.KillCount);
        }
        catch (Exception error) when (error is IOException or SqliteException or DbQueueFullException)
        {
            LogWriteFailure(log, command, role.Id, error);
            return new CrfQuestReply(ErrorCodes.Unknown);
        }
    }

    internal async Task<byte[]?> StageKillAsync(GameSession recipient, MonsterUnit monster)
    {
        if (Definition is not { } quest || monster.Group.CrfOwner != quest.Spawn
            || monster.RuntimeMap.Kind != RuntimeMapKind.PublicLine || recipient.RuntimeMap != monster.RuntimeMap
            || recipient.Role is not { } role || role.Id != monster.RewardRecipient)
            return null;
        var book = await ReadAsync(role.Id);
        string key = Key(quest);
        if (book.GetValueOrDefault(key) is not { Completed: false } progress || progress.Kills >= quest.KillCount)
            return null;
        book[key] = progress with { Kills = progress.Kills + 1 };
        return JsonSerializer.SerializeToUtf8Bytes(book);
    }

    private async Task<CrfQuestProgress> AcceptAsync(long role, Dictionary<string, CrfQuestProgress> book, string key)
    {
        var progress = new CrfQuestProgress(0, false);
        book.Add(key, progress);
        var tx = roles.NewTransaction();
        Write(tx, role, book);
        await roles.CommitAsync(tx, AcceptLabel);
        return progress;
    }

    private async Task<bool> TurnInAsync(GameSession session, long role, CrfQuestDefinition quest,
        Dictionary<string, CrfQuestProgress> book, CrfQuestProgress progress)
    {
        book[Key(quest)] = progress with { Completed = true };
        var settlement = new RewardSettlement(FormattableString.Invariant($"crf-quest/{role}/{Key(quest)}"), EconomyMutation.CrfQuestTurnIn);
        await character.ExchangeLockedAsync(session, new ExchangeRequest
        {
            Goods = [(quest.ItemId, quest.RewardCount)],
            RewardSettlement = settlement,
            Persist = tx => Write(tx, role, book)
        });
        return settlement.Committed;
    }

    private async Task<Dictionary<string, CrfQuestProgress>> ReadAsync(long role) =>
        await roles.ReadCrfQuestsAsync(role) is { } bytes
            ? JsonSerializer.Deserialize<Dictionary<string, CrfQuestProgress>>(bytes)
                ?? throw new InvalidDataException("Expected a CRF quest progress book.")
            : [];

    private static void Write(RoleItemPlanBuilder tx, long role, Dictionary<string, CrfQuestProgress> book) =>
        tx.RoleBlob(role, RoleStore.CrfQuestColumn, JsonSerializer.SerializeToUtf8Bytes(book));

    private static string Key(CrfQuestDefinition quest) => $"{quest.Id.Pack}/{quest.Id.Id}";

    [LoggerMessage(Level = LogLevel.Warning, Message = "CRF quest {Command} failed for role {Role}")]
    private static partial void LogWriteFailure(ILogger logger, CrfQuestCommand command, long role, Exception error);
}

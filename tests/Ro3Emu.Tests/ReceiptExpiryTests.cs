using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ro3Emu.Server;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Economy;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

/// <summary>Issue #667: old monster kill receipts are deleted whole, and the ledger audit accounts for them.</summary>
public sealed class ReceiptExpiryTests : IDisposable
{
    private readonly string _directory;
    private readonly AccountStore _accounts;
    private readonly RoleStore _roles;
    private readonly long _role;
    private readonly ServerOptions _options;
    private static readonly EconomyCatalog Catalog = new(new Dictionary<long, EconomyAssetKind>
    { [1] = EconomyAssetKind.Currency, [3] = EconomyAssetKind.Item });

    public ReceiptExpiryTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "ro3-expiry-" + Guid.NewGuid().ToString("N"));
        _options = new ServerOptions { DataDir = _directory, GameDataDir = SyntheticData.Dir };
        (_options.ReceiptRetention.Days, _options.ReceiptRetention.LedgerDays, _options.ReceiptRetention.MailDays) = (1, 1, 1);
        _options.ReceiptRetention.ExpireDays = 1;
        _accounts = new AccountStore(Options.Create(_options));
        _roles = new RoleStore(_accounts);
        _role = _roles.Create("expiry-account", 1, "Exp" + Guid.NewGuid().ToString("N")[..8], 1, 1000, 1)!.Id;
    }

    public void Dispose()
    {
        _accounts.Dispose();
        try { Directory.Delete(_directory, true); } catch (IOException) { }
    }

    private ReceiptRetention Retention() => new(Options.Create(_options), _accounts, TimeProvider.System, NullLogger<ReceiptRetention>.Instance);

    private static string KillKey() => $"kill/{Guid.NewGuid():N}/{Guid.NewGuid():N}/{Guid.NewGuid():N}";

    /// <summary>A kill under <paramref name="source"/>, its receipt dated <paramref name="old"/> ? long ago : now.</summary>
    private long Kill(string source, long exp, bool old = true)
    {
        string operation = Guid.NewGuid().ToString("N");
        var tx = _roles.NewTransaction();
        tx.ItemDelta(_role, [], []);
        var progress = _roles.LoadProgress(_role);
        progress.Exp = exp;
        tx.Progress(_role, progress);
        tx.WithEconomy(new EconomyMutation(operation, "expiry-account", _role, "monster-kill", "kill/roll/empty", source, 1_000_000,
            [], [], Encoding.UTF8.GetBytes("{\"drops\":[],\"exp\":" + exp + "}"),
            new EconomyRewardEvidence(1, exp - 10, 1, exp, 1, 0, 1, 0, 10, 0)));
        _roles.Commit(tx, "test/expiry-kill");
        if (old) FixtureSql.Execute(_accounts, "UPDATE operation_receipt SET recorded_utc_ms=1 WHERE operation_id=$op", ("$op", operation));
        return Count("SELECT commit_seq FROM operation_receipt WHERE operation_id=$op", operation);
    }

    private long Count(string sql, string? value = null)
    {
        using var db = _accounts.Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        if (value != null) command.Parameters.AddWithValue("$op", value);
        return command.ExecuteScalar() is long n ? n : 0;
    }

    private async Task ExpireAsync()
    {
        var retention = Retention();
        await retention.CompactAsync();
        await retention.ExpireAsync();
    }

    /// <summary>2026-11-28 00:00 UTC in milliseconds: the run time the quest-window cases are checked at.</summary>
    private const long Now = 1_795_824_000_000;

    [Theory]
    [InlineData("monster-kill", "kill/0123456789abcdef0123456789abcdef/0123456789abcdef0123456789abcdef/0123456789abcdef0123456789abcdef", true)]
    [InlineData("monster-kill", "monster:kill/terminal", false)]
    [InlineData("monster-kill", "kill/0123456789abcdef0123456789abcdef/0123456789abcdef0123456789abcdef", false)]
    [InlineData("gather-yield", "gather/0123456789abcdef0123456789abcdef/0123456789abcdef0123456789abcdef/0123456789abcdef0123456789abcdef", true)]
    [InlineData("gather-yield", "gather/direct/0123456789abcdef0123456789abcdef/0123456789abcdef0123456789abcdef", true)]
    [InlineData("gather-yield", "gather/node-7", false)]
    [InlineData("cd13e/character-exp", "exp/1000000001/0123456789abcdef0123456789abcdef", true)]
    [InlineData("cd13e/grant", "grant/1000000001/0123456789abcdef0123456789abcdef", true)]
    [InlineData("cd13e/grant", "job-exp-catchup/1000000001/3", false)]
    [InlineData("cd13c/cast-admit", "cd13c/cast-admit/1000000001/0123456789abcdef0123456789abcdef", true)]
    [InlineData("cd13c/skill-login-reconcile", "cd13c/skill-login-reconcile/1000000001/0123456789abcdef0123456789abcdef", true)]
    [InlineData("cd13b/emblem-login-reconcile", "cd13b/emblem-login-reconcile/1000000001/0123456789abcdef0123456789abcdef", true)]
    [InlineData("cd13c/skill-login-reconcile", "cd13c/life-login-reconcile/1000000001/0123456789abcdef0123456789abcdef", false)]
    [InlineData("cd13a/character-starter-kit", "cd13a/character-starter-kit/1000000001/0123456789abcdef0123456789abcdef", false)]
    [InlineData("cd13e/daily-reset", "daily-reset/1000000001/1/2/3/4", false)]
    [InlineData("cd13e/quest-award", "task/1000000001/10200190/3/1795132800/1794787200", true)] // both windows closed
    [InlineData("cd13e/quest-award", "task/1000000001/10200190/3/1795780800/1794787200", false)] // its day is still running
    [InlineData("cd13e/quest-award", "task/1000000001/10200190/3/1795132800/1795305600", true)] // its week still runs: the count tells it apart
    [InlineData("cd13e/quest-award", "task/1000000001/10200190/1/0/0", false)]
    [InlineData("monster-kill", "task/1000000001/10200190/3/1795132800/1794787200", false)]
    public void OnlyListedKindsUnderTheirBuildersKeyShapesExpire(string kind, string key, bool expected) =>
        Assert.Equal(expected, SingleUseSources.Expirable(kind, key, Now));

    [Fact]
    public void TheKillKeyTheServerMintsIsOneExpiryTakes() =>
        Assert.True(SingleUseSources.Expirable("monster-kill",
            new RewardSourceId(Guid.NewGuid().ToString("N"), RewardSourceId.ProcessRun, Guid.NewGuid().ToString("N")).Key, Now));

    [Fact]
    public async Task OldKillsAreDeletedWholeAndTheAuditCountsTheirGaps()
    {
        var opening = EconomySnapshotReader.Read(_accounts.DatabasePath, Catalog, "auto");
        string first = KillKey(), second = KillKey();
        Kill(first, 10);
        long kept = Kill("monster:other-shape", 20); // neither expiry nor compaction removes this future-dated witness
        FixtureSql.Execute(_accounts, "UPDATE operation_receipt SET recorded_utc_ms=$time WHERE commit_seq=$seq",
            ("$time", DateTimeOffset.UtcNow.AddDays(2).ToUnixTimeMilliseconds()), ("$seq", kept));
        Kill(second, 30);
        long recent = Kill(KillKey(), 40, old: false);

        await ExpireAsync();
        Assert.Equal(0, Count("SELECT COUNT(*) FROM operation_receipt WHERE source_key IN ('" + first + "','" + second + "')"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM operation_source WHERE source_key IN ('" + first + "','" + second + "')"));
        Assert.Equal(2, Count("SELECT COUNT(*) FROM operation_receipt WHERE command_kind='monster-kill'"));
        Assert.Equal(2, Count("SELECT SUM(expired) FROM economy_expiry"));
        Assert.Equal(40, _roles.LoadProgress(_role).Exp);

        var whole = EconomyLedgerReader.Read(_accounts.DatabasePath, Catalog, "auto", 0, recent);
        Assert.DoesNotContain(whole.Issues, i => i.Kind == EconomyIssueKind.Corruption);
        Assert.Contains(whole.Issues, i => i.Key == "ledger/expired");
        var closing = EconomySnapshotReader.Read(_accounts.DatabasePath, Catalog, "auto");
        var comparison = EconomyExactnessChecker.Check(opening, closing, whole);
        Assert.Equal(EconomyVerdict.NotMeasured, comparison.Verdict);
        Assert.DoesNotContain(comparison.Issues, i => i.Kind == EconomyIssueKind.Corruption);
        var legacy = EconomyExactnessChecker.Check(opening with { ProgressRevisions = new Dictionary<long, long>() },
            closing with { ProgressRevisions = new Dictionary<long, long>() }, whole);
        Assert.Equal(EconomyVerdict.NotMeasured, legacy.Verdict);
        Assert.Equal(2, whole.Receipts.Count(r => r.RewardEvidence != null));
        long expiredThrough = Count("SELECT MAX(to_seq) FROM economy_expiry");
        var after = EconomyLedgerReader.Read(_accounts.DatabasePath, Catalog, "auto", expiredThrough, recent);
        Assert.DoesNotContain(after.Issues, i => i.Key is "ledger/expired" or "ledger/expiry-cut");

        // A kept receipt between exact expiry ranges is still corruption.
        FixtureSql.Execute(_accounts, "DELETE FROM operation_source WHERE source_key='monster:other-shape'");
        FixtureSql.Execute(_accounts, "DELETE FROM operation_receipt WHERE source_key='monster:other-shape'");
        var tampered = EconomyLedgerReader.Read(_accounts.DatabasePath, Catalog, "auto", 0, recent);
        Assert.Contains(tampered.Issues, i => i.Kind == EconomyIssueKind.Corruption && i.Key.StartsWith("ledger/sequence/", StringComparison.Ordinal));
        Assert.Equal(EconomyVerdict.Fail, EconomyExactnessChecker.Check(opening, closing, tampered).Verdict);
    }

    [Fact]
    public async Task AQuestAwardOfAWeekStillRunningExpiresOnceItsDayClosed()
    {
        // The walk passes a receipt once: with a window under a week, waiting for the week would keep the award forever.
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long weekly = now - 3 * 86_400, daily = now - 86_400 - 43_200, recorded = (now - 86_400 - 21_600) * 1000;
        string task = $"task/{_role}/10200190/1/{daily}/{weekly}";
        var builder = _roles.NewTransaction();
        builder.ItemDelta(_role, [], []);
        builder.Add(new RoleAwardStatePlan(_role, _roles.LoadProgress(_role), [], "{}"u8.ToArray(), null, null, null, false));
        byte[] outcome = """{"Version":1,"Task":10200190,"Count":1,"AwardId":0}"""u8.ToArray();
        builder.WithEconomy(new EconomyMutation(Guid.NewGuid().ToString("N"), "expiry-account", _role, "cd13e/quest-award",
            Convert.ToHexString(SHA256.HashData(outcome)), task, recorded, [], [], outcome,
            new EconomyRewardEvidence(1, 0, 1, 0, 1, 0, 1, 0, 0, 0)));
        _roles.Commit(builder, "test/expiry-quest");
        FixtureSql.Execute(_accounts, "UPDATE operation_receipt SET recorded_utc_ms=$at WHERE source_key=$task",
            ("$task", task), ("$at", recorded));
        await ExpireAsync();
        Assert.Equal(0, Count("SELECT COUNT(*) FROM operation_receipt WHERE source_key=$op", task));
    }

    [Fact]
    public async Task ExpiryPreservesAReceiptWhoseSealedEvidenceChanged()
    {
        string changed = KillKey(), healthy = KillKey();
        long sequence = Kill(changed, 10);
        long through = Kill(healthy, 20);
        var retention = Retention();
        Assert.Equal(2, await retention.CompactAsync());
        Assert.Equal(1, FixtureSql.Execute(_accounts,
            "UPDATE operation_receipt SET request_fingerprint='changed' WHERE commit_seq=$sequence", ("$sequence", sequence)));

        Assert.Equal(1, await retention.ExpireAsync());
        Assert.Equal(1, Count("SELECT COUNT(*) FROM operation_source WHERE source_key=$op", changed));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM operation_source WHERE source_key=$op", healthy));
        var ledger = EconomyLedgerReader.Read(_accounts.DatabasePath, Catalog, "auto", 0, through);
        string operation = Assert.Single(ledger.Receipts).OperationId;
        Assert.Contains(ledger.Issues, issue => issue.Kind == EconomyIssueKind.Corruption && issue.Key == "receipt/" + operation);
    }

    [Fact]
    public async Task AHistoricalCutInsideAnExpiryRangeChecksTheCountAndReportsOnlyRealGaps()
    {
        Kill(KillKey(), 10);
        long kept = Kill("monster:kept", 20);
        Kill(KillKey(), 30);
        await ExpireAsync();
        Assert.Equal(2, Count("SELECT COUNT(*) FROM economy_expiry"));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM economy_expiry WHERE from_seq<>to_seq OR expired<>1"));
        // Replace the exact runs with the counted batch an earlier writer would have produced.
        FixtureSql.Execute(_accounts, "DELETE FROM economy_progress_witness WHERE commit_seq IN (1,3); " +
            "DELETE FROM economy_expiry; INSERT INTO economy_expiry(from_seq,to_seq,expired) VALUES(1,3,2)");
        var retainedOnly = EconomyLedgerReader.Read(_accounts.DatabasePath, Catalog, "auto", kept - 1, kept);
        Assert.DoesNotContain(retainedOnly.Issues, i => i.Key.StartsWith("ledger/expir", StringComparison.Ordinal));
        Assert.True(retainedOnly.CompleteHistory);
        var cutWithGap = EconomyLedgerReader.Read(_accounts.DatabasePath, Catalog, "auto", 0, kept);
        Assert.Contains(cutWithGap.Issues, i => i.Key == "ledger/expired");
        Assert.DoesNotContain(cutWithGap.Issues, i => i.Kind == EconomyIssueKind.Corruption);

        FixtureSql.Execute(_accounts, "UPDATE economy_expiry SET expired=1");
        var damaged = EconomyLedgerReader.Read(_accounts.DatabasePath, Catalog, "auto", kept - 1, kept);
        Assert.Contains(damaged.Issues, i => i.Kind == EconomyIssueKind.Corruption && i.Key.StartsWith("ledger/expiry/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnUnreadableObligationStopsExpiryForTheRunAndNothingElse()
    {
        string kill = KillKey();
        Kill(kill, 10);
        FixtureSql.Execute(_accounts, "INSERT INTO dungeon_reward_obligation(source_key,role_id,room_id,activated,completed,state) "
            + "VALUES('dungeon:broken',$role,1,0,0,X'7B6E6F74')", ("$role", _role));
        var retention = Retention();
        await retention.CompactAsync();
        Assert.Equal(0, await retention.ExpireAsync());
        Assert.Equal(1, Count("SELECT COUNT(*) FROM operation_receipt WHERE source_key=$op", kill));
    }

    [Fact]
    public async Task AKillADungeonObligationNamesAndAnyKillAheadOfTheWatermarksStay()
    {
        string terminal = KillKey();
        byte[] dungeon = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new DungeonService.State());
        await new DungeonObligationStore(_accounts).FreezeAsync([new DungeonRewardObligation
        {
            Key = "dungeon:expiry:" + Guid.NewGuid().ToString("N"), RoleId = _role, RoomId = 7, SceneEntry = 10111, Success = true,
            DurationMs = 1000, NewRecord = false, BaseState = dungeon, NextState = dungeon, Goods = [], GuildId = 0,
            AuctionSourceType = 0, PlayBook = 0, AuctionTiers = [], RequiresKill = true, KillSourceKey = terminal,
        }]);
        Kill(terminal, 10);
        string pending = KillKey();
        Kill(pending, 20);

        _options.ReceiptRetention.LedgerDays = 0; // no pruning: nothing is behind both watermarks
        await ExpireAsync();
        Assert.Equal(0, Count("SELECT COUNT(*) FROM economy_expiry"));

        _options.ReceiptRetention.LedgerDays = 1;
        await ExpireAsync();
        Assert.Equal(1, Count("SELECT COUNT(*) FROM operation_receipt WHERE source_key=$op", terminal));
        Assert.Equal(0, Count("SELECT COUNT(*) FROM operation_receipt WHERE source_key=$op", pending));
    }
}

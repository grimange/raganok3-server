using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Content;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

internal sealed class CrfEncounterRun(CrfEncounterDefinition definition, RuntimeMapKey map, int day,
    DateTimeOffset expiresAt, TimeProvider clock)
{
    internal CrfEncounterDefinition Definition { get; } = definition;
    internal RuntimeMapKey Map { get; } = map;
    internal int Day { get; } = day;
    internal DateTimeOffset ExpiresAt { get; } = expiresAt;
    internal List<MonsterUnit> Units { get; } = [];
    internal Dictionary<long, int> Kills { get; } = [];
    internal bool Opening { get; set; } = true;
    internal bool Closed { get; set; }
    internal bool IsLive => !Closed && clock.GetUtcNow() < ExpiresAt;
    internal Task? Cleanup { get; set; }
    internal bool SweepingCorpses { get; set; }
    internal int PendingRewards { get; set; }
}

/// <summary>Public-line CRF encounters. The calendar owns timing and runtime actors belong to a single spent window.</summary>
internal sealed partial class CrfEncounterService(GameCalendar calendar, GameLoop loop, PublicLineManager lines, MonsterService monsters, World world,
    CharacterService character, AccountStore accounts, ILogger<CrfEncounterService> log) : IGameTicker
{
    private readonly record struct Scope(CrfContentId Id, RuntimeMapKey Map);
    private readonly record struct Window(int Day, DateTimeOffset Starts, DateTimeOffset Ends);
    private readonly Dictionary<Scope, CrfEncounterRun> _runs = [];
    private readonly Dictionary<Scope, int> _spent = [];
    private readonly HashSet<CrfEncounterRun> _settling = [];
    private CrfEncounterDefinition[] _definitions = [];
    private TimeSpan _nextScan;

    internal bool HasDefinitions => _definitions.Length != 0;

    internal async Task PublishAsync(CrfEncounterDefinition[] definitions)
    {
        if (definitions.Length == 0) return;
        var selected = definitions.ToDictionary(definition => definition.Id.Qualified, StringComparer.Ordinal);
        var spent = await accounts.WriteAsync<CrfEncounterWindowPlan.Spent[]>(
            new CrfEncounterWindowPlan.Initialize(calendar.Today.DayNumber));
        foreach (var window in spent)
            if (selected.TryGetValue(window.Id, out var definition) && definition.Scene == window.Scene)
                _spent.Add(new(definition.Id, RuntimeMapKey.Public(window.Scene, window.Line)), window.Day);
        _definitions = definitions;
        lines.HasPendingWork.Subscribe(map => _runs.Values.Any(run => run.Map == map && run.Opening)
            || _settling.Any(run => run.Map == map));
        lines.Retiring.Subscribe(RetireAsync, order: PublicLineManager.RetireOrderMvp);
    }

    internal int? OfferedWindow(GameSession session, CrfEncounterDefinition definition)
    {
        var now = calendar.Clock.GetUtcNow();
        if (session.Progress is not { } progress || progress.Level < definition.MinimumLevel) return null;
        return Available(definition, session.RuntimeMap, now, out var window) ? window.Day : null;
    }

    internal Task<bool> StartAsync(GameSession session, CrfEncounterDefinition definition, long expectedDay) =>
        OfferedWindow(session, definition) == expectedDay
            ? ActivateAsync(definition, session.RuntimeMap, expectedDay) : Task.FromResult(false);

    private Window CurrentWindow(CrfEncounterDefinition definition, DateTimeOffset now)
    {
        var day = GameCalendar.GameDayOf(now, calendar.Zone);
        var date = definition.OpensAt.Hour < GameCalendar.ResetHour ? day.AddDays(1) : day;
        var starts = GameCalendar.ToZoneOffset(date.ToDateTime(definition.OpensAt), calendar.Zone);
        var reset = GameCalendar.DayStartOf(day.AddDays(1), calendar.Zone);
        var ends = starts.AddSeconds(definition.WindowSeconds);
        return new(day.DayNumber, starts, ends < reset ? ends : reset);
    }

    private bool Available(CrfEncounterDefinition definition, RuntimeMapKey map, DateTimeOffset now, out Window window)
    {
        window = CurrentWindow(definition, now);
        if (map.SceneEntry != definition.Scene || !lines.IsOpen(map)) return false;
        var scope = new Scope(definition.Id, map);
        return now >= window.Starts && now < window.Ends
            && !_runs.ContainsKey(scope) && _spent.GetValueOrDefault(scope, -1) < window.Day;
    }

    private async Task<bool> ActivateAsync(CrfEncounterDefinition definition, RuntimeMapKey map, long expectedDay)
    {
        var now = calendar.Clock.GetUtcNow();
        if (!Available(definition, map, now, out var window) || window.Day != expectedDay) return false;
        var deadline = now.AddSeconds(definition.DurationSeconds);
        var scope = new Scope(definition.Id, map);
        var run = new CrfEncounterRun(definition, map, window.Day, deadline < window.Ends ? deadline : window.Ends, calendar.Clock);
        _runs.Add(scope, run); // fence both activation paths and extra-line retirement through the write
        bool activated = false;
        try
        {
            activated = await accounts.WriteAsync<bool>(new CrfEncounterWindowPlan(definition.Id.Qualified, map.SceneEntry, map.Id, window.Day));
            _spent[scope] = window.Day;
            if (!activated) return false;
            await SpawnAsync(run);
            if (run.IsLive) return true;
            await CloseAsync(run);
        }
        catch (Exception error) when (activated || CrfQuestService.IsQuestWriteFailure(error))
        {
            LogFailure(log, definition.Id.Qualified, map, error);
            await CloseAsync(run);
        }
        finally
        {
            run.Opening = false;
            if (run.Units.Count == 0 || run.Cleanup?.IsCompletedSuccessfully == true) ReleaseRun(run);
        }
        return false;
    }

    private async Task SpawnAsync(CrfEncounterRun run)
    {
        var definition = run.Definition;
        for (int i = 0; i < definition.Population && run.IsLive; i++)
            if (await monsters.SpawnCrfEncounterAsync(run, definition.Points[i]) == null)
                throw new InvalidOperationException("Could not spawn encounter monster on its public line.");
    }

    public void Tick(GameTime time)
    {
        if (time.Now < _nextScan) return;
        _nextScan = time.Now + TimeSpan.FromSeconds(1);
        foreach (var run in _runs.Values.ToArray())
        {
            if (!run.IsLive || !run.Opening && run.Units.All(unit => unit.Dead || unit.Removed))
            {
                if (run.Cleanup == null) loop.TrackRuntimeDetached("CRF encounter close", () => CloseAsync(run));
            }
            else if (!run.Opening && !run.SweepingCorpses && run.Units.Any(unit => unit.Dead && !unit.Removed))
                loop.TrackRuntimeDetached("CRF encounter corpses", () => SweepCorpsesAsync(run));
        }
        StartScheduled();
    }

    private void StartScheduled()
    {
        var now = calendar.Clock.GetUtcNow();
        foreach (var definition in _definitions)
        {
            var window = CurrentWindow(definition, now);
            if (now < window.Starts.AddSeconds(definition.AutoStartAfterSeconds) || now >= window.Ends) continue;
            foreach (var line in lines.Snapshot(definition.Scene))
                if (line.Players > 0 && Available(definition, line.Map, now, out _))
                    loop.TrackRuntimeDetached("CRF encounter start", () => ActivateAsync(definition, line.Map, window.Day));
        }
    }

    private async Task SweepCorpsesAsync(CrfEncounterRun run)
    {
        run.SweepingCorpses = true;
        try
        {
            foreach (var unit in run.Units)
                if (unit.Dead && !unit.Removed) await world.RemoveUnitAsync(unit);
        }
        finally { run.SweepingCorpses = false; }
    }

    private async Task RetireAsync(RuntimeMapKey map)
    {
        foreach (var run in _runs.Values.Where(run => run.Map == map).ToArray())
            await CloseAsync(run);
        foreach (var scope in _spent.Keys.Where(scope => scope.Map == map).ToArray())
            _spent.Remove(scope);
    }

    private async Task CloseAsync(CrfEncounterRun run)
    {
        run.Closed = true; // stop gameplay before awaiting actor presentation
        var cleanup = run.Cleanup ??= Task.WhenAll(run.Units.Select(world.RemoveUnitAsync));
        try { await cleanup; }
        catch
        {
            if (ReferenceEquals(run.Cleanup, cleanup)) run.Cleanup = null;
            throw;
        }
        if (!run.Opening) ReleaseRun(run);
    }

    private void ReleaseRun(CrfEncounterRun run)
    {
        var scope = new Scope(run.Definition.Id, run.Map);
        if (ReferenceEquals(_runs.GetValueOrDefault(scope), run)) _runs.Remove(scope);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "CRF encounter {Encounter} activation failed on {Map}")]
    private static partial void LogFailure(ILogger logger, string encounter, RuntimeMapKey map, Exception error);
}

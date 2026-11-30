using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Ro3Emu.Panel;

/// <summary>Returns immutable telemetry without entering the game executor.</summary>
public interface IPanelAutonomousPlayer
{
    PanelAutonomousReply? Read(long? role, long? after, string? epoch);
}

public sealed record PanelAutonomousReply(object Body, string ETag);

public sealed partial class PanelSite
{
    private readonly object _autonomousReadersLock = new();
    private readonly Dictionary<string, int> _autonomousReaders = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _autonomousConcurrent = new(2, 2);
    private long _autonomousMinute = -1;
    private int _autonomousReads;

    private Route[] AutonomousRoutes() =>
    [
        Get("/api/admin/autonomous-players", Access.Admin, AutonomousAsync),
        Get("/api/admin/autonomous-players/{}", Access.Admin, AutonomousAsync),
        Get("/api/admin/autonomous-players/{}/events", Access.Admin, AutonomousAsync),
    ];

    private async Task<Reply> AutonomousAsync(Call call)
    {
        if (call.Context.RequestServices.GetService<IPanelAutonomousPlayer>() is not { } source)
            return Reply.Error(404, "Autonomous player telemetry is disabled.");
        if (_ops.ListedRoleOf(call.Signed) != PanelRole.Admin || !_sessions.SecondFactor(call.SessionId))
            return Reply.Error(403, "A listed Admin with a verified second factor is required.");
        if (!_autonomousConcurrent.Wait(0)) return RateLimited(call);
        try
        {
            if (call.SessionId is not { } session || !AllowAutonomousRead(session)) return RateLimited(call);
            if (!(await _ops.TwoFactorAsync(call.Signed)).Enabled ||
                _ops.ListedRoleOf(call.Signed) != PanelRole.Admin || !_sessions.SecondFactor(call.SessionId))
                return Reply.Error(403, "A listed Admin with a verified second factor is required.");
            long? role = null;
            if (call.Args.Length != 0)
            {
                if (!long.TryParse(call.Args[0], NumberStyles.None, CultureInfo.InvariantCulture, out long id) || id <= 0)
                    return Reply.Error(400, "Invalid role.");
                role = id;
            }
            bool events = call.Context.Request.Path.Value?.EndsWith("/events", StringComparison.Ordinal) == true;
            string epoch = call.Query("epoch"), cursor = call.Query("after");
            long after = 0;
            if (epoch.Length > 32 || (epoch.Length != 0 && !Guid.TryParseExact(epoch, "N", out _)) ||
                (cursor.Length != 0 && !long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out after)) ||
                call.Context.Request.Query.Count > (events ? 2 : 0) ||
                call.Context.Request.Query.Keys.Any(key => key is not ("epoch" or "after")))
                return Reply.Error(400, "Invalid event cursor.");
            if (source.Read(role, events ? after : null, epoch) is not { } result)
                return Reply.Error(404, "Autonomous player unavailable.");
            call.Context.Response.Headers.ETag = result.ETag;
            return call.Context.Request.Headers.IfNoneMatch.ToString() == result.ETag
                ? new Reply(304, null) : Reply.Ok(result.Body);
        }
        finally { _autonomousConcurrent.Release(); }
    }

    private bool AllowAutonomousRead(string session)
    {
        long minute = Environment.TickCount64 / 60000;
        lock (_autonomousReadersLock)
        {
            if (_autonomousMinute != minute)
            {
                _autonomousMinute = minute;
                _autonomousReaders.Clear();
                _autonomousReads = 0;
            }
            int count = _autonomousReaders.GetValueOrDefault(session);
            if (count >= 15 || _autonomousReads >= 30) return false;
            _autonomousReaders[session] = count + 1;
            _autonomousReads++;
            return true;
        }
    }

    private static Reply RateLimited(Call call)
    {
        call.Context.Response.Headers.RetryAfter = "60";
        return Reply.Error(429, "Autonomous player telemetry is busy. Retry in one minute.");
    }
}

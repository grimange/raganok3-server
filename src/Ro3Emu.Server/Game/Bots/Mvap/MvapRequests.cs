using System.Collections.Immutable;

namespace Ro3Emu.Server.Game.Bots;

internal sealed record MvapCommandResult(int Code, long Role, string State);
internal sealed record MvapOperatorDecision(DateTimeOffset At, string Command, long? Target,
    int Code, string Reason, bool Allowed, bool Replay);
internal sealed record MvapOperatorAudit(long AuthenticationDenied, long Dropped,
    ImmutableArray<MvapOperatorDecision> Decisions);

/// <summary>Process-local lifecycle retries and a bounded, credential-free operator decision audit.</summary>
internal sealed class MvapRequests(TimeProvider clock)
{
    internal const string KeyHeader = "Idempotency-Key";
    private const int Limit = 128, StopReserve = 32, AuditLimit = 16;
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(15);
    private readonly object _gate = new();
    private readonly Dictionary<string, Request> _requests = new(StringComparer.Ordinal);
    private readonly Queue<MvapOperatorDecision> _audit = new(AuditLimit);
    private long _authenticationDenied, _dropped;

    internal static bool ValidKey(string? key) => key is { Length: >= 1 and <= 64 } &&
        key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    internal void DenyAuthentication() => Interlocked.Increment(ref _authenticationDenied);

    internal MvapOperatorAudit Audit()
    {
        lock (_gate)
            return new(Interlocked.Read(ref _authenticationDenied), _dropped, [.. _audit]);
    }

    internal MvapCommandResult Record(string command, long? role, MvapCommandResult result, bool replay = false)
    {
        lock (_gate)
        {
            if (_audit.Count == AuditLimit)
            {
                _audit.Dequeue();
                _dropped++;
            }
            _audit.Enqueue(new(clock.GetUtcNow(), command, role, result.Code, result.State, result.Code < 300, replay));
        }
        return result;
    }

    internal async Task<MvapCommandResult> RunAsync(string key, string command, long role, bool exactStop,
        Func<Task<MvapCommandResult>> execute)
    {
        Request request;
        bool replay;
        lock (_gate)
        {
            foreach (var (oldKey, old) in _requests)
                if (old.CompletedAt is { } completed && clock.GetElapsedTime(completed) >= Retention)
                    _requests.Remove(oldKey);
            replay = _requests.TryGetValue(key, out request!);
            if (replay)
            {
                if (request.Command != command || request.Role != role)
                    return Record(command, role, new(409, 0, "request_key_conflict"));
            }
            else
            {
                if (_requests.Count >= (exactStop ? Limit : Limit - StopReserve))
                    return Record(command, role, new(429, 0, "request_keys_full"));
                request = new(command, role);
                _requests.Add(key, request);
            }
        }

        if (replay)
            return Record(command, role, await request.Result.Task, replay: true);

        // A disconnected HTTP caller does not cancel an admitted command or its recorded outcome.
        try
        {
            request.Result.SetResult(Record(command, role, await execute()));
        }
        catch (Exception)
        {
            request.Result.SetResult(Record(command, role, new(500, 0, "command_failed")));
        }
        finally
        {
            lock (_gate) request.CompletedAt = clock.GetTimestamp();
        }
        return await request.Result.Task;
    }

    private sealed record Request(string Command, long Role)
    {
        public TaskCompletionSource<MvapCommandResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long? CompletedAt { get; set; }
    }
}

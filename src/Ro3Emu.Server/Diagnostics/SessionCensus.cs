using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Diagnostics;

/// <summary>
/// Who is connected, as the game loop last saw it. Session state changes only on the loop, so the HTTP endpoints read
/// this snapshot, taken on the loop once a second, instead of the live sessions: a session's map is several fields
/// (scene, line, instance) that a reader on another thread could see half changed.
/// </summary>
public sealed class SessionCensus(SessionRegistry sessions) : IGameTicker
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    private TimeSpan _due;
    private volatile Snapshot _current = Snapshot.Empty;

    /// <summary>The latest snapshot; empty until the loop's first tick.</summary>
    public Snapshot Current => _current;

    public void Tick(GameTime time)
    {
        if (time.Now < _due) return;
        _due = time.Now + Interval;
        _current = Take(sessions);
    }

    /// <summary>Counts the registered sessions; call it on the loop (or where nothing else changes them).</summary>
    public static Snapshot Take(SessionRegistry sessions)
    {
        int login = 0;
        List<Placement> roles = [];
        foreach (var session in sessions.All())
        {
            if (session.Role is not { } role) login++;
            else roles.Add(new Placement(session.RuntimeMap, session.SceneLoading, session.RolePositionReady, role.Id, role.Name, session.Account ?? "",
                session.Progress?.Career ?? role.Career, session.Progress?.Level ?? role.Level, StateOf(session),
                session.Handoff?.Destination));
        }
        return new Snapshot(DateTimeOffset.UtcNow, login, roles);
    }

    /// <param name="Login">Sessions without a selected role (role screen).</param>
    /// <param name="Roles">One entry per session with a selected role, loading or in the world.</param>
    public sealed record Snapshot(DateTimeOffset? CapturedUtc, int Login, IReadOnlyList<Placement> Roles)
    {
        public static readonly Snapshot Empty = new(null, 0, []);
    }

    private static string StateOf(GameSession session)
    {
        if (session.TransportLost) return "reconnecting";
        if (session.WorldState.SceneRecoveryRequired) return "recovery";
        if (!session.RolePositionReady) return "entering";
        return session.SceneLoading || session.Handoff != null ? "loading" : "inWorld";
    }

    public sealed record Placement(RuntimeMapKey Map, bool Loading, bool PositionReady, long RoleId, string Name, string Account,
        int Career, int Level, string State, RuntimeMapKey? Destination)
    {
        public bool InWorld => State == "inWorld";
        public bool Connected => State != "reconnecting";
    }
}

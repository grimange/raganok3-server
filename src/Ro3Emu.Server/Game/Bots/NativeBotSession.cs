using System.Diagnostics;
using Google.Protobuf;
using Romsg;

namespace Ro3Emu.Server.Game.Bots;

/// <summary>Normal native role screen, scene handoff and disconnect for SoloWorld channels.</summary>
internal static class NativeBotSession
{
    internal static Task SignInAsync(GameLoop loop, SessionRegistry sessions, GameSession session, string account) =>
        loop.InvokeAsync(async () =>
        {
            if (!await sessions.SignInAsync(session, account, register: true))
                throw new InvalidOperationException("Native role screen sign-in refused.");
            session.ClientAccount = account;
        });

    internal static async Task<bool> EnterAsync(GameLoop loop, GameMessageHandler messages,
        GameSession session, string account, long roleId, Func<bool> expectedScene, CancellationToken stop)
    {
        var select = new AccountLoginSelectRoleReq { Account = account, AreaId = 1, Id = roleId };
        await loop.InvokeAsync(() => messages.HandleAsync(session, MsgId.LoginRoleSelect, select.ToByteArray()));
        if (!await WaitAsync(loop, () => session.Role?.Id == roleId && session.SceneLoading && session.Handoff != null, stop))
            return false;
        if (!await loop.InvokeAsync(async () =>
        {
            if (!expectedScene() || session.Role?.Id != roleId || !session.SceneLoading || session.Handoff == null)
                return false;
            var loaded = new SceneLoadedReq { SceneId = session.SceneEntry, ViewMaxCount = 0, NameBoardMaxCount = 0 };
            await messages.HandleAsync(session, MsgId.SceneLoaded, loaded.ToByteArray());
            return true;
        })) return false;
        return await WaitAsync(loop, () => session.Role?.Id == roleId && !session.SceneLoading && session.Handoff == null, stop);
    }

    internal static Task DiscardAsync(GameLoop loop, SessionRegistry sessions, RoleSessionService roles, GameSession session) =>
        loop.InvokeAsync(() => DiscardOnLoopAsync(sessions, roles, session));

    internal static async Task DiscardOnLoopAsync(SessionRegistry sessions, RoleSessionService roles, GameSession session)
    {
        try { await roles.OnDisconnectedAsync(session); }
        finally { sessions.Unregister(session); }
    }

    private static async Task<bool> WaitAsync(GameLoop loop, Func<bool> done, CancellationToken stop)
    {
        long started = Stopwatch.GetTimestamp();
        while (!stop.IsCancellationRequested && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(15))
        {
            if (await loop.InvokeAsync(() => Task.FromResult(done()))) return true;
            await Task.Delay(TimeSpan.FromMilliseconds(50), stop);
        }
        return false;
    }
}

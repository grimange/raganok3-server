using Romsg;
using Ro3Emu.Server.Game.Messaging;

namespace Ro3Emu.Server.Game;

/// <summary>Session and scene publication shared by both profiles. Original owners participate only on a standard host.</summary>
public sealed class SessionMessages(RoleSessionService roleSessions, SceneService scene, DailyActivityService daily,
    TeamService teams, Ownership.RoleHandover handover, GuildService? guilds = null, DungeonService? dungeons = null) : IMessageModule
{
    private const string OwnedContinuation = "dispatcher/owned continuation";
    private const string IgnoredReport = "dispatcher/ignored report";

    public void Map(MessageRoutes routes)
    {
        // What the client sends before its role is in the world; anything else is refused until then.
        // NW_NetworkManager pings with HEARTBEAT from the moment it connects, before the account signs in.
        routes.AllowFrom(SessionStage.Connected, id => id == MsgId.Heartbeat);
        // LC_LoginManager on the role screen: LOGIN_ROLE_CREATE, LOGIN_ROLE_SELECT, and UPLOAD_CLIENT_SDK_INFO.
        routes.AllowFrom(SessionStage.RoleScreen,
            id => id is MsgId.LoginRoleCreate or MsgId.LoginRoleSelect or MsgId.UploadClientSdkInfo);
        MapSession(routes);
        MapSceneAndHeartbeat(routes);
    }

    private void MapSession(MessageRoutes routes)
    {
        routes.Map<AccountLoginCreateRoleReq>(MsgId.LoginRoleCreate, "handler", RouteAdmission.Account, roleSessions.CreateRoleAsync);
        routes.Map<AccountLoginSelectRoleReq>(MsgId.LoginRoleSelect, "handler", RouteAdmission.Runtime, roleSessions.SelectRoleAsync, runtimeOrigin: OwnedContinuation);
        routes.Map<WalkReq>(MsgId.Walk, "handler", RouteAdmission.Role, roleSessions.WalkAsync);
        routes.Map(MsgId.SaveSetting, "handler", RouteAdmission.Role, (session, _, body) =>
            roleSessions.SaveSettingAsync(session, SaveSettingReq.Parser.ParseFrom(body.Span), body));
        routes.Map(MsgId.Logout, "handover", RouteAdmission.Runtime, async session =>
        {
            await handover.Begin(session);
            await session.SendGameAsync(MsgId.Logout, new LogoutResp());
        }, runtimeOrigin: OwnedContinuation);
        routes.Map(MsgId.PreSwitchRole, "handler", RouteAdmission.Runtime,
            session => session.SendGameAsync(MsgId.PreSwitchRole, new PreSwitchRoleResp { Result = 0 }),
            runtimeOrigin: OwnedContinuation);
        routes.Map(MsgId.ClientEnterMainUi, "handler", RouteAdmission.Role,
            session => session.SendGameAsync(MsgId.ClientEnterMainUi, new ClientEnterRes { NewLv = 0 }));
        routes.Map(MsgId.UploadClientSdkInfo, "handler", RouteAdmission.Runtime, _ => { },
            runtimeOrigin: IgnoredReport);
    }

    private void MapSceneAndHeartbeat(MessageRoutes routes)
    {
        routes.Map<SceneLoadedReq>(MsgId.SceneLoaded, "scene", RouteAdmission.Runtime, async (session, loadedReq) =>
        {
            var loadedRole = session.Role;
            var loadedAttachment = session.Attachment;
            long sceneGeneration = session.SceneGeneration;
            session.WorldState.NameBoardLimit = Math.Min(loadedReq.NameBoardMaxCount, 1000);
            if (!await scene.SceneLoadedAsync(session, loadedReq)) return; // a request of a connection that is gone
            using var scope = session.Owners is { } loadedOwners ? await roleSessions.EnterScenePublicationAsync(loadedOwners, session) : null;
            if (!ReferenceEquals(session.Role, loadedRole) || !ReferenceEquals(session.Attachment, loadedAttachment)
                || session.SceneGeneration != sceneGeneration) return;
            await teams.OnEnteredAsync(session);
            if (guilds == null) return;
            session.GuildOnlinePublished = true; // undo even if the publication throws after saving
            await guilds.OnlineChangedAsync(session, true);
            await guilds.SceneGuildIdAsync(session);
        }, runtimeOrigin: OwnedContinuation);
        routes.Map(MsgId.Heartbeat, "daily", RouteAdmission.Runtime, async session =>
        {
            // The pong first: it answered only after the role's reservation and the realm-wide guild maintenance, so a
            // player whose role was busy (or any guild member's) got no pong for seconds and the client dropped the
            // connection ("Reconnecting to server").
            await session.SendGameAsync(MsgId.Heartbeat, new Pong { ServerTimeMs = roleSessions.NowMs() });
            async Task OwnAsync()
            {
                await daily.ReconcileWindowsAsync(session);
                if (dungeons != null) await dungeons.ReconcileAsync(session);
            }
            if (session.Owners is { } owners && session.Role is { } role)
                await owners.RunSessionAsync("heartbeat",
                    [Ownership.ReservationKey.Role(role.Id), Ownership.ReservationKey.Lifecycle(role.Id)], session, OwnAsync);
            else await OwnAsync();
            if (guilds != null) await guilds.ReconcileOnHeartbeatAsync();
        }, runtimeOrigin: OwnedContinuation);
    }
}

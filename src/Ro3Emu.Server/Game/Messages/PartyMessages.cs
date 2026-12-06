using Romsg;
using Ro3Emu.Server.Game.Messaging;

namespace Ro3Emu.Server.Game;

internal static class PartyMessages
{
    internal static void Map(MessageRoutes routes, TeamService teams)
    {
        routes.Map<TeamCreateReq>(TeamService.TeamCreate, "teams", RouteAdmission.Economic, teams.CreateAsync);
        routes.Map(TeamService.TeamLeave, "teams", RouteAdmission.Economic, teams.LeaveAsync);
        routes.Map<InviteIntoTeamReq>(TeamService.TeamInvite, "teams", RouteAdmission.Economic, teams.InviteAsync);
        routes.Map<InviteeResp>(TeamService.TeamInviteeResp, "teams", RouteAdmission.Economic, teams.InviteeRespAsync);
    }

    internal static bool Includes(uint id) =>
        id is TeamService.TeamCreate or TeamService.TeamLeave or TeamService.TeamInvite or TeamService.TeamInviteeResp;
}

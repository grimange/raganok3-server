using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Accounts.Persistence;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server.Game;

public sealed partial class InstanceService
{
    internal async Task<Room?> CreateCrfAsync(long scene, IReadOnlyList<GameSession> sessions, Func<bool> current)
    {
        if (_scene.BornPoint(scene) == null || !current()) return null;
        List<Member> members = [];
        foreach (var session in sessions)
        {
            if (session.Role is not { } role || session.InstanceId != 0 || session.SceneLoading) return null;
            var point = new MapPoint(session.Position.X, session.Position.Y, session.Position.Z, session.Face);
            members.Add(new Member(session, session.SceneEntry, point, role, session.Attachment,
                session.SceneEntry, 0, session.SceneGeneration));
        }
        long id = await AllocateCrfRoomAsync(members);
        if (!current()) return null;
        var room = new Room(id, scene, members) { IsCrf = true };
        lock (_gate) _rooms.Add(id, room);
        return room;
    }

    private async Task<long> AllocateCrfRoomAsync(IReadOnlyList<Member> members)
    {
        for (int attempt = 0; ; attempt++)
        {
            var write = _roles.NewTransaction();
            foreach (var member in members)
            {
                var point = member.ReturnPoint;
                write.Add(new RoleIdentityWritePlan(RoleIdentityWriteKind.Position,
                    id: member.Role.Id, scene: member.ReturnScene, x: point.X, y: point.Y, z: point.Z, face: point.Face));
            }
            write.Add(new RoleIdentityWritePlan(RoleIdentityWriteKind.AllocateInstance));
            try
            {
                var receipts = await _roles.CommitAsync(write, "crf/dungeon-entry");
                return (long)(receipts[^1] ?? throw new InvalidOperationException("Missing private room identity."));
            }
            catch (OwnerRevisionConflictException) when (attempt == 0) { }
        }
    }

    internal Task<MonsterUnit?> SpawnCrfAsync(CrfDungeonRun run, int npcId, MapPoint point) =>
        _loop.TrackAsync("CRF room spawn", () => SpawnCoreAsync(run.Room, npcId, point, 10000, 10000, null, false, run));
}

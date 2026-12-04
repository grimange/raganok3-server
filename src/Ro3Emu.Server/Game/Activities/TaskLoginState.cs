using System.Text.Json;
using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Accounts;

namespace Ro3Emu.Server.Game;

internal static class TaskLoginState
{
    // A bot given a history by BotSeeder resumes its original tasks at that level.
    private static readonly SessionSlot<object> ResumeSlot = new(clearOnRoleReset: true);

    internal static void RequestResume(GameSession session) => session.SetSlot(ResumeSlot, new object());

    internal static bool TakeResumeRequest(GameSession session)
    {
        if (session.GetSlot(ResumeSlot) == null) return false;
        session.SetSlot(ResumeSlot, null);
        return true;
    }

    internal static DBTaskInfo Load(GameSession session, RoleStore roles, long roleId, out bool initialized)
    {
        var saved = roles.LoadTasks(roleId);
        initialized = saved != null;
        var tasks = session.Tasks = saved != null ? DBTaskInfo.Parser.ParseFrom(saved) : new DBTaskInfo();
        session.Activities.TaskRuntime = roles.LoadTaskRuntime(roleId) is { } runtime
            ? JsonSerializer.Deserialize<TaskRuntimeState>(runtime) ?? new() : new();
        return tasks;
    }

    internal static void NormalizeOriginal(DBTaskInfo tasks, Dictionary<long, TaskService.TaskDef> defs)
    {
        // Unknown ids break the client's decoder for the update that contains them.
        foreach (var id in tasks.Infos.Keys.Where(id => !defs.ContainsKey(id)).ToList()) tasks.Infos.Remove(id);
        foreach (var id in tasks.CompleteTaskNum.Keys.Where(id => !defs.ContainsKey(id)).ToList()) tasks.CompleteTaskNum.Remove(id);
        foreach (var info in tasks.Infos.Values) NormalizeSlots(info, defs[info.TaskId]);
    }

    internal static Task LoginSandboxAsync(GameSession session, RoleStore roles, Dictionary<long, TaskService.TaskDef> defs)
    {
        if (session.Role is not { } role) return Task.CompletedTask;
        var tasks = Load(session, roles, role.Id, out bool initialized);
        TakeResumeRequest(session);
        // Selection stages initialization in its normal commit before publishing login datasets.
        if (!initialized) roles.SaveTasks(role.Id, tasks.ToByteArray());
        return session.Profile.DeferTaskSync ? Task.CompletedTask : SyncSandboxAsync(session, tasks, defs);
    }

    internal static Task SyncSandboxAsync(GameSession session, DBTaskInfo tasks, Dictionary<long, TaskService.TaskDef> defs)
    {
        var view = new DBTaskInfo();
        foreach (var (id, count) in tasks.CompleteTaskNum)
            if (count > 0 && defs.ContainsKey(id)) view.CompleteTaskNum[id] = count;
        foreach (var (id, info) in tasks.Infos)
        {
            if (info.Status != TaskState.Delivery || info.TaskId != id || !defs.TryGetValue(id, out var def)) continue;
            var entry = info.Clone();
            entry.Follow = false;
            NormalizeSlots(entry, def);
            view.Infos[id] = entry;
        }
        // The client decodes empty maps as nil. This known, inactive CRF entry is wire-only.
        const long first = TaskService.FirstTask;
        if (view.Infos.Count == 0)
        {
            var entry = new TaskInfo { TaskId = first };
            NormalizeSlots(entry, defs[first]);
            view.Infos[first] = entry;
        }
        EnsureCompletionMap(view);
        return CharacterService.SyncAsync(session, TaskService.TaskInfoSync, view);
    }

    internal static void EnsureCompletionMap(DBTaskInfo tasks)
    {
        if (tasks.CompleteTaskNum.Count == 0) tasks.CompleteTaskNum[TaskService.FirstTask] = 0;
    }

    private static void NormalizeSlots(TaskInfo info, TaskService.TaskDef def)
    {
        int slots = Math.Max(1, def.Targets.Length);
        while (info.CompleteNum.Count < slots) info.CompleteNum.Add(0);
        while (info.CompleteNum.Count > slots) info.CompleteNum.RemoveAt(info.CompleteNum.Count - 1);
    }
}

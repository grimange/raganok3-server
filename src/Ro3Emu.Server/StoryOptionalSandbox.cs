using System.Net;
using Microsoft.Extensions.Options;
using Ro3Emu.Server.Accounts;
using Ro3Emu.Server.Content;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;
using Ro3Emu.Server.Game;
using Ro3Emu.Server.Maps;

namespace Ro3Emu.Server;

/// <summary>CRF desktop rules for a realm whose progression is independent of original quests.</summary>
internal static class StoryOptionalSandbox
{
    // enum_FunctionType: Bag, its item view, and Map.
    internal const int Bag = 26, BagItems = 2601, Map = 57;
    // Lua_GameDefine.enum_SceneType: MainCity, OutSide, Cave.
    private const int City = 0, Field = 1, Cave = 6;
    private const string DataMarker = ".crf-story-optional";

    internal static void Configure(ServerOptions options, IConfiguration configuration, bool requireExplicitOpenContent)
    {
        if (options.CrfContentPackDir is { } packDir
            && (options.StoryOptionalSpawnScene <= 0 || !Path.IsPathFullyQualified(packDir)))
            throw new InvalidOperationException("CrfContentPackDir requires the CRF desktop profile and an absolute pack directory.");
        if (options.CrfContentPackDirs.Length > 0 && (options.StoryOptionalSpawnScene <= 0 || options.CrfContentPackDir != null
            || options.CrfContentPackDirs.Any(dir => string.IsNullOrWhiteSpace(dir) || !Path.IsPathFullyQualified(dir))))
            throw new InvalidOperationException("CrfContentPackDirs requires the CRF desktop profile, absolute directories and no CrfContentPackDir.");
        ValidateContentManagement(options);
        if (options.StoryOptionalSpawnScene == 0) return;
        if (options.StoryOptionalSpawnScene < 0)
            throw new InvalidOperationException("StoryOptionalSpawnScene must be a positive MapConfig id or zero for the standard realm.");
        if (options.OpenContent.Enabled || options.GmOpenWhenEmpty != false || options.GmAccounts.Length != 0
            || requireExplicitOpenContent && configuration.GetValue<bool?>("Ro3Emu:OpenContent:Enabled") != false)
            throw new InvalidOperationException("The CRF desktop requires OpenContent:Enabled=false, GmOpenWhenEmpty=false and an empty GM account list.");
        if (!IPAddress.TryParse(options.PublicHost, out var advertised)
            || advertised.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || !IPAddress.IsLoopback(advertised)
            || !options.LocalOnly() || !advertised.Equals(options.ListenAddress())
            || configuration.GetSection("Kestrel:Endpoints").GetChildren().Any())
            throw new InvalidOperationException("The CRF desktop requires matching loopback bind and advertised IPs and its three local ports.");
        int[] ports = [options.HttpPort, options.MicroGatePort, options.GameGatePort];
        if (ports.Any(p => p is < 1 or > 65535) || ports.Distinct().Count() != ports.Length)
            throw new InvalidOperationException("The CRF desktop requires three distinct HTTP, micro and game ports.");
        ValidateDirectories(options);

        if (!options.CrfManageContent) options.Panel.Enabled = false;
        options.Voice.Port = 0;
        options.ChatVoice.Enabled = false;
        options.Updates.Check = false;
        options.Feedback.DiscordWebhookUrl = null;
        options.SoloWorld.Bots = 0;
        options.PreloadGameData = true;
    }

    private static void ValidateContentManagement(ServerOptions options)
    {
        if (options.CrfContentRecovery && !options.CrfManageContent)
            throw new InvalidOperationException("CrfContentRecovery requires CrfManageContent.");
        if (!options.CrfManageContent) return;
        if (options.StoryOptionalSpawnScene <= 0 || options.CrfContentPackDir != null || options.CrfContentPackDirs.Length > 0)
            throw new InvalidOperationException("CrfManageContent requires the CRF desktop and an unset CrfContentPackDir and CrfContentPackDirs.");
        if (!options.Panel.Enabled || !options.LocalOnly() || !options.PanelListenAddress().Equals(options.ListenAddress()))
            throw new InvalidOperationException("CrfManageContent requires the panel on the desktop loopback address with no proxy or public URL.");
        if (options.Panel.Port is < 1 or > 65535 || options.Panel.Port == options.HttpPort
            || options.Panel.Port == options.MicroGatePort || options.Panel.Port == options.GameGatePort)
            throw new InvalidOperationException("CrfManageContent requires a separate local panel port.");
        options.Panel.Registration = false;
    }

    // Run during option resolution: the CLI can process a pending restore before it constructs the host.
    private static void ValidateDirectories(ServerOptions options)
    {
        if (!Path.IsPathFullyQualified(options.DataDir) || options.GameDataDir is not { } catalogue
            || !Path.IsPathFullyQualified(catalogue))
            throw new InvalidOperationException("The CRF desktop requires separate absolute DataDir and GameDataDir paths.");

        // Use the same normalized paths for validation and for every subsequent file operation.
        string state = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.DataDir));
        catalogue = Path.TrimEndingDirectorySeparator(Path.GetFullPath(catalogue));
        if (!Directory.Exists(catalogue) || ContainsPath(state, catalogue) || ContainsPath(catalogue, state))
            throw new InvalidOperationException("The CRF desktop requires separate absolute DataDir and GameDataDir paths and an existing catalogue.");
        CheckDirectoryTree(catalogue);
        CheckDirectoryTree(state);
        if (!File.Exists(Path.Combine(state, DataMarker)) && Directory.Exists(state) && Directory.EnumerateFileSystemEntries(state).Any())
            throw new InvalidOperationException("The CRF desktop requires an empty disposable DataDir on first launch.");
        options.GameDataDir = catalogue;
        options.DataDir = state;
    }

    private static void CheckDirectoryTree(string path)
    {
        var root = new DirectoryInfo(path);
        for (var parent = root; parent != null; parent = parent.Parent)
        {
            try { RejectLink(parent.FullName, File.GetAttributes(parent.FullName)); }
            catch (FileNotFoundException) { } // State and its parents may be created on the first start.
            catch (DirectoryNotFoundException) { }
        }
        if (!root.Exists) return;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                RejectLink(entry.FullName, entry.Attributes);
                if (entry is DirectoryInfo child) pending.Push(child);
            }
    }

    private static void RejectLink(string path, FileAttributes attributes)
    {
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException($"The CRF desktop requires link-free state and catalogue paths: {path}");
    }

    internal static void CheckDataDirectory(ServerOptions options)
    {
        string marker = Path.Combine(options.DataDir, DataMarker);
        bool sandbox = options.StoryOptionalSpawnScene > 0;
        if (File.Exists(marker))
        {
            if (sandbox) return;
            throw new InvalidOperationException("This data directory belongs to the CRF story-optional profile.");
        }
        if (!sandbox) return;
        Directory.CreateDirectory(options.DataDir);
        using var profileMarker = new FileStream(marker, FileMode.CreateNew);
    }

    private static bool ContainsPath(string parent, string path)
    {
        string relative = Path.GetRelativePath(parent, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    internal static ReadOnlySpan<long> Functions => [FunctionService.SkillFunction, Bag, BagItems, Map];

    internal static bool AllowsFunction(long id) => Functions.Contains(id);

    internal static bool AllowsMessage(uint id) => id switch
    {
        CombatService.UseSkill or CombatService.LockEnemy or CombatService.SkillInterrupt or CombatService.Relive
            or SkillService.SwitchPlan or SkillService.RenamePlan or SkillService.PlanUpdate or SkillService.QueueUpdate
            => AllowsFunction(FunctionService.SkillFunction),
        CharacterService.PackItems => AllowsFunction(Bag),
        SceneService.SceneTeleport or SceneService.NpcInteraction or MsgId.SceneLineInfo or MsgId.SwitchSceneLine => AllowsFunction(Map),
        ShopService.BuyCommodity or ShopService.BatchBuyCommodity or DungeonService.Leave => true,
        _ when PartyMessages.Includes(id) => true,
        MsgId.Heartbeat or MsgId.LoginRoleCreate or MsgId.LoginRoleSelect or MsgId.UploadClientSdkInfo
            or MsgId.PreSwitchRole or MsgId.Logout or MsgId.SceneLoaded or MsgId.ClientEnterMainUi or MsgId.SaveSetting
            or MsgId.Walk or MsgId.ChangeFace or GuideService.UpdateGuide or GuideService.CompleteGuide => true,
        _ => false,
    };

    internal static bool IsPublicScene(GameData data, long scene) => MapConfig.Get(data, scene)?.SceneType is City or Field or Cave;

    internal static bool AllowsMicroCall(string service, string method) => (service, method) is
        ("LoginService", "verifySdk" or "getRoleInfo") or ("PhonestGate", "bind" or "unbind" or "refreshAuth")
        or ("ClusterRecommendService", "getRecommendCluster");
}

internal sealed class StoryOptionalPreload(
    IOptions<ServerOptions> options, WorldData world, GameData data, SceneService scenes, SkillService skills,
    CrfQuestService quests, CrfActionService actions, CrfEncounterService encounters, AccountStore accounts,
    CrfContentService? content = null) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        ValidateSpawn();
        if (content != null)
        {
            var revision = await content.ReadSelectedAsync();
            if (options.Value.CrfContentRecovery) return;
            await ActivateAsync(content.Load(revision));
            content.Running = revision.Info.Id;
            return;
        }
        string[] directories = options.Value.CrfContentPackDir is { } directory ? [directory] : options.Value.CrfContentPackDirs;
        if (directories.Length > 0) await ActivateAsync(CrfPackLoader.Load(directories, world, data, scenes));
    }

    private void ValidateSpawn()
    {
        long scene = options.Value.StoryOptionalSpawnScene;
        if (!StoryOptionalSandbox.IsPublicScene(data, scene) || scenes.Unplaceable(scene) != null
            || world.Map(scene) is not { Nav: not null, Born: { } born } map || !WalkableBorn(map, born))
            throw new InvalidOperationException($"StoryOptionalSpawnScene {scene} needs an enterable city, field or cave with a walkable born point and nav data.");
        int attackId = skills.NormalAttack(RoleSessionService.NoviceCareer);
        if (SkillConfig.Get(data, attackId) is not { SkillId: > 0 } attack || !attack.IsNormalAttack(data))
            throw new InvalidOperationException($"The CRF desktop requires the Novice normal attack SkillConfig row {attackId}.");
        if (TaskConfig.Get(data, TaskService.FirstTask) == null)
            throw new InvalidOperationException($"The CRF desktop requires the client-known TaskConfig row {TaskService.FirstTask} for task sync.");
    }

    private async Task ActivateAsync(CrfCatalogue catalogue)
    {
        if (catalogue.Quests.Length > 0)
            await accounts.WriteAsync<bool>(new CrfQuestActivationPlan(CrfQuestActivationPlan.Shapes(catalogue)));
        await encounters.PublishAsync(catalogue.Encounters);
        world.RegisterCrfCatalogue(catalogue.Placements);
        quests.Publish(catalogue.Quests);
        actions.Publish(catalogue.Dialogues);
    }

    private static bool WalkableBorn(MapWorld map, MapPoint born)
    {
        var ground = map.Grounded(born);
        return map.IsWalkable(ground.X, ground.Y, ground.Z);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

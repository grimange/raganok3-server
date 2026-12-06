using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Ro3Emu.Server;
using Ro3Emu.Server.Game;

namespace Ro3Emu.Tests;

public sealed partial class StoryOptionalSandboxTests
{
    // Audit the code of every partial, including inline construction and method groups inside callbacks.
    // Eligibility/preservation (e.g. whether an item is reserved) is shared. Feature effects have a separate owner.
    [Fact]
    public void SharedCharacterAndKillPathsCannotReferenceOriginalEffectImplementations()
    {
        string character = Path.Combine(ClientData.RepoRoot, "src", "Ro3Emu.Server", "Game", "Character");
        string[] shared = ["CharacterService", "CharacterStatsService", "RewardService"];
        HashSet<string> original = [nameof(StandardCharacterRecovery), nameof(AwardService), nameof(EquipmentFeatureStats),
            nameof(EquipmentStunts), nameof(EnchantService), nameof(PassPrivileges), nameof(ValhallaService), nameof(ParagonService),
            "TryRollBlueCards", "SaveJobExpCatchUp", "LoadJobExpCatchUp", "ApplyResonanceConversions", "MigrateBlueCardPlaceholdersAsync"];
        foreach (string file in Directory.EnumerateFiles(character, "*.cs"))
        {
            if (!shared.Contains(Path.GetFileName(file).Split('.')[0])) continue;
            var root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();
            var references = root.DescendantNodes().OfType<SimpleNameSyntax>()
                .Where(n => original.Contains(n.Identifier.ValueText))
                .Select(n => $"{Path.GetFileName(file)}:{n.GetLocation().GetLineSpan().StartLinePosition.Line + 1} {n.Identifier}").ToArray();
            Assert.Empty(references);
        }
    }

    private static void AssertDesktopTickers(GameLoop loop)
    {
        // Read the live roster on its owning loop. Public map lines and their rebalancer are demand-created.
        var field = typeof(GameLoop).GetField("_tickers", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var tickers = Assert.IsType<List<IGameTicker>>(field.GetValue(loop)).Select(t => t.GetType().Name);
        string[] fixedTickers = ["Deadlines", "MonsterService", "BuffService", "CombatService", "StealthEffects", "PassiveSkills",
            "TeamService", "DailyActivityService", "KillBagSync", "WorldCoreService", "NightCycleService", "CrfShopLifecycle", "PositionPersistence",
            "SettingsPersistence", "SessionCensus"];
        Assert.Equal(fixedTickers.Order(), tickers.Where(name => name is not ("MapInstance" or "Rebalancer")).Order());
    }

    [Fact]
    public void OnlyTheOriginalOwnersCanConnectOrInvokeTheirEffects()
    {
        var producers = new Dictionary<string, string[]>
        {
            ["TryRollBlueCards"] = ["StandardCharacterRecovery"], ["MigrateBlueCardPlaceholdersAsync"] = ["StandardCharacterRecovery"],
            ["LoadJobExpCatchUp"] = ["StandardCharacterRecovery"], ["SaveJobExpCatchUp"] = ["StandardCharacterRecovery"],
            ["MigrateAcquireTimeBoundItems"] = ["CharacterComposition"], ["PayJobExpCatchUpAsync"] = ["StandardCharacterRecovery", "CharacterComposition"],
            ["BoostDrops"] = ["ActivitiesComposition"], ["FieldExpModifier"] = ["DungeonComposition"],
            ["ApplyResonanceConversions"] = ["EquipmentFeatureStats"], ["EquipmentFeatureStats"] = ["CharacterComposition"],
            ["StandardCombatRestraints"] = ["CharacterComposition"], ["PlayerRestraints"] = ["StandardCombatRestraints"],
            ["JobResonance"] = ["StandardCombatRestraints", "PlayerRestraints"],
            ["TotemRestraint"] = ["StandardCombatRestraints", "PlayerRestraints"], ["TitleDamage"] = ["StandardCombatRestraints"],
            ["StandardCharacterRecovery"] = ["StandardCharacterRecovery", "CharacterComposition"]
        };
        var bindings = new Dictionary<string, string>
        {
            ["ConvertBaseOverflow"] = "ParagonService", ["RestoreLegacyExpiry"] = "CharacterComposition",
            ["SettleRankEntitlement"] = "CharacterComposition", ["ActiveDropQuest"] = "CharacterComposition",
            ["FieldAutoBattleExp"] = "DungeonComposition", ["ModifyKillDrops"] = "ActivitiesComposition"
        };
        foreach (string file in ServerSources())
        {
            string source = File.ReadAllText(file);
            if (!producers.Keys.Concat(bindings.Keys).Any(name => source.Contains(name, StringComparison.Ordinal))) continue;
            var root = CSharpSyntaxTree.ParseText(source).GetRoot();
            foreach (var name in root.DescendantNodes().OfType<SimpleNameSyntax>())
            {
                // The shared lookup returns the wire constant for an inactive school when there is no provider.
                if (name.Identifier.ValueText == nameof(JobResonance) && Owner(name) == nameof(CombatService)
                    && name.Parent is MemberAccessExpressionSyntax { Name.Identifier.ValueText: nameof(JobResonance.Inactive) }) continue;
                if (producers.TryGetValue(name.Identifier.ValueText, out var owners))
                    Assert.Contains(Owner(name), owners);
            }
            foreach (var assignment in root.DescendantNodes().OfType<AssignmentExpressionSyntax>())
                if (bindings.TryGetValue(CallName(assignment.Left), out var owner))
                    Assert.Equal(owner, Owner(assignment));
        }

        static string Owner(SyntaxNode node) => node.Ancestors().OfType<TypeDeclarationSyntax>().First().Identifier.ValueText;
    }

    private static IEnumerable<string> ServerSources()
    {
        string directory = Path.Combine(ClientData.RepoRoot, "src", "Ro3Emu.Server");
        return Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
            .Where(file => !Path.GetRelativePath(directory, file).Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj"));
    }

    private static string CallName(ExpressionSyntax expression) => expression switch
    {
        MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
        SimpleNameSyntax identifier => identifier.Identifier.ValueText,
        _ => expression.ToString()
    };

    [Fact]
    public void SharedLoadAndProgressionKeepTheirReviewedCallsAndAstralWrites()
    {
        var roots = ServerSources().Select(File.ReadAllText)
            .Where(s => s.Contains("ParagonLevel", StringComparison.Ordinal) || s.Contains("ParagonExp", StringComparison.Ordinal)
                || s.Contains("FinishLoadAsync", StringComparison.Ordinal))
            .Select(s => CSharpSyntaxTree.ParseText(s).GetRoot()).ToArray();
        var methods = roots.SelectMany(r => r.DescendantNodes().OfType<MethodDeclarationSyntax>()).ToArray();
        // These lifecycle and grant roots used to run conversions without consulting an admitted owner.
        Calls("Load", "LoadProgress LoadGmState Deserialize Load LoadBagState Clear LoadStatPlans MigrateEquipmentInstances MigrateBagPacks Invoke LoadEquipLevels LoadEquipmentPlans UnequipUnwearable LoadAutoDecompose ParseFrom Refresh");
        Calls("FinishLoadAsync", "Row Select Clone ToList AddItemCore Add NewTransaction ItemDelta Progress WithEconomy FamilyEconomy CommitAsync handler Refresh");
        Calls("ApplyExp", "BaseExpNeed ConvertBaseOverflow SkipFreeJobLevels MaxJobLevel JobExpNeed Min Max");
        var writes = new List<string>();
        foreach (var root in roots)
        {
            foreach (var assignment in root.DescendantNodes().OfType<AssignmentExpressionSyntax>().Where(a => IsAstral(a.Left)))
            {
                var owner = assignment.Ancestors().OfType<TypeDeclarationSyntax>().First().Identifier;
                var method = assignment.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault()?.Identifier;
                writes.Add($"{owner}.{method}: {assignment.WithoutTrivia()}");
            }
            Assert.DoesNotContain(root.DescendantNodes().OfType<PostfixUnaryExpressionSyntax>(), n => IsAstral(n.Operand));
            Assert.DoesNotContain(root.DescendantNodes().OfType<PrefixUnaryExpressionSyntax>(), n =>
                (n.IsKind(SyntaxKind.PreIncrementExpression) || n.IsKind(SyntaxKind.PreDecrementExpression)) && IsAstral(n.Operand));
        }
        string[] admitted = [
            "CharacterService.ApplyExp: (p.ParagonLevel, p.ParagonExp) = ConvertBaseOverflow(p.ParagonLevel, p.ParagonExp, overflow)",
            "CharacterService.CloneProgress: ParagonLevel = source.ParagonLevel", "CharacterService.CloneProgress: ParagonExp = source.ParagonExp",
            "CharacterService.CopyProgress: target.ParagonLevel = source.ParagonLevel", "CharacterService.CopyProgress: target.ParagonExp = source.ParagonExp",
            "CharacterInventoryService.StageExchangeGoods: (s.StagedProgress.ParagonLevel, s.StagedProgress.ParagonExp) = (s.NextProgress.ParagonLevel, s.NextProgress.ParagonExp)",
            "ParagonService.SetParagonLevelAsync: p.ParagonLevel = Math.Clamp(level, 1, max)", "ParagonService.SetParagonLevelAsync: p.ParagonExp = 0",
            "RoleStore.ReadProgress: ParagonLevel = r.GetInt32(11)", "RoleStore.ReadProgress: ParagonExp = r.GetInt64(12)",
            "TimedBattleService.CopyProgress: ParagonLevel = source.ParagonLevel", "TimedBattleService.CopyProgress: ParagonExp = source.ParagonExp",
            "PanelBackend.LiveState: ParagonLevel = progress.ParagonLevel", "PanelBackend.LiveState: ParagonExp = progress.ParagonExp"
        ];
        Assert.Equal(admitted.Order(), writes.Order());

        static bool IsAstral(ExpressionSyntax target) => target.DescendantNodesAndSelf().OfType<SimpleNameSyntax>()
            .Any(n => n.Identifier.ValueText is "ParagonLevel" or "ParagonExp");

        void Calls(string method, string allowed)
        {
            var body = Assert.Single(methods, m => m.Identifier.ValueText == method && m.Parent is ClassDeclarationSyntax { Identifier.ValueText: "CharacterService" });
            var calls = body.DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Select(call => CallName(call.Expression));
            Assert.Equal(allowed.Split(' ').Order(), calls.Distinct().Order());
        }
    }

    [Fact]
    public void DesktopProtocolRootsMatchTheQualifiedGameAndMicroOperations()
    {
        uint[] game = [MsgId.Heartbeat, MsgId.LoginRoleCreate, MsgId.LoginRoleSelect, MsgId.UploadClientSdkInfo, MsgId.PreSwitchRole,
            MsgId.Logout, MsgId.SceneLoaded, MsgId.ClientEnterMainUi, MsgId.SaveSetting, MsgId.Walk, MsgId.ChangeFace,
            GuideService.UpdateGuide, GuideService.CompleteGuide, CombatService.UseSkill, CombatService.LockEnemy, CombatService.SkillInterrupt,
            CombatService.Relive, SkillService.SwitchPlan, SkillService.RenamePlan, SkillService.PlanUpdate, SkillService.QueueUpdate,
            CharacterService.PackItems, SceneService.SceneTeleport, SceneService.NpcInteraction, MsgId.SceneLineInfo, MsgId.SwitchSceneLine,
            ShopService.BuyCommodity, ShopService.BatchBuyCommodity, DungeonService.Leave,
            TeamService.TeamCreate, TeamService.TeamLeave, TeamService.TeamInvite, TeamService.TeamInviteeResp];
        // Include every game message constant declared anywhere in the server, plus the unknown boundary.
        var ids = typeof(CharacterService).Assembly.GetTypes().Where(t => t.Namespace?.StartsWith("Ro3Emu.Server", StringComparison.Ordinal) == true)
            .SelectMany(t => t.GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
            .Where(f => f.IsLiteral && f.FieldType == typeof(uint)).Select(f => (uint)f.GetRawConstantValue()!);
        Assert.Equal(game.Order(), ids.Append(uint.MaxValue).Append(0u).Distinct().Where(StoryOptionalSandbox.AllowsMessage).Order());

        (string Service, string Method)[] micro = [("LoginService", "verifySdk"), ("LoginService", "getRoleInfo"), ("PhonestGate", "bind"),
            ("PhonestGate", "unbind"), ("PhonestGate", "refreshAuth"), ("ClusterRecommendService", "getRecommendCluster")];
        foreach (string service in micro.Select(x => x.Service).Append("Other").Distinct())
            foreach (string method in micro.Select(x => x.Method).Append("unknown"))
                Assert.Equal(micro.Contains((service, method)), StoryOptionalSandbox.AllowsMicroCall(service, method));
    }
}

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Romsg;
using Ro3Emu.Server.Content;

namespace Ro3Emu.Server.Game;

public sealed partial class SkillService
{
    internal bool UseCrfPlans { get; set; }

    // The desktop needs a usable 5025 view. Login and browsing never reconcile historical plans or progress.
    private DBSkillData CrfPlanView(GameSession session, byte[]? raw)
    {
        if (raw == null) return BuildFresh(session);
        DBSkillData plans;
        try { plans = LegacyJson(raw) ? ImportLegacyJson(session, raw) : DBSkillData.Parser.ParseFrom(raw); }
        catch (Exception ex) when (ex is JsonException or InvalidProtocolBufferException)
        {
            // Show authoritative progress, but refuse a paid edit of a plan we could not decode.
            plans = BuildFresh(session);
            plans.SkillAssignPlans[plans.CurrentPlanIndex].IsUnlock = false;
            return plans;
        }
        if (plans.SkillAssignPlans.Count < PlanCount)
        {
            var fresh = BuildFresh(session);
            while (plans.SkillAssignPlans.Count < PlanCount)
                plans.SkillAssignPlans.Add(fresh.SkillAssignPlans[plans.SkillAssignPlans.Count]);
        }
        if (plans.CurrentPlanIndex is < 0 or >= PlanCount) plans.CurrentPlanIndex = 0;
        return plans;
    }

    internal int CheckCrfRank(GameSession session, CrfSkillRank skill)
    {
        if (session.Progress is not { } p || session.Combat.SkillPlans is not { } plans
            || !plans.SkillAssignPlans[plans.CurrentPlanIndex].IsUnlock) return ErrorCodes.FeatureUnavailable;
        int group = skill.Group;
        if (!InTree(p.Career, group) || skill.RowId != RealId(group, skill.Level)) return ErrorCodes.SkillNotInTree;
        var current = plans.SkillAssignPlans[plans.CurrentPlanIndex];
        if (Math.Max(Initial(p, group), p.Skills.GetValueOrDefault(group)) < p.GrantedSkills.GetValueOrDefault(group)
            || Level(p, group) != skill.Level - 1 || skill.Level > MaxLevel(group)
            || current.SkillAssigns.GetValueOrDefault(group)?.SkillLevel >= skill.Level) return ErrorCodes.SkillMaxLevel;
        if (p.Level < InitialOf(group).Activation || UpgradeGroups().TryGetValue(group, out int advanced) && Level(p, advanced) > 0)
            return ErrorCodes.SkillPrerequisite;
        var candidate = CharacterService.GenreCloneProgress(p);
        candidate.Skills[group] = skill.Level;
        if (SkillPoints(candidate).GetValueOrDefault(TrainingRank(p.Career, group), -1) < 0) return ErrorCodes.SkillPointsShort;
        return PrerequisitesMet(candidate) ? 0 : ErrorCodes.SkillPrerequisite;
    }

    private int TrainingRank(int career, int group) => Rank(Tree(career).First(pair => pair.Group == group).Career);

    internal async Task<ExchangeRequest> StageCrfRankAsync(GameSession session, CrfSkillRank skill, ExchangeRequest exchange)
    {
        long role = session.Role?.Id ?? throw new InvalidOperationException("Training requires a selected role.");
        var raw = await _roles.ReadSkillPlansAsync(role);
        var plans = session.Combat.SkillPlans!.Clone();
        int index = plans.CurrentPlanIndex;
        var selected = plans.SkillAssignPlans[index];
        int rank = TrainingRank(session.Progress!.Career, skill.Group);
        var candidate = CharacterService.GenreCloneProgress(session.Progress);
        candidate.Skills[skill.Group] = skill.Level;
        int points = SkillPoints(candidate)[rank];
        ApplyTraining(selected, skill, rank, points);
        byte[] saved = TrainingBlob(raw, plans, skill, rank, points);
        return exchange with
        {
            StageProgress = progress => progress.Skills[skill.Group] = skill.Level,
            Persist = tx => tx.RoleBlob(role, "skill_plans", saved),
            Committed = () => session.Combat.SkillPlans = plans
        };
    }

    private static void ApplyTraining(SkillPlan plan, CrfSkillRank skill, int rank, int points)
    {
        if (!plan.SkillAssigns.TryGetValue(skill.Group, out var assignment))
            plan.SkillAssigns[skill.Group] = assignment = new SkillData();
        assignment.SkillId = skill.Group;
        assignment.SkillLevel = skill.Level;
        plan.SkillPoints[rank] = points;
        plan.SkillGenre = 0; // A manual allocation leaves the active preset, as in 31151.
    }

    private static byte[] TrainingBlob(byte[]? raw, DBSkillData view, CrfSkillRank skill, int rank, int points)
    {
        int index = view.CurrentPlanIndex;
        if (raw == null) return view.ToByteArray();
        if (LegacyJson(raw))
        {
            var document = JsonNode.Parse(raw)!.AsObject();
            var plans = document["Plans"]!.AsArray();
            while (plans.Count <= index) plans.Add(new JsonObject());
            var active = plans[index]!.AsObject();
            var levels = active["Levels"] ??= new JsonObject();
            if (levels is not JsonObject) throw new JsonException("Legacy skill levels must be an object.");
            levels[skill.Group.ToString(CultureInfo.InvariantCulture)] = skill.Level;
            active["Genre"] = 0;
            return JsonSerializer.SerializeToUtf8Bytes(document);
        }
        var saved = DBSkillData.Parser.ParseFrom(raw);
        while (saved.SkillAssignPlans.Count <= index)
            saved.SkillAssignPlans.Add(view.SkillAssignPlans[saved.SkillAssignPlans.Count].Clone());
        ApplyTraining(saved.SkillAssignPlans[index], skill, rank, points);
        return saved.ToByteArray();
    }
}

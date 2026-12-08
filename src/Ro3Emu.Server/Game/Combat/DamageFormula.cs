using System.Text.Json;
using Ro3Emu.Server.Data;
using Ro3Emu.Server.Data.Config;

namespace Ro3Emu.Server.Game;

/// <summary>
/// What _kDamageFormulaExtra adds to a skill's percentage. No client code outside config reads these names, so each shape is
/// read from the rows' text, whose numbers match the tuples: "T_AXadd0_etc" [1, 5, 2, 1] on Blitz Beat is "Every 20 AGI
/// increases this DMG by 1%". "_withlimit" [1, 10, 6, 1, 100] is "Luck Resonance 0.1%", and Resonance's text says "this skill's
/// percentage damage multiplier gains an Extra increase ... Active for up to @{2} STR", so the percentage alone gains it and the
/// stat stops at the limit. "AXaddBplus1_withlimit" [12, 115, 10000, 500] is Rolling Cutter's "(1 + ASPD * 0.12%)", from the
/// whole ASPD (owner's decision 2.11), which stops at 500%.
/// Source 2 or mode 3 tuples are amounts for their owners (shields, Resurrection), not a factor. Not read here: Lord of
/// Vermilion's AXadd_HitCount_ExtraDmg and Death Bound's T_0addAXY, whose text does not say what they do.
/// </summary>
internal static class DamageFormula
{
    private const long Caster = 1, FactorMode = 1, AspdShare = 114;
    private const int Aspd = 115;
    private const double BasisPoints = 10000.0;

    // Hit: dodge = FLEE/(FLEE + ParHit 600), attacker HIT adds back; HitRateRange [0.3, 1]; _iSkillHit 10000 never misses.
    internal static double HitRate(CombatService.Fighter a, CombatService.Fighter b, JsonElement skill) => NeverMisses(skill) ? 1
        : Math.Clamp(1 - b.Flee / (double)(b.Flee + 600) + a.Hit / (double)(a.Hit + 600) * 0.5, 0.3, 1.0);

    /// <summary>
    /// _iSkillHit 10000 never misses (inferred). The data sets it per row: nearly every damaging skill, physical and
    /// magic, and 444 monster normal attacks carry 10000; the players' normal attacks and 55 monster ones (MVP swings,
    /// GvG and Pet Tower monsters) carry 0 and roll against FLEE. So FLEE dodges players and those monsters, not the
    /// rest, as the data was set up (#bug-reports "163 FLEE, every attack hits" is that rule, not a bug).
    /// </summary>
    internal static bool NeverMisses(JsonElement skill) => new Data.Config.SkillConfig(skill).SkillHit >= 10000;

    internal static double CritRate(CombatService.Fighter a, CombatService.Fighter b, JsonElement skill) =>
        Math.Max(0, Math.Max(0, a.Cri - b.ResCri) + (a.Attributes?.Invoke(DamageAttributes.CritChance) ?? 0) - (b.Attributes?.Invoke(DamageAttributes.CritChanceTaken) ?? 0))
            / 10000.0 * GameData.Int(skill, "_iSkillCri") / 10000.0;

    internal static double CritMultiplier(CombatService.Fighter a, CombatService.Fighter b) => DamageAttributes.CritMultiplier(
        a.Attributes?.Invoke(DamageAttributes.CritDamage) ?? 0, b.Attributes?.Invoke(DamageAttributes.CritDamageTaken) ?? 0);

    /// <summary>
    /// What a hit's ratio multiplies. _iDmgType says it for nearly every row and always says which defense counts, but the text
    /// names another source on two physical skills: Magic Crasher and Magic Cannon, "Physical damage equal to MATK * 60%+10", and
    /// both Soul Destroyers, "Physical ATK*41%+Magic ATK*41%+42" (the row's one ratio, its text gives both the same).
    /// </summary>
    internal static double DamageSource(JsonElement skill, double atk, double matk, bool magic) => new Data.Config.SkillConfig(skill).SkillId switch
    {
        12201 or 14316 => matk, // 14316: Double Holy Light's "Neutral ranged Physical damage equal to your Magic ATK"
        15210 or 15240 => atk + matk,
        _ => magic ? matk : atk,
    };

    /// <summary>
    /// ATK * k / (k + DEF), k = ParDef * the attacker's level. PBDubugDamageFormulaEnum names it Formula_AParDef beside
    /// Formula_BPhysicsDef, A attacking and B hit, and LC_PlayerInfoHelper._doFormulaPhysicalDamageDec has that shape, though the
    /// panel can only use the player's own level. BaseLvConfig holds ParDef and ParMDef at 20 for all 100 levels. (owner's decision
    /// 2.11, inferred where the client does not compute it.)
    /// </summary>
    internal static double DefenseFactor(long attackerLevel, double defense)
    {
        double k = 20.0 * Math.Max(1, attackerLevel);
        return k / (k + Math.Max(0, defense));
    }

    /// <param name="branch">Which damage value the hit takes: a row with one formula per value (Pinpoint Attack) reads the same one.</param>
    internal static double Factor(SkillConfig skill, int branch, Func<int, long> stat)
    {
        var names = skill.DamageFormulaExtra;
        var tuples = skill.DamageParamExtra;
        int i = names.Length > 1 && branch < names.Length ? branch : 0;
        if (names.Length == 0 || i >= tuples.Length) return 1;
        return (names[i], tuples[i]) switch
        {
            ("AXaddBplus1", [var a, var attr, var b]) when b > 0 => 1 + a * Stat(stat, attr) / (double)b,
            ("AXaddBplus1_withlimit", [var a, var attr, var b, var limit]) when b > 0 => 1 + a * Math.Min(Stat(stat, attr), limit) / (double)b,
            ("T_AXadd0_etc", [Caster, var c, var attr, FactorMode]) => 1 + c * Stat(stat, attr) / BasisPoints,
            ("T_AXadd0_etc_withlimit", [Caster, var c, var attr, FactorMode, var limit]) => 1 + c * Math.Min(Stat(stat, attr), limit) / BasisPoints,
            ("T_AXadd0_etc_withlimit", [Caster, var c, var attr, var limit]) => 1 + c * Math.Min(Stat(stat, attr), limit) / BasisPoints, // Radiant Holy Light
            _ => 1,
        };
    }

    /// <summary>T_AXaddBadd3_etc [source, coefficient, attribute, flat] on a skill row, as it reads on the buff rows that heal by it (Breath
    /// Medicine [0,0,1,30], BuffRuleTables): the airship cannons' 5353001 and 5353501, [0,0,1,3000], the only two skill rows that have it.</summary>
    internal static long Flat(SkillConfig skill, int branch)
    {
        var names = skill.DamageFormulaExtra;
        int i = names.Length > 1 && branch < names.Length ? branch : 0;
        return names.Length > i && names[i] == "T_AXaddBadd3_etc" && skill.DamageParamExtra.Length > i
            && skill.DamageParamExtra[i] is [_, 0, _, var flat] ? flat : 0;
    }

    /// <summary>Heal's T_AXadd0_Xisskilllv [1, 10, 0, 1] is "Each Base Level increases Healing Volume by 0.1%": its heal, not its Undead hit.</summary>
    internal static double HealFactor(SkillConfig skill, Func<int, long> stat, long level) =>
        skill.DamageFormulaExtra is ["T_AXadd0_Xisskilllv", ..] && skill.DamageParamExtra is [[Caster, var c, 0, FactorMode], ..]
            ? 1 + c * Math.Max(0, level) / BasisPoints
            : Factor(skill, 0, stat);

    /// <summary>(inferred) 114 is the percent part of ASPD on the sheet, and Ambush's "Every 1% Attack Speed" means
    /// the ASPD a player sees. Its text says 0.2%, its tuple 10 (0.1%): the tuple counts.</summary>
    private static long Stat(Func<int, long> stat, long attr) => Math.Max(0, stat(attr == AspdShare ? Aspd : (int)attr));
}

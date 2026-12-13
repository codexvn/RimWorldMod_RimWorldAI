using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Verse;
using RimWorld;
using RimWorldMCP;
using RimWorldMCP.Helpers;

namespace RimWorldMCP.Tools
{
    public class Tool_GetDefenseStatus : ITool, IReadOnlyTool
    {
        public string Name => "get_defense_status";
        public string Description => "获取殖民地防御状态报告：殖民者武器与真实头/躯干护甲、阵地设施，以及基于原生袭击公式的下波敌军量化推演（支持 sim_points 试算假设点数）。";
        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                sim_points = new
                {
                    type = "number",
                    description = "可选：指定假设袭击点数（如 1500）试算对应规模的敌军人数、武器和护甲；不传则按当前真实袭击点数推演。"
                }
            }
        });

        public async Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            float? simPoints = null;
            if (args.HasValue && args.Value.TryGetProperty("sim_points", out var jPts) && jPts.ValueKind == JsonValueKind.Number)
            {
                float parsed = (float)jPts.GetDouble();
                if (parsed > 0f)
                    simPoints = parsed;
            }

            return await McpCommandQueue.DispatchAsync(() =>
            {
                var map = Find.CurrentMap;
                if (map == null)
                    return ToolResult.Error("当前没有可用地图。");

                var colonists = PawnsFinder.AllMaps_FreeColonistsSpawned.OrderBy(p => p.thingIDNumber).ToList();
                var sb = new StringBuilder();
                sb.AppendLine("## 防御状态报告");
                sb.AppendLine();

                // === 武器装备 ===
                sb.AppendLine("### 武器装备");
                sb.AppendLine();
                sb.AppendLine("| 殖民者 | 射击 | 近战 | 主武器 | 护甲 | 征召 |");
                sb.AppendLine("|--------|------|------|--------|------|------|");

                int rangedCount = 0;
                int meleeCount = 0;
                int unarmedCount = 0;
                int armoredCount = 0;
                int combatIncapableCount = 0;
                int meleeCapableCount = 0;

                foreach (var pawn in colonists)
                {
                    var name = pawn.Name?.ToStringShort ?? pawn.LabelShortCap;
                    var drafted = pawn.Drafted;
                    var draftedText = drafted ? "已征召" : "未征召";

                    // 战斗能力检查
                    bool isCombatIncapable = pawn.WorkTagIsDisabled(WorkTags.Violent);
                    if (isCombatIncapable)
                    {
                        name += " (非战斗人员)";
                        combatIncapableCount++;
                    }

                    // 射击和近战技能
                    string shootingSkill = "-";
                    string meleeSkill = "-";
                    if (pawn.skills != null)
                    {
                        try
                        {
                            var shooting = pawn.skills.GetSkill(SkillDefOf.Shooting);
                            shootingSkill = shooting != null ? shooting.Level.ToString() : "-";
                        }
                        catch (Exception ex) { McpLog.Warn($"[DefenseStatus] 读取技能失败: {ex.Message}"); }
                        try
                        {
                            var melee = pawn.skills.GetSkill(SkillDefOf.Melee);
                            meleeSkill = melee != null ? melee.Level.ToString() : "-";
                        }
                        catch (Exception ex) { McpLog.Warn($"[DefenseStatus] 读取技能失败: {ex.Message}"); }
                    }

                    // 近战适配判定：格斗者特性 / 高近战低射击
                    bool isBrawler = pawn.story?.traits?.HasTrait(TraitDefOf.Brawler) ?? false;
                    int meleeLevel = 0;
                    int shootingLevel = 0;
                    try { meleeLevel = pawn.skills?.GetSkill(SkillDefOf.Melee)?.Level ?? 0; } catch (Exception ex) { McpLog.Warn($"[DefenseStatus] 读取近战技能失败: {ex.Message}"); }
                    try { shootingLevel = pawn.skills?.GetSkill(SkillDefOf.Shooting)?.Level ?? 0; } catch (Exception ex) { McpLog.Warn($"[DefenseStatus] 读取射击技能失败: {ex.Message}"); }
                    bool isMeleeSuitable = isBrawler || (meleeLevel >= 8 && shootingLevel < 6);
                    if (isMeleeSuitable && !isCombatIncapable)
                    {
                        meleeCapableCount++;
                        if (isBrawler) name += " [格斗者]";
                    }

                    // 主武器
                    var weapon = "-";
                    var equipment = pawn.equipment;
                    if (equipment != null && equipment.Primary != null)
                    {
                        var primary = equipment.Primary;
                        weapon = primary.def?.label ?? primary.def?.defName ?? "???";
                        var quality = primary.TryGetComp<CompQuality>();
                        if (quality != null)
                            weapon += $" ({quality.Quality.GetLabel()})";

                        // 判断远程还是近战（仅战斗人员计入统计）
                        if (!isCombatIncapable)
                        {
                            if (primary.def?.IsRangedWeapon == true)
                                rangedCount++;
                            else if (primary.def?.IsMeleeWeapon == true)
                                meleeCount++;
                        }
                    }
                    else
                    {
                        if (!isCombatIncapable)
                            unarmedCount++;
                    }

                    // 护甲
                    var armorParts = new List<string>();
                    var apparel = pawn.apparel;
                    if (apparel != null)
                    {
                        var wornApparel = apparel.WornApparel;
                        if (wornApparel != null)
                        {
                            foreach (var ap in wornApparel)
                            {
                                var apLabel = ap.def?.label ?? ap.def?.defName ?? "???";
                                var apQuality = ap.TryGetComp<CompQuality>();
                                var qualitySuffix = apQuality != null ? $" ({apQuality.Quality.GetLabel()})" : "";
                                armorParts.Add($"{apLabel}{qualitySuffix}");
                            }
                        }
                    }

                    if (armorParts.Count > 0)
                        armoredCount++;

                    var armorText = armorParts.Count > 0 ? string.Join(", ", armorParts) : "无";

                    sb.AppendLine($"| {name} | {shootingSkill} | {meleeSkill} | {weapon} | {armorText} | {draftedText} |");
                }

                // === 真实护甲防御力（按部位统计穿戴衣物 + 天生护甲） ===
                sb.AppendLine();
                sb.AppendLine("### 护甲防御力（最高单层 锐/钝，括号为有效防护层数）");
                sb.AppendLine();
                sb.AppendLine("| 殖民者 | 头部(锐/钝) | 躯干(锐/钝) | 热能 |");
                sb.AppendLine("|--------|-------------|-------------|------|");

                foreach (var pawn in colonists)
                {
                    var name = pawn.Name?.ToStringShort ?? pawn.LabelShortCap;
                    try
                    {
                        var (headSharp, headBlunt, headLayers, torsoSharp, torsoBlunt, torsoLayers, maxHeat) = ComputeRealArmor(pawn);
                        string headText = FormatPartArmor(headSharp, headBlunt, headLayers);
                        string torsoText = FormatPartArmor(torsoSharp, torsoBlunt, torsoLayers);
                        sb.AppendLine($"| {name} | {headText} | {torsoText} | {maxHeat:P0} |");
                    }
                    catch (Exception ex)
                    {
                        McpLog.Warn($"[DefenseStatus] 读取护甲失败: {FormatExceptionChain(ex)}");
                        sb.AppendLine($"| {name} | - | - | - |");
                    }
                }

                // === 战斗力统计 ===
                sb.AppendLine();
                sb.AppendLine("### 战斗力统计");
                sb.AppendLine();
                sb.AppendLine($"- 远程火力: {rangedCount} 人 | 近战单位: {meleeCount} 人（适配近战 {meleeCapableCount} 人）| 无武器: {unarmedCount} 人 | 穿戴衣物: {armoredCount} 人"
                    + (combatIncapableCount > 0 ? $" | 非战斗人员: {combatIncapableCount} 人" : ""));

                // === 阵地设施 ===
                sb.AppendLine();
                sb.AppendLine("### 阵地设施");
                sb.AppendLine();

                // 统计炮塔
                var turrets = map.listerBuildings.AllBuildingsColonistOfClass<Building_Turret>()
                    .Where(t => t.GetComp<CompPowerTrader>() != null)
                    .ToList();

                var poweredTurrets = turrets.Count(t =>
                {
                    var comp = t.GetComp<CompPowerTrader>();
                    return comp != null && comp.PowerOn;
                });
                var totalTurrets = turrets.Count;

                // 统计迫击炮
                var mortars = map.listerBuildings.AllBuildingsColonistOfClass<Building_TurretGun>()
                    .Where(t => t.def.building.IsMortar)
                    .ToList();
                int totalMortars = mortars.Count;

                // 统计陷阱
                var traps = map.listerBuildings.AllBuildingsColonistOfClass<Building_Trap>();
                var totalTraps = traps?.Count() ?? 0;

                // 统计沙袋
                var sandbags = map.listerBuildings.AllBuildingsColonistOfDef(ThingDefOf.Sandbags);
                var totalSandbags = sandbags?.Count ?? 0;

                sb.AppendLine($"- 炮塔: {totalTurrets} 座（已供电 {poweredTurrets}）| 迫击炮: {totalMortars} 座 | 陷阱: {totalTraps} 个 | 沙袋: {totalSandbags} 格");

                // === 袭击规模量化推演（原生引擎公式，纯数据） ===
                try
                {
                    RaidThreatEstimator.AppendDefenseRaidReport(sb, map, simPoints);
                }
                catch (Exception ex)
                {
                    McpLog.Warn($"[DefenseStatus] 袭击规模推演失败: {FormatExceptionChain(ex)}");
                }

                return ToolResult.Success(sb.ToString().TrimEnd());
            });
        }

        private static (float headSharp, float headBlunt, int headLayers, float torsoSharp, float torsoBlunt, int torsoLayers, float maxHeat)
            ComputeRealArmor(Pawn pawn)
        {
            float innateSharp = pawn.GetStatValue(StatDefOf.ArmorRating_Sharp, true, -1);
            float innateBlunt = pawn.GetStatValue(StatDefOf.ArmorRating_Blunt, true, -1);
            float maxHeat = pawn.GetStatValue(StatDefOf.ArmorRating_Heat, true, -1);

            float headSharp = innateSharp, headBlunt = innateBlunt;
            float torsoSharp = innateSharp, torsoBlunt = innateBlunt;
            int headLayers = innateSharp >= 0.1f ? 1 : 0;
            int torsoLayers = innateSharp >= 0.1f ? 1 : 0;

            var worn = pawn.apparel?.WornApparel;
            if (worn != null)
            {
                for (int i = 0; i < worn.Count; i++)
                {
                    var ap = worn[i];
                    var groups = ap.def?.apparel?.bodyPartGroups;
                    if (groups == null || groups.Count == 0) continue;

                    float s = ap.GetStatValue(StatDefOf.ArmorRating_Sharp, true, -1);
                    float bl = ap.GetStatValue(StatDefOf.ArmorRating_Blunt, true, -1);
                    float h = ap.GetStatValue(StatDefOf.ArmorRating_Heat, true, -1);
                    if (h > maxHeat) maxHeat = h;

                    bool coversHead = groups.Contains(BodyPartGroupDefOf.FullHead)
                                      || groups.Contains(BodyPartGroupDefOf.UpperHead);
                    if (coversHead)
                    {
                        if (s > headSharp) headSharp = s;
                        if (bl > headBlunt) headBlunt = bl;
                        if (s >= 0.1f) headLayers++;
                    }

                    if (groups.Contains(BodyPartGroupDefOf.Torso))
                    {
                        if (s > torsoSharp) torsoSharp = s;
                        if (bl > torsoBlunt) torsoBlunt = bl;
                        if (s >= 0.1f) torsoLayers++;
                    }
                }
            }

            return (headSharp, headBlunt, headLayers, torsoSharp, torsoBlunt, torsoLayers, maxHeat);
        }

        private static string FormatPartArmor(float sharp, float blunt, int layers)
        {
            string baseText = $"{sharp:P0}/{blunt:P0}";
            return layers >= 2 ? $"{baseText} ({layers}层)" : baseText;
        }

        private static string FormatExceptionChain(Exception ex)
        {
            var message = $"{ex.GetType().Name}: {ex.Message}";
            for (var inner = ex.InnerException; inner != null; inner = inner.InnerException)
                message += $" ← {inner.GetType().Name}: {inner.Message}";
            return message;
        }

        public (int minX, int minZ, int maxX, int maxZ)? GetTargetRange(JsonElement? args) => null;
    }
}

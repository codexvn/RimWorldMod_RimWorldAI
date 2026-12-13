using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimWorldMCP.Helpers
{
    internal enum HealthConditionCategory
    {
        MissingPart,
        Injury,
        Disease,
        PermanentOrChronic,
        Implant,
        DrugOrAddiction,
        Other
    }

    /// <summary>
    /// 面向殖民者列表、健康详情与推进摘要的引擎原生健康/能力/移速分析助手。
    /// 全部能力定义、标签、归因与状态分类均直接读取 DefDatabase 与多态基类元数据，不硬编码特定 Mod/原版 defName。
    /// </summary>
    internal static class PawnHealthHelper
    {
        /// <summary>返回适用于该角色的全部身体能力定义（含原版与 Mod 新增能力，按原版健康面板 listOrder 排序）。</summary>
        public static List<PawnCapacityDef> GetApplicableCapacities(Pawn pawn)
        {
            var result = new List<PawnCapacityDef>();
            var body = pawn.RaceProps?.body;
            if (body == null) return result;

            foreach (var cap in DefDatabase<PawnCapacityDef>.AllDefsListForReading)
            {
                if (cap == null || !cap.CanShowOnPawn(pawn)) continue;
                try
                {
                    if (PawnCapacityUtility.BodyCanEverDoCapacity(body, cap))
                        result.Add(cap);
                }
                catch (Exception ex)
                {
                    McpLog.Warn($"[PawnHealth] 检查能力 {cap.defName} 适用性失败: {ex.Message}");
                }
            }

            result.Sort((a, b) => a.listOrder.CompareTo(b.listOrder));
            return result;
        }

        /// <summary>
        /// 计算指定能力的当前效率，并提取引擎原生的归因文本（缺失/受损部位、Hediff、基因、前置能力、疼痛及 Mod 自定义 Impactor）。
        /// </summary>
        public static List<string> EvaluateCapacityWithReasons(Pawn pawn, PawnCapacityDef cap, out float level)
        {
            var reasons = new List<string>();
            level = 1f;
            if (pawn.Dead || pawn.health?.hediffSet == null)
            {
                level = 0f;
                return reasons;
            }

            var impactors = new List<PawnCapacityUtility.CapacityImpactor>();
            try
            {
                level = PawnCapacityUtility.CalculateCapacityLevel(pawn.health.hediffSet, cap, impactors);
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[PawnHealth] 计算能力 {cap.defName} 失败: {ex.Message}");
                level = pawn.health.capacities?.GetLevel(cap) ?? 0f;
                return reasons;
            }

            var seenHediffs = new HashSet<Hediff>();
            var seenParts = new HashSet<BodyPartRecord>();
            var seenGenes = new HashSet<Gene>();
            var seenTexts = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < impactors.Count; i++)
            {
                var imp = impactors[i];
                if (imp == null) continue;
                if (imp is PawnCapacityUtility.CapacityImpactorCapacity cic && !cic.capacity.CanShowOnPawn(pawn))
                    continue;
                if (imp is PawnCapacityUtility.CapacityImpactorHediff cih && !seenHediffs.Add(cih.hediff))
                    continue;
                if (imp is PawnCapacityUtility.CapacityImpactorBodyPartHealth cib && !seenParts.Add(cib.bodyPart))
                    continue;
                if (imp is PawnCapacityUtility.CapacityImpactorGene cig && !seenGenes.Add(cig.gene))
                    continue;

                try
                {
                    string text = PlainTextHelper.Strip(imp.Readable(pawn)).Trim();
                    if (!string.IsNullOrEmpty(text) && seenTexts.Add(text))
                        reasons.Add(text);
                }
                catch (Exception ex)
                {
                    McpLog.Warn($"[PawnHealth] 读取能力归因失败 ({cap.defName}): {ex.Message}");
                }
            }

            return reasons;
        }

        /// <summary>读取当前移速与种族基础移速。</summary>
        public static bool TryGetMoveSpeed(Pawn pawn, out float current, out float baseSpeed, out string formatted)
        {
            current = 0f;
            baseSpeed = 0f;
            formatted = "";
            try
            {
                current = pawn.GetStatValue(StatDefOf.MoveSpeed, true, -1);
                baseSpeed = pawn.def.GetStatValueAbstract(StatDefOf.MoveSpeed);
                formatted = PlainTextHelper.Strip(StatDefOf.MoveSpeed.ValueToString(current));
                return true;
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[PawnHealth] 读取移速失败: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 供 get_colonists 列表使用的紧凑能力与移速异常摘要。
        /// 全部能力正常且移速未明显偏离基础值时返回空字符串，避免冗余 token。
        /// </summary>
        public static string BuildCompactImpairmentSummary(Pawn pawn)
        {
            if (pawn.Dead || pawn.health?.capacities == null) return "";

            var parts = new List<string>(2);

            if (TryGetMoveSpeed(pawn, out float curSpeed, out float baseSpeed, out string speedStr))
            {
                bool speedDeviated = baseSpeed > 0.01f
                    && (Math.Abs(curSpeed - baseSpeed) / baseSpeed >= 0.08f || Math.Abs(curSpeed - baseSpeed) >= 0.35f);
                if (speedDeviated)
                {
                    string baseStr = PlainTextHelper.Strip(StatDefOf.MoveSpeed.ValueToString(baseSpeed));
                    parts.Add($"移速:{speedStr}(基{baseStr})");
                }
            }

            var abnormalCaps = new List<(string Label, float Level)>();
            foreach (var cap in GetApplicableCapacities(pawn))
            {
                float lvl = pawn.health.capacities.GetLevel(cap);
                if (lvl < 0.995f || lvl > 1.05f)
                {
                    string label = PlainTextHelper.Strip(cap.GetLabelFor(pawn));
                    abnormalCaps.Add((label, lvl));
                }
            }

            if (abnormalCaps.Count > 0)
            {
                // 受损项优先排前（从低到高），增强项排后
                var ordered = abnormalCaps
                    .OrderBy(x => x.Level >= 1f ? 1 : 0)
                    .ThenBy(x => x.Level)
                    .Select(x => $"{x.Label}{Mathf.RoundToInt(x.Level * 100f)}%");
                parts.Add($"能力:{string.Join(",", ordered)}");
            }

            return string.Join(" | ", parts);
        }

        /// <summary>
        /// 供 advance_tick(observe=["colonists"]) 使用的极简能力受损标记（仅关键能力明显受损时输出）。
        /// </summary>
        public static string BuildAdvanceTickImpairmentTag(Pawn pawn)
        {
            if (pawn.Dead || pawn.health?.capacities == null) return "";

            var tags = new List<string>();
            float moving = pawn.health.capacities.GetLevel(PawnCapacityDefOf.Moving);
            float manip = pawn.health.capacities.GetLevel(PawnCapacityDefOf.Manipulation);
            float consc = pawn.health.capacities.GetLevel(PawnCapacityDefOf.Consciousness);

            if (consc < 0.85f) tags.Add($"意识{Mathf.RoundToInt(consc * 100f)}%");
            if (moving < 0.85f) tags.Add($"移动{Mathf.RoundToInt(moving * 100f)}%");
            if (manip < 0.85f) tags.Add($"操作{Mathf.RoundToInt(manip * 100f)}%");

            return tags.Count > 0 ? $" [{string.Join("/", tags)}]" : "";
        }

        /// <summary>基于原版多态类型与 HediffDef 元数据分类，完全兼容 Mod 自定义伤势/义体/疾病/基因状态。</summary>
        public static HealthConditionCategory ClassifyHediff(Hediff h)
        {
            if (h is Hediff_MissingPart)
                return HealthConditionCategory.MissingPart;
            if (h is Hediff_Implant || h.def.countsAsAddedPartOrImplant || h.def.addedPartProps != null)
                return HealthConditionCategory.Implant;
            if (h.IsPermanent() || h.def.chronic)
                return HealthConditionCategory.PermanentOrChronic;
            if (h is Hediff_Injury)
                return HealthConditionCategory.Injury;
            if (h.def.isInfection || h.def.makesSickThought || h.TryGetComp<HediffComp_Immunizable>() != null)
                return HealthConditionCategory.Disease;
            if (h is Hediff_Addiction || h is Hediff_High)
                return HealthConditionCategory.DrugOrAddiction;
            return HealthConditionCategory.Other;
        }

        /// <summary>供 get_colonists 列表使用的紧凑单条 Hediff 描述，避免把缺失部位/伤势的 Severity 误显示为百分比。</summary>
        public static string FormatHediffCompact(Hediff h)
        {
            string label = PlainTextHelper.Strip(h.Label);
            string sevLabel = GetNativeSeveritySuffix(h, label);
            string part = h.Part != null ? $"({PlainTextHelper.Strip(h.Part.Label)})" : "";
            return $"{label}{sevLabel}{part}";
        }

        /// <summary>供 get_colonist_health 详情页使用的完整单条 Hediff 描述（含部位、原生严重度、免疫进度、义体效率、能力修正）。</summary>
        public static string FormatHediffDetailed(Hediff h, Pawn pawn)
        {
            var sb = new StringBuilder();
            string label = PlainTextHelper.Strip(h.LabelCap);
            sb.Append("  - ").Append(label);

            if (h.Part != null)
                sb.Append($" ({PlainTextHelper.Strip(h.Part.Label)})");

            string sevLabel = GetNativeSeveritySuffix(h, label);
            if (!string.IsNullOrEmpty(sevLabel))
                sb.Append(sevLabel);

            if (h.BleedRate > 0.01f)
                sb.Append($" [流血:{h.BleedRate * 100f:F0}%/天]");

            if (h.TendableNow())
                sb.Append(" [待包扎]");
            else if (h.IsTended())
                sb.Append(" [已包扎]");

            if (h.IsPermanent())
                sb.Append(" [永久]");

            if (h.TryGetComp<HediffComp_Immunizable>() is { } imm)
            {
                if (imm.FullyImmune)
                    sb.Append(" [已免疫]");
                else if (h.def.PossibleToDevelopImmunityNaturally())
                    sb.Append($" [免疫:{imm.Immunity * 100f:F0}%]");
            }

            if (h.def.addedPartProps is { } addedProps)
                sb.Append($" [部件效率:{addedProps.partEfficiency * 100f:F0}%]");

            string capModsStr = FormatCapMods(h, pawn);
            if (!string.IsNullOrEmpty(capModsStr))
                sb.Append($" [{capModsStr}]");

            return sb.ToString();
        }

        /// <summary>格式化流血致死倒计时（与原版健康面板底部口径一致，自动识别不死基因）。</summary>
        public static string FormatBleedDeathTime(Pawn pawn)
        {
            if (ModsConfig.BiotechActive && pawn.genes != null && pawn.genes.HasActiveGene(GeneDefOf.Deathless))
                return PlainTextHelper.Strip("Deathless".Translate());

            int ticks = HealthUtility.TicksUntilDeathDueToBloodLoss(pawn);
            if (ticks >= 60000)
                return PlainTextHelper.Strip("WontBleedOutSoon".Translate());
            return PlainTextHelper.Strip("TimeToDeath".Translate(ticks.ToStringTicksToPeriod()));
        }

        private static string GetNativeSeveritySuffix(Hediff h, string alreadyShownLabel)
        {
            if (h is Hediff_MissingPart || h is Hediff_Injury)
                return "";
            try
            {
                string sev = PlainTextHelper.Strip(h.SeverityLabel ?? "").Trim();
                if (string.IsNullOrEmpty(sev)) return "";
                if (alreadyShownLabel.IndexOf(sev, StringComparison.OrdinalIgnoreCase) >= 0) return "";
                return $" [{sev}]";
            }
            catch
            {
                return "";
            }
        }

        private static string FormatCapMods(Hediff h, Pawn pawn)
        {
            var mods = h.CapMods;
            if (mods == null || mods.Count == 0) return "";

            var parts = new List<string>(mods.Count);
            for (int i = 0; i < mods.Count; i++)
            {
                var m = mods[i];
                if (m?.capacity == null) continue;
                string capName = PlainTextHelper.Strip(m.capacity.GetLabelFor(pawn));
                var effects = new List<string>(3);
                if (Math.Abs(m.offset) > 0.001f)
                    effects.Add($"{m.offset * 100f:+0;-0}%");
                if (Math.Abs(m.postFactor - 1f) > 0.001f)
                    effects.Add($"×{m.postFactor * 100f:0}%");
                if (m.SetMaxDefined)
                    effects.Add($"上限{m.EvaluateSetMax(pawn) * 100f:0}%");
                if (effects.Count > 0)
                    parts.Add($"{capName}{string.Join("/", effects)}");
            }
            return string.Join(", ", parts);
        }
    }
}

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
        /// 提取属性相对基础值的引擎原生修正说明（等同于游戏内信息卡 Hover/展开项），自动涵盖能力、装备、特性、基因、文化、Hediff 与 Mod StatPart。
        /// </summary>
        public static List<string> GetStatDeviationReasons(Pawn pawn, StatDef stat, float baseValue, bool compact = false)
        {
            var reasons = new List<string>();
            try
            {
                var req = StatRequest.For(pawn);
                var sb = new StringBuilder();
                stat.Worker.GetOffsetsAndFactorsExplanation(req, sb, baseValue);
                stat.Worker.GetAdditionalOffsetsAndFactorsExplanation(req, stat.toStringNumberSense, sb);

                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var rawLine in sb.ToString().Split('\n'))
                {
                    string line = PlainTextHelper.Strip(rawLine).Trim();
                    if (string.IsNullOrEmpty(line)) continue;
                    // 跳过纯分组标题行（如「健康因素」「相关装备」），只保留含具体数值归因的条目
                    if (line.IndexOf(':') < 0 && line.IndexOf('：') < 0) continue;

                    if (compact)
                    {
                        int parenIdx = line.IndexOf(" (");
                        if (parenIdx > 0)
                            line = line.Substring(0, parenIdx).TrimEnd();
                    }

                    // 跳过无实际影响的 x100% 中性行（如 MoveSpeed 仅受护甲影响时原版仍会打印「移动: x100%」）
                    string core = line;
                    int pIdx = core.IndexOf(" (");
                    if (pIdx > 0) core = core.Substring(0, pIdx).TrimEnd();
                    if (core.EndsWith(": x100%", StringComparison.OrdinalIgnoreCase)
                        || core.EndsWith(": ×100%", StringComparison.OrdinalIgnoreCase)
                        || core.EndsWith("：x100%", StringComparison.OrdinalIgnoreCase)
                        || core.EndsWith("：×100%", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!string.IsNullOrEmpty(line) && seen.Add(line))
                        reasons.Add(line);
                }
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[PawnHealth] 读取属性 {stat.defName} 修正说明失败: {ex.Message}");
            }
            return reasons;
        }

        /// <summary>
        /// 收集所有不等于 100% 的身体能力（无论高于还是低于 100%，含原版与 Mod 新增能力）及其 UI Hover 归因。
        /// 排序：低于 100% 优先（按效率升序），高于 100% 在后（按效率降序）。
        /// </summary>
        public static List<(string Label, int Pct, List<string> Reasons)> CollectNonNormalCapacities(Pawn pawn)
        {
            var result = new List<(string Label, int Pct, List<string> Reasons)>();
            if (pawn.Dead || pawn.health?.capacities == null) return result;

            foreach (var cap in GetApplicableCapacities(pawn))
            {
                var reasons = EvaluateCapacityWithReasons(pawn, cap, out float level);
                int pct = Mathf.RoundToInt(level * 100f);
                if (pct == 100) continue;

                string label = PlainTextHelper.Strip(cap.GetLabelFor(pawn));
                result.Add((label, pct, reasons));
            }

            result.Sort((a, b) =>
            {
                bool aLow = a.Pct < 100;
                bool bLow = b.Pct < 100;
                if (aLow != bLow) return aLow ? -1 : 1;
                return aLow ? a.Pct.CompareTo(b.Pct) : b.Pct.CompareTo(a.Pct);
            });
            return result;
        }

        /// <summary>
        /// 供 get_colonists 与 advance_tick(observe=["colonists"]) 使用的紧凑非 100% 能力与属性偏差摘要：
        /// - 所有不等于 100% 的身体能力（无论高于或低于 100%，含 Mod 能力）+ UI Hover 原生归因；
        /// - 偏离种族基础值的移速（无论快慢）+ 原生修正归因；
        /// - 可见 Hediff 带来的其他直接属性修正（如全局工作速度、免疫速度、Mod 属性等）。
        /// 全部正常时返回空字符串。
        /// </summary>
        public static string BuildCompactImpairmentSummary(Pawn pawn)
        {
            if (pawn.Dead || pawn.health?.capacities == null) return "";

            var parts = new List<string>(3);

            var nonNormalCaps = CollectNonNormalCapacities(pawn);
            if (nonNormalCaps.Count > 0)
            {
                var capTexts = nonNormalCaps.Select(x =>
                    x.Reasons.Count > 0
                        ? $"{x.Label}{x.Pct}%({string.Join("; ", x.Reasons)})"
                        : $"{x.Label}{x.Pct}%");
                parts.Add($"能力:{string.Join(", ", capTexts)}");
            }

            if (TryGetMoveSpeed(pawn, out float curSpeed, out float baseSpeed, out string speedStr))
            {
                if (baseSpeed > 0.01f && Math.Abs(curSpeed - baseSpeed) >= 0.05f)
                {
                    string baseStr = PlainTextHelper.Strip(StatDefOf.MoveSpeed.ValueToString(baseSpeed));
                    var speedReasons = GetStatDeviationReasons(pawn, StatDefOf.MoveSpeed, baseSpeed, compact: true);
                    string reasonPart = speedReasons.Count > 0 ? $"; {string.Join("; ", speedReasons)}" : "";
                    parts.Add($"移速:{speedStr}(基{baseStr}{reasonPart})");
                }
            }

            string statMods = BuildCompactHediffStatMods(pawn);
            if (!string.IsNullOrEmpty(statMods))
                parts.Add($"属性修正:{statMods}");

            return string.Join(" | ", parts);
        }

        /// <summary>
        /// 供 advance_tick(observe=["colonists"]) 使用的非 100% 能力/移速/Hediff 属性修正标记。
        /// 与 get_colonists 同口径：所有 != 100% 的能力（无论高于或低于 100%，含 Mod 能力）均附 UI Hover 归因。
        /// </summary>
        public static string BuildAdvanceTickImpairmentTag(Pawn pawn)
        {
            string summary = BuildCompactImpairmentSummary(pawn);
            return string.IsNullOrEmpty(summary) ? "" : $" [{summary}]";
        }

        /// <summary>汇总可见 Hediff 对非移速属性的直接偏移/倍率修正（兼容原版与 Mod HediffStage）。</summary>
        private static string BuildCompactHediffStatMods(Pawn pawn)
        {
            var hediffs = pawn.health?.hediffSet?.hediffs;
            if (hediffs == null || hediffs.Count == 0) return "";

            var items = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < hediffs.Count; i++)
            {
                var h = hediffs[i];
                if (!h.Visible) continue;
                var mods = CollectHediffStatMods(h, pawn, excludeMoveSpeed: true);
                if (mods.Count == 0) continue;

                string hLabel = PlainTextHelper.Strip(h.LabelBaseCap);
                foreach (var m in mods)
                {
                    string entry = $"{m}({hLabel})";
                    if (seen.Add(entry))
                        items.Add(entry);
                }
            }
            return string.Join(", ", items);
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

            var statMods = CollectHediffStatMods(h, pawn, excludeMoveSpeed: false);
            if (statMods.Count > 0)
                sb.Append($" [{string.Join(", ", statMods)}]");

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

        /// <summary>
        /// 收集 Hediff 当前阶段（含按严重度曲线）对所有属性的直接偏移与倍率修正（原版与 Mod 属性通用）。
        /// </summary>
        public static List<string> CollectHediffStatMods(Hediff h, Pawn pawn, bool excludeMoveSpeed)
        {
            var result = new List<string>();
            var stage = h.CurStage;
            if (stage == null) return result;

            var touched = new HashSet<StatDef>();
            void CollectFromModifiers(List<StatModifier>? list)
            {
                if (list == null) return;
                for (int i = 0; i < list.Count; i++)
                    if (list[i]?.stat != null) touched.Add(list[i].stat);
            }
            void CollectFromSeverityModifiers(List<StatModifierBySeverity>? list)
            {
                if (list == null) return;
                for (int i = 0; i < list.Count; i++)
                    if (list[i]?.stat != null) touched.Add(list[i].stat);
            }

            CollectFromModifiers(stage.statOffsets);
            CollectFromModifiers(stage.statFactors);
            CollectFromSeverityModifiers(stage.statOffsetsBySeverity);
            CollectFromSeverityModifiers(stage.statFactorsBySeverity);

            foreach (var st in touched)
            {
                if (excludeMoveSpeed && st == StatDefOf.MoveSpeed) continue;
                try
                {
                    float offset = HediffStatsUtility.GetStatOffsetForSeverity(st, stage, pawn, h.Severity);
                    float factor = HediffStatsUtility.GetStatFactorForSeverity(st, stage, pawn, h.Severity);

                    var effects = new List<string>(2);
                    if (Math.Abs(offset) > 0.0001f)
                        effects.Add(PlainTextHelper.Strip(st.ValueToString(offset, ToStringNumberSense.Offset, finalized: false)));
                    if (Math.Abs(factor - 1f) > 0.0005f)
                        effects.Add(PlainTextHelper.Strip(st.ValueToString(factor, ToStringNumberSense.Factor, finalized: false)));

                    if (effects.Count > 0)
                    {
                        string stLabel = PlainTextHelper.Strip(st.LabelCap);
                        result.Add($"{stLabel}{string.Join("/", effects)}");
                    }
                }
                catch (Exception ex)
                {
                    McpLog.Warn($"[PawnHealth] 读取 Hediff 属性修正失败 ({h.def?.defName}/{st.defName}): {ex.Message}");
                }
            }

            return result;
        }
    }
}

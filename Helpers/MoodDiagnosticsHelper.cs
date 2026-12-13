using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimWorldMCP.Helpers
{
    /// <summary>
    /// 复用 RimWorld 原生心情、想法分组堆叠、个人崩溃线、期望等级与娱乐种类 API，提供纯数据诊断摘要。
    /// 零副作用、不修改游戏状态。
    /// </summary>
    public static class MoodDiagnosticsHelper
    {
        private const int MaxNegativesPerPawn = 6;
        private const int MaxPositivesPerPawn = 2;
        private const int MaxSharedNegatives = 6;
        private const int MaxContextRiskPawns = 4;

        public readonly struct ThoughtGroupInfo
        {
            public string Label { get; init; }
            public int Offset { get; init; }
            public int StackCount { get; init; }
            public bool IsMemory { get; init; }
            public int MaxRemainingTicks { get; init; }
        }

        public readonly struct MapExpectationInfo
        {
            public ExpectationDef? Expectation { get; init; }
            public int ExpectationMoodOffset { get; init; }
            public float WealthTotal { get; init; }
            public int JoyKindsOnMapCount { get; init; }
            public int JoyKindsNeeded { get; init; }
            public List<string> JoyKindLabels { get; init; }
        }

        public sealed class PawnMoodSnapshot
        {
            public required Pawn Pawn { get; init; }
            public required string Name { get; init; }
            public bool HasMood { get; init; }
            public float CurMood { get; init; }
            public float TargetMood { get; init; }
            public float BreakMinor { get; init; }
            public float BreakMajor { get; init; }
            public float BreakExtreme { get; init; }
            public string? MentalStateLabel { get; init; }
            public ExpectationDef? PersonalExpectation { get; init; }
            public List<ThoughtGroupInfo> Negatives { get; init; } = new();
            public List<ThoughtGroupInfo> Positives { get; init; } = new();
            public List<string> OtherNeeds { get; init; } = new();

            public bool IsAtRisk =>
                !string.IsNullOrEmpty(MentalStateLabel)
                || (HasMood && (CurMood < BreakMinor || TargetMood < BreakMinor));

            /// <summary>距个人轻度崩溃线的安全余量（越小越危险；崩溃中排最前）</summary>
            public float SafetyMargin =>
                !string.IsNullOrEmpty(MentalStateLabel)
                    ? -2f
                    : (HasMood ? Math.Min(CurMood, TargetMood) - BreakMinor : 2f);
        }

        public static MapExpectationInfo CollectMapExpectation(Map map)
        {
            ExpectationDef? exp = null;
            try { exp = ExpectationsUtility.CurrentExpectationFor(map); }
            catch (Exception ex) { McpLog.Warn($"[MoodDiagnostics] 读取期望等级失败: {ex.Message}"); }

            int expMoodOffset = 0;
            if (exp != null && exp.thoughtStage >= 0)
            {
                var lowExpDef = DefDatabase<ThoughtDef>.GetNamedSilentFail("LowExpectations");
                if (lowExpDef?.stages != null && exp.thoughtStage < lowExpDef.stages.Count)
                    expMoodOffset = Mathf.RoundToInt(lowExpDef.stages[exp.thoughtStage].baseMoodEffect);
            }

            var joyLabels = new List<string>();
            try
            {
                var tmp = JoyUtility.JoyKindsOnMapTempList(map);
                try
                {
                    for (int i = 0; i < tmp.Count; i++)
                    {
                        var jk = tmp[i];
                        if (jk != null)
                            joyLabels.Add(PlainTextHelper.Strip(jk.LabelCap));
                    }
                }
                finally
                {
                    tmp.Clear();
                }
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[MoodDiagnostics] 读取地图娱乐种类失败: {ex.Message}");
            }

            return new MapExpectationInfo
            {
                Expectation = exp,
                ExpectationMoodOffset = expMoodOffset,
                WealthTotal = map.wealthWatcher?.WealthTotal ?? 0f,
                JoyKindsOnMapCount = joyLabels.Count,
                JoyKindsNeeded = exp?.joyKindsNeeded ?? 0,
                JoyKindLabels = joyLabels
            };
        }

        public static PawnMoodSnapshot AnalyzePawn(Pawn pawn, bool includeDetails)
        {
            string name = PlainTextHelper.Strip(pawn.Name?.ToStringShort ?? pawn.LabelShortCap);
            var mood = pawn.needs?.mood;
            var mb = pawn.mindState?.mentalBreaker;

            string? mentalState = pawn.MentalStateDef != null
                ? PlainTextHelper.Strip(pawn.MentalStateDef.LabelCap)
                : null;

            float curMood = mood?.CurLevelPercentage ?? 0f;
            float targetMood = mood?.CurInstantLevel ?? curMood;
            float breakMinor = mb?.BreakThresholdMinor ?? 0.35f;
            float breakMajor = mb?.BreakThresholdMajor ?? 0.20f;
            float breakExtreme = mb?.BreakThresholdExtreme ?? 0.05f;

            ExpectationDef? personalExp = null;
            if (includeDetails)
            {
                try { personalExp = ExpectationsUtility.CurrentExpectationFor(pawn); }
                catch (Exception ex) { McpLog.Warn($"[MoodDiagnostics] 读取个人期望失败: {ex.Message}"); }
            }

            var snap = new PawnMoodSnapshot
            {
                Pawn = pawn,
                Name = name,
                HasMood = mood != null,
                CurMood = curMood,
                TargetMood = targetMood,
                BreakMinor = breakMinor,
                BreakMajor = breakMajor,
                BreakExtreme = breakExtreme,
                MentalStateLabel = mentalState,
                PersonalExpectation = personalExp
            };

            if (!includeDetails)
                return snap;

            if (mood?.thoughts != null)
                CollectGroupedThoughts(mood, snap.Negatives, snap.Positives);

            CollectOtherNeeds(pawn, snap.OtherNeeds);
            return snap;
        }

        /// <summary>供 GameContextProvider 使用的单行心情与期望摘要</summary>
        public static void AppendContextLine(StringBuilder sb, Map? map, IReadOnlyList<Pawn>? colonists)
        {
            if (colonists == null || colonists.Count == 0) return;

            var snaps = new List<PawnMoodSnapshot>(colonists.Count);
            float moodSum = 0f;
            int moodCount = 0;
            float minMood = 1f;

            for (int i = 0; i < colonists.Count; i++)
            {
                var p = colonists[i];
                if (p == null) continue;
                var s = AnalyzePawn(p, includeDetails: false);
                snaps.Add(s);
                if (s.HasMood)
                {
                    moodSum += s.CurMood;
                    moodCount++;
                    if (s.CurMood < minMood) minMood = s.CurMood;
                }
            }

            if (moodCount == 0) return;

            int avgPct = Mathf.RoundToInt(moodSum / moodCount * 100f);
            var riskSnaps = snaps.Where(s => s.IsAtRisk).OrderBy(s => s.SafetyMargin).ToList();

            sb.Append($"- 心情与期望: 平均 {avgPct}%");
            if (riskSnaps.Count > 0)
            {
                var shown = riskSnaps.Take(MaxContextRiskPawns).Select(FormatContextRiskPawn);
                string more = riskSnaps.Count > MaxContextRiskPawns ? $" 等{riskSnaps.Count}人" : "";
                sb.Append($" | 风险({riskSnaps.Count}人): {string.Join(", ", shown)}{more}");
            }
            else
            {
                sb.Append($"（最低 {Mathf.RoundToInt(minMood * 100f)}%）");
            }

            if (map != null)
            {
                var expInfo = CollectMapExpectation(map);
                if (expInfo.Expectation != null)
                {
                    string expLabel = PlainTextHelper.Strip(expInfo.Expectation.LabelCap);
                    sb.Append($" | 期望: {expLabel}(娱乐类型 {expInfo.JoyKindsOnMapCount}/{expInfo.JoyKindsNeeded})");
                }
            }

            sb.AppendLine();
        }

        /// <summary>供 advance_tick(observe=["mood"]) 使用的紧凑心情区块：单行概况 + 多人负面情绪 + 风险人员主要扣分项</summary>
        public static void AppendCompactMoodSection(StringBuilder sb, Map? map, IReadOnlyList<Pawn>? colonists)
        {
            if (colonists == null || colonists.Count == 0) return;

            var snaps = new List<PawnMoodSnapshot>(colonists.Count);
            float moodSum = 0f;
            int moodCount = 0;
            float minMood = 1f;

            for (int i = 0; i < colonists.Count; i++)
            {
                var p = colonists[i];
                if (p == null) continue;
                var s = AnalyzePawn(p, includeDetails: true);
                snaps.Add(s);
                if (s.HasMood)
                {
                    moodSum += s.CurMood;
                    moodCount++;
                    if (s.CurMood < minMood) minMood = s.CurMood;
                }
            }

            if (moodCount == 0) return;

            int avgPct = Mathf.RoundToInt(moodSum / moodCount * 100f);
            var riskSnaps = snaps.Where(s => s.IsAtRisk).OrderBy(s => s.SafetyMargin).ToList();

            sb.Append($"- 心情与期望: 平均 {avgPct}%");
            if (riskSnaps.Count > 0)
            {
                var shown = riskSnaps.Take(MaxContextRiskPawns).Select(FormatContextRiskPawn);
                string more = riskSnaps.Count > MaxContextRiskPawns ? $" 等{riskSnaps.Count}人" : "";
                sb.Append($" | 风险({riskSnaps.Count}人): {string.Join(", ", shown)}{more}");
            }
            else
            {
                sb.Append($"（最低 {Mathf.RoundToInt(minMood * 100f)}%）");
            }

            if (map != null)
            {
                var expInfo = CollectMapExpectation(map);
                if (expInfo.Expectation != null)
                {
                    string expLabel = PlainTextHelper.Strip(expInfo.Expectation.LabelCap);
                    int deficit = Math.Max(0, expInfo.JoyKindsNeeded - expInfo.JoyKindsOnMapCount);
                    string deficitNote = deficit > 0 ? $"，缺{deficit}种" : "";
                    sb.Append($" | 期望: {expLabel}(娱乐类型 {expInfo.JoyKindsOnMapCount}/{expInfo.JoyKindsNeeded}{deficitNote})");
                }
            }
            sb.AppendLine();

            if (snaps.Count >= 2)
                AppendSharedNegatives(sb, snaps);

            foreach (var r in riskSnaps.Take(MaxContextRiskPawns))
            {
                if (r.Negatives.Count == 0) continue;
                var topNeg = r.Negatives.Take(4).Select(FormatThoughtItem);
                sb.AppendLine($"  - {r.Name} 扣分项: {string.Join(", ", topNeg)}");
            }
        }

        /// <summary>供 Tool_GetColonistNeeds 使用的完整结构化心情与需求报告</summary>
        public static string BuildNeedsReport(Map? map, List<Pawn> pawns, bool isFiltered)
        {
            var snaps = pawns
                .Select(p => AnalyzePawn(p, includeDetails: true))
                .OrderBy(s => s.SafetyMargin)
                .ThenBy(s => s.Pawn.thingIDNumber)
                .ToList();

            var sb = new StringBuilder();
            sb.AppendLine($"## 殖民者心情与需求 ({snaps.Count} 人)");

            ExpectationDef? mapExp = null;
            if (map != null)
            {
                var expInfo = CollectMapExpectation(map);
                mapExp = expInfo.Expectation;
                if (expInfo.Expectation != null)
                {
                    string expLabel = PlainTextHelper.Strip(expInfo.Expectation.LabelCap);
                    string offsetStr = expInfo.ExpectationMoodOffset != 0
                        ? $"{expInfo.ExpectationMoodOffset:+#;-#;0}，"
                        : "";
                    string nextThreshold = expInfo.Expectation.maxMapWealth > 0f && expInfo.Expectation.maxMapWealth < 1e9f
                        ? $"，下档阈值 {expInfo.Expectation.maxMapWealth:N0}"
                        : "";
                    int deficit = Math.Max(0, expInfo.JoyKindsNeeded - expInfo.JoyKindsOnMapCount);
                    string joyState = deficit > 0 ? $"缺口 {deficit} 种" : "已满足";
                    string joyList = expInfo.JoyKindLabels.Count > 0
                        ? $"已有: {string.Join(", ", expInfo.JoyKindLabels)}；"
                        : "";

                    sb.AppendLine($"- 期望等级: {expLabel}（{offsetStr}总财富 {expInfo.WealthTotal:N0}{nextThreshold}）| 地图娱乐类型: {expInfo.JoyKindsOnMapCount}/{expInfo.JoyKindsNeeded}（{joyList}{joyState}）");
                }
            }

            if (!isFiltered && snaps.Count >= 2)
                AppendSharedNegatives(sb, snaps);

            sb.AppendLine();
            sb.AppendLine(snaps.Count > 1 ? "### 逐人状态（按距轻度崩溃余量升序）" : "### 角色状态");

            foreach (var s in snaps)
            {
                sb.Append($"- **{s.Name}** (ID:{s.Pawn.thingIDNumber}): ");
                if (!string.IsNullOrEmpty(s.MentalStateLabel))
                    sb.Append($"[崩溃中: {s.MentalStateLabel}] ");

                if (s.HasMood)
                {
                    int curPct = Mathf.RoundToInt(s.CurMood * 100f);
                    int targetPct = Mathf.RoundToInt(s.TargetMood * 100f);
                    int minorPct = Mathf.RoundToInt(s.BreakMinor * 100f);
                    int majorPct = Mathf.RoundToInt(s.BreakMajor * 100f);
                    int extremePct = Mathf.RoundToInt(s.BreakExtreme * 100f);

                    string trend = curPct == targetPct ? $"{curPct}%" : $"{curPct}%→{targetPct}%";
                    string riskTag = GetRiskTag(s);
                    sb.Append($"心情 {trend}{riskTag}（崩溃阈值 {minorPct}/{majorPct}/{extremePct}%）");

                    if (s.PersonalExpectation != null && mapExp != null && s.PersonalExpectation.order != mapExp.order)
                        sb.Append($" [个人期望:{PlainTextHelper.Strip(s.PersonalExpectation.LabelCap)}]");
                }
                else
                {
                    sb.Append("无心情需求");
                }

                if (s.OtherNeeds.Count > 0)
                    sb.Append($" | {string.Join(" ", s.OtherNeeds)}");
                sb.AppendLine();

                if (s.Negatives.Count > 0 || s.Positives.Count > 0)
                {
                    sb.Append("  ");
                    if (s.Negatives.Count > 0)
                    {
                        var negShown = s.Negatives.Take(MaxNegativesPerPawn).Select(FormatThoughtItem);
                        string negMore = s.Negatives.Count > MaxNegativesPerPawn
                            ? $" 等{s.Negatives.Count}项"
                            : "";
                        sb.Append($"扣分项: {string.Join(", ", negShown)}{negMore}");
                    }
                    else
                    {
                        sb.Append("扣分项: 无");
                    }

                    if (s.Positives.Count > 0)
                    {
                        var posShown = s.Positives.Take(MaxPositivesPerPawn).Select(FormatThoughtItem);
                        sb.Append($" | 加分项: {string.Join(", ", posShown)}");
                    }
                    sb.AppendLine();
                }
            }

            return sb.ToString().TrimEnd();
        }

        private static void CollectGroupedThoughts(
            Need_Mood mood,
            List<ThoughtGroupInfo> negatives,
            List<ThoughtGroupInfo> positives)
        {
            var groups = new List<Thought>();
            var inGroup = new List<Thought>();
            try
            {
                PawnNeedsUIUtility.GetThoughtGroupsInDisplayOrder(mood, groups);
                for (int i = 0; i < groups.Count; i++)
                {
                    var g = groups[i];
                    if (g == null) continue;

                    float rawOffset = mood.thoughts.MoodOffsetOfGroup(g);
                    int rounded = Mathf.RoundToInt(rawOffset);
                    if (rounded == 0) continue;

                    mood.thoughts.GetMoodThoughts(g, inGroup);
                    var leading = PawnNeedsUIUtility.GetLeadingThoughtInGroup(inGroup) ?? g;
                    string label = PlainTextHelper.Strip(leading.LabelCap);

                    bool isMemory = false;
                    int maxRemTicks = 0;
                    for (int j = 0; j < inGroup.Count; j++)
                    {
                        if (inGroup[j] is Thought_Memory mem)
                        {
                            isMemory = true;
                            if (!mem.permanent)
                            {
                                int rem = Math.Max(0, mem.DurationTicks - mem.age);
                                if (rem > maxRemTicks) maxRemTicks = rem;
                            }
                        }
                    }

                    var entry = new ThoughtGroupInfo
                    {
                        Label = label,
                        Offset = rounded,
                        StackCount = Math.Max(1, inGroup.Count),
                        IsMemory = isMemory,
                        MaxRemainingTicks = maxRemTicks
                    };

                    if (rounded < 0)
                        negatives.Add(entry);
                    else
                        positives.Add(entry);
                }

                negatives.Sort((a, b) =>
                {
                    int cmp = a.Offset.CompareTo(b.Offset);
                    return cmp != 0 ? cmp : string.CompareOrdinal(a.Label, b.Label);
                });
                positives.Sort((a, b) =>
                {
                    int cmp = b.Offset.CompareTo(a.Offset);
                    return cmp != 0 ? cmp : string.CompareOrdinal(a.Label, b.Label);
                });
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[MoodDiagnostics] 读取分组想法失败: {ex.Message}");
            }
        }

        private static void CollectOtherNeeds(Pawn pawn, List<string> outNeeds)
        {
            var allNeeds = pawn.needs?.AllNeeds;
            if (allNeeds == null || allNeeds.Count == 0) return;

            var sorted = new List<Need>(allNeeds.Count);
            for (int i = 0; i < allNeeds.Count; i++)
            {
                var n = allNeeds[i];
                if (n == null || n is Need_Mood) continue;
                sorted.Add(n);
            }
            PawnNeedsUIUtility.SortInDisplayOrder(sorted);

            var allJoyKinds = DefDatabase<JoyKindDef>.AllDefsListForReading;
            for (int i = 0; i < sorted.Count; i++)
            {
                var n = sorted[i];
                try
                {
                    string label = PlainTextHelper.Strip(n.def?.LabelCap ?? n.LabelCap);
                    int pct = Mathf.RoundToInt(n.CurLevelPercentage * 100f);

                    if (n is Need_Joy joy && joy.tolerances != null)
                    {
                        var bored = new List<string>();
                        for (int k = 0; k < allJoyKinds.Count; k++)
                        {
                            var jk = allJoyKinds[k];
                            if (jk != null && joy.tolerances.BoredOf(jk))
                                bored.Add(PlainTextHelper.Strip(jk.LabelCap));
                        }
                        outNeeds.Add(bored.Count > 0
                            ? $"{label}{pct}%(厌倦:{string.Join(",", bored)})"
                            : $"{label}{pct}%");
                    }
                    else
                    {
                        outNeeds.Add($"{label}{pct}%");
                    }
                }
                catch (Exception ex)
                {
                    McpLog.Warn($"[MoodDiagnostics] 读取需求项失败: {ex.Message}");
                }
            }
        }

        private static void AppendSharedNegatives(StringBuilder sb, List<PawnMoodSnapshot> snaps)
        {
            var grouped = snaps
                .SelectMany(s => s.Negatives)
                .GroupBy(n => (n.Label, n.IsMemory))
                .Select(g => new
                {
                    Label = g.Key.Label,
                    IsMemory = g.Key.IsMemory,
                    PawnCount = g.Count(),
                    TotalImpact = g.Sum(x => -x.Offset),
                    MinOffset = g.Min(x => x.Offset),
                    MaxOffset = g.Max(x => x.Offset),
                    MaxRemTicks = g.Max(x => x.MaxRemainingTicks)
                })
                .Where(x => x.PawnCount >= 2)
                .OrderByDescending(x => x.TotalImpact)
                .ThenByDescending(x => x.PawnCount)
                .Take(MaxSharedNegatives)
                .ToList();

            if (grouped.Count == 0) return;

            var parts = grouped.Select(x =>
            {
                string kindTag = x.IsMemory ? "[临时]" : "[持续]";
                string offStr = x.MinOffset == x.MaxOffset ? $"{x.MinOffset}" : $"{x.MinOffset}~{x.MaxOffset}";
                string remStr = x.IsMemory && x.MaxRemTicks > 0 ? $", {FormatRemaining(x.MaxRemTicks)}" : "";
                return $"{kindTag}{x.Label}: {x.PawnCount}人({offStr}{remStr})";
            });

            sb.AppendLine($"- 多人负面情绪: {string.Join(" | ", parts)}");
        }

        private static string FormatThoughtItem(ThoughtGroupInfo t)
        {
            string stack = t.StackCount > 1 ? $"×{t.StackCount}" : "";
            string rem = t.IsMemory && t.MaxRemainingTicks > 0 ? $"({FormatRemaining(t.MaxRemainingTicks)})" : "";
            return $"{t.Label}{stack}{t.Offset:+#;-#;0}{rem}";
        }

        private static string FormatRemaining(int ticks)
        {
            if (ticks >= 60000)
                return $"剩{ticks / 60000f:0.#}天";
            if (ticks >= 2500)
                return $"剩{Math.Round(ticks / 2500f):0}小时";
            return "剩不足1小时";
        }

        private static string GetRiskTag(PawnMoodSnapshot s)
        {
            if (!string.IsNullOrEmpty(s.MentalStateLabel)) return "";
            if (s.CurMood < s.BreakExtreme) return "[极度崩溃风险]";
            if (s.CurMood < s.BreakMajor) return "[重度崩溃风险]";
            if (s.CurMood < s.BreakMinor) return "[轻度崩溃风险]";
            if (s.TargetMood < s.BreakExtreme) return "[将入极度崩溃]";
            if (s.TargetMood < s.BreakMajor) return "[将入重度崩溃]";
            if (s.TargetMood < s.BreakMinor) return "[将入轻度崩溃]";
            return "";
        }

        private static string FormatContextRiskPawn(PawnMoodSnapshot s)
        {
            int curPct = Mathf.RoundToInt(s.CurMood * 100f);
            int targetPct = Mathf.RoundToInt(s.TargetMood * 100f);
            int minorPct = Mathf.RoundToInt(s.BreakMinor * 100f);
            if (!string.IsNullOrEmpty(s.MentalStateLabel))
                return $"{s.Name}[崩溃:{s.MentalStateLabel}]";
            string trend = curPct == targetPct ? $"{curPct}%" : $"{curPct}%→{targetPct}%";
            return $"{s.Name} {trend}(崩溃阈值{minorPct}%)";
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using UnityEngine;
using Verse;
using RimWorld;
using RimWorldMCP;
using RimWorldMCP.Helpers;

namespace RimWorldMCP.Tools
{
    public class Tool_GetColonistHealth : ITool, IReadOnlyTool
    {
        public string Name => "get_colonist_health";
        public string Description => "获取殖民者的详细健康报告。包括血量、疼痛、流血致死倒计时、当前移速、全部身体能力及受损归因（含 Mod 新增能力与义体/伤病/缺失部位/基因影响）、分组健康状态（缺失部位/伤势/疾病与免疫进度/永久与慢性/植入体与义体/药物与成瘾/其他）及已排队手术。";
        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                colonist_id = new { type = "integer", description = "殖民者 ID（来自 get_colonists），不传返回全部" },
                colonist_name = new { type = "string", description = "殖民者名称（模糊匹配），不传返回全部" }
            }
        });

        public async Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            int? colonistId = null;
            string nameFilter = "";
            if (args != null)
            {
                if (args.Value.TryGetProperty("colonist_id", out var jId) && jId.TryGetInt32(out var cid))
                    colonistId = cid;
                if (args.Value.TryGetProperty("colonist_name", out var n))
                    nameFilter = n.GetString() ?? "";
            }

            return await McpCommandQueue.DispatchAsync(() =>
            {
                var colonists = PawnsFinder.AllMaps_FreeColonistsSpawned;
                if (colonists == null || colonists.Count == 0)
                    return ToolResult.Success("## 殖民者健康报告\n\n暂无自由殖民者。");

                IEnumerable<Pawn> filtered = colonists;
                if (colonistId.HasValue)
                    filtered = colonists.Where(c => c.thingIDNumber == colonistId.Value);
                else if (!string.IsNullOrEmpty(nameFilter))
                    filtered = colonists.Where(c =>
                        c.Name.ToStringShort.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        c.Name.ToStringFull.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) >= 0);

                var items = filtered.OrderBy(p => p.thingIDNumber).ToList();
                if (items.Count == 0)
                    return ToolResult.Success("没有匹配的殖民者。");

                var sb = new StringBuilder();
                sb.AppendLine($"## 殖民者健康报告 ({items.Count} 人)");

                foreach (var pawn in items)
                {
                    string name = pawn.Name.ToStringShort;
                    sb.AppendLine();
                    sb.AppendLine($"### {name} (ID:{pawn.thingIDNumber})");

                    float hp = pawn.health?.summaryHealth?.SummaryHealthPercent ?? 1f;
                    float painPct = pawn.health?.hediffSet?.PainTotal ?? 0f;
                    float bleedRate = pawn.health?.hediffSet?.BleedRateTotal ?? 0f;
                    string stateLabel = pawn.health?.State switch
                    {
                        PawnHealthState.Mobile => pawn.Downed ? "倒地" : "行动",
                        PawnHealthState.Down => "倒地",
                        PawnHealthState.Dead => "死亡",
                        _ => "?"
                    };

                    var headerParts = new List<string>
                    {
                        $"血量: {hp * 100f:F0}%",
                        $"疼痛: {painPct * 100f:F0}%",
                        $"状态: {stateLabel}"
                    };
                    if (bleedRate > 0.01f)
                        headerParts.Add($"流血: {bleedRate * 100f:F0}%/天（{PawnHealthHelper.FormatBleedDeathTime(pawn)}）");
                    float moveCur = 0f, moveBase = 0f;
                    bool hasMoveDeviation = false;
                    if (PawnHealthHelper.TryGetMoveSpeed(pawn, out moveCur, out moveBase, out string speedStr))
                    {
                        hasMoveDeviation = moveBase > 0.01f && Math.Abs(moveCur - moveBase) >= 0.05f;
                        string baseSuffix = hasMoveDeviation
                            ? $"（基础 {PlainTextHelper.Strip(StatDefOf.MoveSpeed.ValueToString(moveBase))}）"
                            : "";
                        headerParts.Add($"移速: {speedStr}{baseSuffix}");
                    }
                    sb.AppendLine(string.Join(" | ", headerParts));

                    // 动态身体能力面板（涵盖原版与 Mod 新增能力 + 全部非 100% 项的 UI Hover 归因）
                    if (!pawn.Dead)
                    {
                        var caps = PawnHealthHelper.GetApplicableCapacities(pawn);
                        var impactDetails = new List<string>();
                        if (caps.Count > 0)
                        {
                            var capSummary = new List<string>(caps.Count);
                            foreach (var cap in caps)
                            {
                                var reasons = PawnHealthHelper.EvaluateCapacityWithReasons(pawn, cap, out float level);
                                string capLabel = PlainTextHelper.Strip(cap.GetLabelFor(pawn));
                                int pct = Mathf.RoundToInt(level * 100f);
                                capSummary.Add($"{capLabel} {pct}%");
                                if (pct != 100 && reasons.Count > 0)
                                    impactDetails.Add($"  - {capLabel} ({pct}%): {string.Join("；", reasons)}");
                            }
                            sb.AppendLine($"- **身体能力**: {string.Join(" | ", capSummary)}");
                        }

                        if (hasMoveDeviation)
                        {
                            var moveReasons = PawnHealthHelper.GetStatDeviationReasons(pawn, StatDefOf.MoveSpeed, moveBase, compact: false);
                            if (moveReasons.Count > 0)
                                impactDetails.Add($"  - 移速 ({PlainTextHelper.Strip(StatDefOf.MoveSpeed.ValueToString(moveCur))}): {string.Join("；", moveReasons)}");
                        }

                        if (impactDetails.Count > 0)
                        {
                            sb.AppendLine("- **非100%/偏差影响因素**:");
                            foreach (var d in impactDetails)
                                sb.AppendLine(d);
                        }
                    }

                    // 已排队的医疗手术
                    var medBills = pawn.BillStack?.Bills;
                    if (medBills != null && medBills.Count > 0)
                    {
                        var billLabels = medBills.Select(b => PlainTextHelper.Strip(b.LabelCap));
                        sb.AppendLine($"- **已排队手术 ({medBills.Count})**: {string.Join("；", billLabels)}");
                    }

                    var hediffs = pawn.health?.hediffSet?.hediffs;
                    if (hediffs == null || hediffs.Count == 0)
                    {
                        sb.AppendLine("- 状态: 健康，无异常");
                        continue;
                    }

                    var missingParts = new List<Hediff>();
                    var injuries = new List<Hediff>();
                    var diseases = new List<Hediff>();
                    var chronic = new List<Hediff>();
                    var implants = new List<Hediff>();
                    var drugs = new List<Hediff>();
                    var other = new List<Hediff>();

                    foreach (var h in hediffs)
                    {
                        if (!h.Visible) continue;
                        switch (PawnHealthHelper.ClassifyHediff(h))
                        {
                            case HealthConditionCategory.MissingPart: missingParts.Add(h); break;
                            case HealthConditionCategory.Injury: injuries.Add(h); break;
                            case HealthConditionCategory.Disease: diseases.Add(h); break;
                            case HealthConditionCategory.PermanentOrChronic: chronic.Add(h); break;
                            case HealthConditionCategory.Implant: implants.Add(h); break;
                            case HealthConditionCategory.DrugOrAddiction: drugs.Add(h); break;
                            default: other.Add(h); break;
                        }
                    }

                    AppendCategory(sb, "缺失部位", missingParts, pawn);
                    AppendCategory(sb, "伤势", injuries, pawn);
                    AppendCategory(sb, "疾病与感染", diseases, pawn);
                    AppendCategory(sb, "永久/慢性", chronic, pawn);
                    AppendCategory(sb, "植入体/义体", implants, pawn);
                    AppendCategory(sb, "药物与成瘾", drugs, pawn);
                    AppendCategory(sb, "其他状态", other, pawn);

                    if (missingParts.Count == 0 && injuries.Count == 0 && diseases.Count == 0
                        && chronic.Count == 0 && implants.Count == 0 && drugs.Count == 0 && other.Count == 0)
                    {
                        sb.AppendLine("- 状态: 健康，无异常");
                    }

                    // 关键警告（直接读取引擎状态而非硬编码类型名）
                    var visibleBad = hediffs.Where(h => h.Visible && h.def.isBad).ToList();
                    bool hasLifeThreatening = visibleBad.Any(h => h.def.lethalSeverity > 0f && !h.FullyImmune() && h.Severity / h.def.lethalSeverity >= 0.4f);
                    bool hasUntendedBleed = bleedRate > 0.01f;
                    bool hasTendable = hediffs.Any(h => h.Visible && h.TendableNow());

                    if (hasLifeThreatening)
                        sb.AppendLine("- ⚠ **危急: 存在致死风险的疾病/状态，需要及时治疗并关注免疫进度！**");
                    else if (hasUntendedBleed)
                        sb.AppendLine("- ⚠ **注意: 正在流血，需要尽快包扎！**");
                    else if (hasTendable)
                        sb.AppendLine("- ⚠ **注意: 存在待包扎的伤势或疾病。**");
                }

                return ToolResult.Success(sb.ToString().TrimEnd());
            });
        }

        private static void AppendCategory(StringBuilder sb, string title, List<Hediff> list, Pawn pawn)
        {
            if (list.Count == 0) return;
            sb.AppendLine($"- **{title}:**");
            foreach (var h in list)
                sb.AppendLine(PawnHealthHelper.FormatHediffDetailed(h, pawn));
        }

        public (int minX, int minZ, int maxX, int maxZ)? GetTargetRange(JsonElement? args) => null;
    }
}

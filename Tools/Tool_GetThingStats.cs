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
    /// <summary>
    /// 获取物品/建筑/装备/武器/殖民者与生物的完整属性面板 — 复用游戏 StatsReportUtility 统计管线，
    /// 与游戏内 "i" 信息卡输出完全一致，自动涵盖所有 Mod 属性与修正来源。
    /// </summary>
    public class Tool_GetThingStats : ITool, IReadOnlyTool
    {
        public string Name => "get_thing_stats";
        public string Description => "获取指定对象（武器、装备、建筑、物品，以及殖民者/囚犯/动物/机械族等生物）的完整属性面板（与游戏内 'i' 信息卡一致）。传入可选 stat 关键词（如 MoveSpeed / 移动速度）时，额外输出该属性的原版完整公式拆解（含能力、装备、特性、基因与 Mod Hediff 修正来源）。";
        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                thing_id = new { type = "integer", description = "目标 thingIDNumber（物品/建筑来自 get_tile_detail 或 search_map，殖民者/生物来自 get_colonists 或 find_pawn）" },
                stat = new { type = "string", description = "可选。按属性名称或 defName 模糊筛选（如 \"MoveSpeed\"、\"移动速度\"、\"WorkSpeedGlobal\"），传入后仅返回匹配项并附完整原版公式拆解。" }
            },
            required = new[] { "thing_id" }
        });

        public async Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            if (args == null) return ToolResult.Error("缺少参数");
            if (!args.Value.TryGetProperty("thing_id", out var jTid) || !jTid.TryGetInt32(out var thingId))
                return ToolResult.Error("缺少必填参数: thing_id");

            string statFilter = "";
            if (args.Value.TryGetProperty("stat", out var jStat) && jStat.ValueKind == JsonValueKind.String)
                statFilter = (jStat.GetString() ?? "").Trim();

            return await McpCommandQueue.DispatchAsync(() =>
            {
                try
                {
                    var map = Find.CurrentMap;
                    if (map == null) return ToolResult.Error("当前没有可用地图。");

                    // 查找目标：物品/建筑或生物
                    Thing thing = map.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == thingId)
                        ?? (Thing)map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.thingIDNumber == thingId);

                    if (thing == null)
                        return ToolResult.Error($"找不到 ID 为 {thingId} 的对象。");

                    // 如果是已卸载建筑，展开为内部对象
                    if (thing is MinifiedThing minified)
                        thing = minified.InnerThing;

                    var sb = new StringBuilder();
                    var label = thing.LabelCap ?? thing.def?.label ?? "???";
                    var defName = thing.def?.defName ?? "???";

                    // 品质
                    var quality = thing.TryGetComp<CompQuality>();
                    var qualityText = quality != null ? $" ({quality.Quality.GetLabel()})" : "";

                    sb.AppendLine($"## {label}{qualityText}");
                    sb.AppendLine($"defName: `{defName}` | 类别: {thing.def?.category.ToStringSafe() ?? "?"} | ID: {thing.thingIDNumber}");
                    sb.AppendLine();

                    // 复用游戏 StatsReportUtility 逻辑：遍历全部 StatDef，收集应显示的属性
                    var req = StatRequest.For(thing);
                    var entries = new List<StatDrawEntry>();
                    bool filterActive = !string.IsNullOrEmpty(statFilter);

                    foreach (StatDef st in DefDatabase<StatDef>.AllDefs)
                    {
                        try
                        {
                            if (!st.Worker.ShouldShowFor(req)) continue;
                            if (st.Worker.IsDisabledFor(thing)) continue;

                            if (filterActive)
                            {
                                bool matched = st.defName.IndexOf(statFilter, StringComparison.OrdinalIgnoreCase) >= 0
                                    || (st.label != null && st.label.IndexOf(statFilter, StringComparison.OrdinalIgnoreCase) >= 0);
                                if (!matched) continue;
                            }

                            float val = thing.GetStatValue(st, true, -1);
                            if (!filterActive && !st.showOnDefaultValue)
                            {
                                // 跳过等于默认值的属性（与 UI 行为一致）
                                float baseVal = thing.def.GetStatValueAbstract(st, null);
                                if (Math.Abs(val - baseVal) < 0.0001f) continue;
                            }

                            entries.Add(new StatDrawEntry(st.category, st, val, req));
                        }
                        catch (Exception ex)
                        {
                            // 个别属性计算异常不阻塞整体
                            McpLog.Warn($"[get_thing_stats] {st.defName} 计算失败: {ex.Message}");
                        }
                    }

                    // 按分类分组（手动分组避免 LINQ 排序比较异常）
                    var grouped = new Dictionary<string, List<StatDrawEntry>>();
                    foreach (var entry in entries)
                    {
                        var catName = entry.category?.LabelCap ?? "其他";
                        if (!grouped.ContainsKey(catName))
                            grouped[catName] = new List<StatDrawEntry>();
                        grouped[catName].Add(entry);
                    }

                    foreach (var kv in grouped.OrderBy(kv => kv.Key))
                    {
                        sb.AppendLine($"### {kv.Key}");
                        sb.AppendLine();

                        foreach (var entry in kv.Value)
                        {
                            sb.AppendLine($"- **{entry.LabelCap}**: {entry.ValueString}");
                            if (filterActive)
                            {
                                string explanation = PlainTextHelper.Strip(entry.GetExplanationText(req) ?? "").Trim();
                                if (!string.IsNullOrEmpty(explanation))
                                {
                                    foreach (var expLine in explanation.Split('\n'))
                                    {
                                        var trimmed = expLine.TrimEnd();
                                        if (!string.IsNullOrEmpty(trimmed))
                                            sb.AppendLine($"  {trimmed}");
                                    }
                                }
                            }
                        }
                        sb.AppendLine();
                    }

                    if (entries.Count == 0)
                        sb.AppendLine(filterActive ? $"（未找到匹配 \"{statFilter}\" 的可用属性）" : "（无可用属性）");

                    return ToolResult.Success(sb.ToString().TrimEnd());
                }
                catch (Exception ex)
                {
                    return ToolResult.Error($"获取属性失败: {ex.Message}");
                }
            });
        }

        public (int minX, int minZ, int maxX, int maxZ)? GetTargetRange(JsonElement? args) => null;
    }
}

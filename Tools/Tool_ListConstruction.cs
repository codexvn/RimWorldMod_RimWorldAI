using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using RimWorld;
using Verse;

namespace RimWorldMCP.Tools
{
    /// <summary>
    /// 列出地图上未完成的建造目标：建造蓝图(Blueprint_Build)、安装蓝图(Blueprint_Install)与框架(Frame)，
    /// 并汇总它们尚缺的材料与占位的阻塞物。
    /// 解决 AI 无法回忆“自己刚指定了什么、建到哪了”的问题；查看已建成结构用 get_structure_layout / list_devices。
    /// </summary>
    public class Tool_ListConstruction : ITool, IReadOnlyTool
    {
        /// <summary>status 参数的全部合法取值。参数定义里的枚举与运行期校验共用这一份清单。</summary>
        private static readonly string[] StatusFilters = { "all", "blueprint", "frame" };

        /// <summary>阻塞物清单最多列出的条数，超出部分只报总数</summary>
        private const int MaxBlockerLines = 30;

        /// <summary>建造目标所处的阶段。枚举顺序即输出顺序。</summary>
        private enum BuildStatus
        {
            Blueprint,
            InstallBlueprint,
            Frame,
        }

        public string Name => "list_construction";
        public string Description =>
            "列出地图上未完成的建造：蓝图(等待送齐材料)、安装蓝图(等待搬运并安装已拆卸的建筑)与框架(建造中)。" +
            "返回 defName、材料、坐标、朝向、进度，以及全部目标的材料缺口(按材料汇总并与库存对比)和阻塞物。用于核对「计划/已指定/在建」状态。" +
            "查具体建造进度与蓝图状态请用本工具。" +
            "已建成建筑用 get_structure_layout / list_devices。";

        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                status = new
                {
                    type = "string",
                    description = "过滤状态：all=蓝图+安装蓝图+框架(默认)，blueprint=仅蓝图(含安装蓝图)，frame=仅框架",
                    @enum = StatusFilters,
                    @default = StatusFilters[0]
                },
                keyword = new { type = "string", description = "模糊匹配 Label 或 defName（如 床、Wall、PowerConduit）" },
                defName = new { type = "string", description = "精确匹配将要建成的 entity defName（如 Wall、Bed、PowerConduit）" },
                pos_x = new { type = "integer", description = "查询范围左下 X（可选，与 pos_y 一起表示范围）" },
                pos_y = new { type = "integer", description = "查询范围左下 Y" },
                end_x = new { type = "integer", description = "查询范围右上 X（可选）" },
                end_y = new { type = "integer", description = "查询范围右上 Y（可选）" },
                max_items = new { type = "integer", description = "最多返回条数（默认 80，最大 200）", @default = 80 }
            }
        });

        public async Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            // status 传了就必须是合法的字符串：静默回退成 all 会让调用方把全部目标当成筛选结果
            string status = StatusFilters[0];
            if (args != null && args.Value.TryGetProperty("status", out var jSt) && jSt.ValueKind != JsonValueKind.Null)
            {
                status = jSt.ValueKind == JsonValueKind.String ? (jSt.GetString() ?? "").Trim().ToLowerInvariant() : "";
                if (!StatusFilters.Contains(status))
                    return ToolResult.Error($"status 必须是以下字符串之一: {string.Join(", ", StatusFilters)}");
            }

            string keyword = "";
            if (args != null && args.Value.TryGetProperty("keyword", out var jKw))
                keyword = jKw.GetString() ?? "";

            string defName = "";
            if (args != null && args.Value.TryGetProperty("defName", out var jDn))
                defName = jDn.GetString() ?? "";

            int posX = 0, posY = 0, endX = 0, endY = 0;
            bool hasRange = false;
            if (args != null
                && args.Value.TryGetProperty("pos_x", out var jX)
                && args.Value.TryGetProperty("pos_y", out var jY))
            {
                if (!jX.TryGetInt32(out posX)) return ToolResult.Error("pos_x 需要整数");
                if (!jY.TryGetInt32(out posY)) return ToolResult.Error("pos_y 需要整数");
                endX = posX;
                endY = posY;
                if (args.Value.TryGetProperty("end_x", out var jEx) && jEx.TryGetInt32(out var ex)) endX = ex;
                if (args.Value.TryGetProperty("end_y", out var jEy) && jEy.TryGetInt32(out var ey)) endY = ey;
                hasRange = true;
            }

            int maxItems = 80;
            if (args != null && args.Value.TryGetProperty("max_items", out var jMax) && jMax.TryGetInt32(out var mi))
                maxItems = Math.Max(1, Math.Min(200, mi));

            return await McpCommandQueue.DispatchAsync(() =>
            {
                try
                {
                    var map = Find.CurrentMap;
                    if (map == null) return ToolResult.Error("没有当前地图，请先加载存档。");

                    CellRect? area = null;
                    if (hasRange)
                    {
                        int minX = Math.Min(posX, endX), maxX = Math.Max(posX, endX);
                        int minZ = Math.Min(posY, endY), maxZ = Math.Max(posY, endY);
                        var rect = CellRect.FromLimits(minX, minZ, maxX, maxZ);
                        rect.ClipInsideMap(map);
                        area = rect;
                    }

                    var rows = new List<Row>();

                    if (status == "all" || status == "blueprint")
                    {
                        foreach (var t in map.listerThings.ThingsInGroup(ThingRequestGroup.Blueprint))
                        {
                            if (t is not Blueprint bp) continue;
                            if (area.HasValue && !area.Value.Contains(bp.Position)) continue;
                            if (!MatchFilter(bp.def.entityDefToBuild, bp.Label, keyword, defName)) continue;
                            rows.Add(Row.FromBlueprint(bp));
                        }
                    }

                    if (status == "all" || status == "frame")
                    {
                        foreach (var t in map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingFrame))
                        {
                            if (t is not Frame frame) continue;
                            if (area.HasValue && !area.Value.Contains(frame.Position)) continue;
                            if (!MatchFilter(frame.def.entityDefToBuild, frame.Label, keyword, defName)) continue;
                            rows.Add(Row.FromFrame(frame));
                        }
                    }

                    rows = rows
                        .OrderBy(r => r.Status)
                        .ThenBy(r => r.EntityDef)
                        .ThenBy(r => r.X)
                        .ThenBy(r => r.Z)
                        .ToList();

                    if (rows.Count == 0)
                    {
                        var scope = area.HasValue
                            ? $"范围 ({area.Value.minX},{area.Value.minZ})~({area.Value.maxX},{area.Value.maxZ})"
                            : "全图";
                        return ToolResult.Success($"## 建造进度\n{scope}内无未完成的蓝图/框架（status={status}）。\n" +
                            "提示：已建成建筑请用 get_structure_layout / list_devices。");
                    }

                    int total = rows.Count;
                    var shown = total > maxItems ? rows.Take(maxItems).ToList() : rows;

                    int bpCount = shown.Count(r => r.Status != BuildStatus.Frame);
                    int frCount = shown.Count(r => r.Status == BuildStatus.Frame);

                    var sb = new StringBuilder();
                    sb.AppendLine($"## 建造进度（显示 {shown.Count}/{total}，蓝图 {bpCount} / 框架 {frCount}）");
                    if (area.HasValue)
                        sb.AppendLine($"> 范围 ({area.Value.minX},{area.Value.minZ})~({area.Value.maxX},{area.Value.maxZ})");
                    sb.AppendLine();
                    sb.AppendLine("| 状态 | defName | 材料 | 位置 | 朝向 | 进度 | 标签 |");
                    sb.AppendLine("|------|---------|------|------|------|------|------|");

                    foreach (var r in shown)
                    {
                        sb.AppendLine($"| {StatusLabel(r.Status)} | {r.EntityDef} | {r.Stuff} | ({r.X},{r.Z}) | {r.Rotation} | {r.Progress} | {r.Label} |");
                    }

                    if (shown.Count < total)
                        sb.AppendLine($"> 已截断，共 {total} 条。可缩小范围、加 keyword/defName，或提高 max_items。");

                    // 按 def 汇总，帮助 AI 快速知道「计划里有什么」。
                    // 汇总、材料缺口与阻塞物都按截断前的全部目标统计：只统计已显示的行，AI 会把当前页当成整个计划
                    sb.AppendLine();
                    sb.AppendLine("### 按 def 汇总");
                    foreach (var g in rows.GroupBy(r => r.EntityDef).OrderByDescending(g => g.Count()))
                    {
                        int b = g.Count(x => x.Status != BuildStatus.Frame);
                        int f = g.Count(x => x.Status == BuildStatus.Frame);
                        sb.AppendLine($"- {g.Key}: {g.Count()}（蓝图 {b}，框架 {f}）");
                    }

                    AppendMaterialGap(sb, rows, map);
                    AppendBlockers(sb, rows);

                    sb.AppendLine();
                    sb.AppendLine("说明：蓝图=已指定、等待送齐材料；安装蓝图=等待搬运并安装已拆卸的建筑；框架=建造中，「待料」表示材料尚未送齐。");
                    return ToolResult.Success(sb.ToString());
                }
                catch (Exception ex)
                {
                    return ToolResult.Error($"list_construction 失败: {ToolRegistry.FormatExceptionChain(ex)}");
                }
            });
        }

        /// <summary>
        /// 按材料汇总全部目标尚缺的数量，并与库存对比。
        /// 库存沿用游戏的资源计数口径：只统计储藏区内未腐坏、未处于迷雾中的物品，不含散落在储藏区外的物品。
        /// </summary>
        private static void AppendMaterialGap(StringBuilder sb, List<Row> rows, Map map)
        {
            var needs = new Dictionary<ThingDef, int>();
            foreach (var row in rows)
            {
                foreach (var (def, needed) in row.MaterialNeeds)
                    needs[def] = needs.GetValueOrDefault(def) + needed;
            }

            sb.AppendLine();
            sb.AppendLine($"### 材料缺口（当前 {rows.Count} 个建造目标合计）");
            if (needs.Count == 0)
            {
                sb.AppendLine("- 无：材料均已送齐");
                return;
            }

            bool anyInsufficient = false;
            foreach (var kv in needs.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key.defName, StringComparer.Ordinal))
            {
                int stock = map.resourceCounter.GetCount(kv.Key);
                bool insufficient = kv.Value > stock;
                anyInsufficient |= insufficient;
                sb.AppendLine($"- {kv.Key.label}: 缺 {kv.Value}（库存 {stock}）{(insufficient ? " ⚠ 库存不足" : "")}");
            }

            if (anyInsufficient)
                sb.AppendLine("> 库存只统计储藏区内的数量，散落在储藏区外的材料被搬运后才计入。");
        }

        /// <summary>
        /// 列出被占位的目标，以及无法判断是否被占位的目标。占位物可能是植物、物品、建筑或 pawn，
        /// 其中多数殖民者开工前会自行清理，这里只陈述现状，是否处理由调用方决定。
        /// </summary>
        private static void AppendBlockers(StringBuilder sb, List<Row> rows)
        {
            var blocked = rows.Where(r => r.Blocker != null).ToList();
            var unverified = rows.Where(r => r.BlockerCheckFailed).ToList();

            sb.AppendLine();
            sb.AppendLine($"### 被占位的建造目标（{blocked.Count} 个）");
            if (blocked.Count == 0)
            {
                // 有目标没查成时不能只写「无」，否则会被读成「全部未受阻」
                sb.AppendLine(unverified.Count > 0 ? "- 已检查的目标中没有被占位的" : "- 无");
            }
            else
            {
                foreach (var r in blocked.Take(MaxBlockerLines))
                    sb.AppendLine($"- ({r.X},{r.Z}) {r.EntityDef} ← {r.Blocker}");
                if (blocked.Count > MaxBlockerLines)
                    sb.AppendLine($"> 仅列出前 {MaxBlockerLines} 个，共 {blocked.Count} 个");
                sb.AppendLine("> 占位物多数会由殖民者开工前自行清理，这里只陈述现状。");
            }

            // 检查失败的目标状态未知，必须与「没有被占位」分开列出，否则调用方会把「没查出来」当成「没有受阻」
            if (unverified.Count > 0)
            {
                sb.AppendLine($"- ⚠ 另有 {unverified.Count} 个目标无法检查是否被占位（检查出错，原因已写入游戏日志），不能视为未受阻：");
                foreach (var r in unverified.Take(MaxBlockerLines))
                    sb.AppendLine($"  - ({r.X},{r.Z}) {r.EntityDef}");
                if (unverified.Count > MaxBlockerLines)
                    sb.AppendLine($"  - 仅列出前 {MaxBlockerLines} 个");
            }
        }

        /// <summary>记录目标尚缺的材料。安装蓝图没有材料成本，调用方必须跳过：其 TotalMaterialCost 会向游戏日志报错。</summary>
        private static void CollectMaterialNeeds(Row row, IConstructible constructible)
        {
            var costs = constructible.TotalMaterialCost();
            if (costs == null) return;

            foreach (var cost in costs)
            {
                int needed = constructible.ThingCountNeeded(cost.thingDef);
                if (needed > 0) row.MaterialNeeds.Add((cost.thingDef, needed));
            }
        }

        /// <summary>
        /// 把目标的阻塞物检查结果写入 row。检查抛出异常时把 row 标记为检查失败并记录日志，
        /// 不能写成「没有被占位」，那会让调用方把未知当成未受阻。
        /// </summary>
        private static void FindBlocker(Thing thing, Row row)
        {
            try
            {
                var blocker = GenConstruct.FirstBlockingThing(thing, null);
                row.Blocker = blocker == null ? null : $"{blocker.Label}({blocker.Position.x},{blocker.Position.z})";
            }
            catch (Exception ex)
            {
                row.BlockerCheckFailed = true;
                McpLog.Warn($"[ListConstruction] 检查阻塞物失败 ({thing.def.defName} @{thing.Position.x},{thing.Position.z}): {ToolRegistry.FormatExceptionChain(ex)}");
            }
        }

        /// <summary>供 advance_tick(observe=["construction"]) 使用的紧凑建造进度、待料与占位摘要</summary>
        internal static void AppendCompactSummary(StringBuilder sb, Map map)
        {
            try
            {
                var rows = new List<Row>();
                foreach (var t in map.listerThings.ThingsInGroup(ThingRequestGroup.Blueprint))
                {
                    if (t is Blueprint bp)
                        rows.Add(Row.FromBlueprint(bp));
                }
                foreach (var t in map.listerThings.ThingsInGroup(ThingRequestGroup.BuildingFrame))
                {
                    if (t is Frame frame)
                        rows.Add(Row.FromFrame(frame));
                }

                if (rows.Count == 0)
                {
                    sb.AppendLine("- 建造: 无未完成蓝图/框架");
                    return;
                }

                int bpCount = rows.Count(r => r.Status != BuildStatus.Frame);
                int frCount = rows.Count - bpCount;
                var topDefs = rows
                    .GroupBy(r => r.EntityDef)
                    .OrderByDescending(g => g.Count())
                    .ThenBy(g => g.Key, StringComparer.Ordinal)
                    .Take(5)
                    .Select(g => $"{g.Key}×{g.Count()}");
                int moreDefs = rows.Select(r => r.EntityDef).Distinct().Count() - 5;
                string defSummary = string.Join(", ", topDefs) + (moreDefs > 0 ? $" 等" : "");
                sb.AppendLine($"- 建造: 蓝图 {bpCount} / 框架 {frCount}（{defSummary}）");

                var needs = new Dictionary<ThingDef, int>();
                foreach (var row in rows)
                {
                    foreach (var (def, needed) in row.MaterialNeeds)
                        needs[def] = needs.GetValueOrDefault(def) + needed;
                }
                if (needs.Count > 0)
                {
                    var matParts = needs
                        .OrderByDescending(kv => kv.Value)
                        .ThenBy(kv => kv.Key.defName, StringComparer.Ordinal)
                        .Take(6)
                        .Select(kv =>
                        {
                            int stock = map.resourceCounter.GetCount(kv.Key);
                            string warn = kv.Value > stock ? "⚠" : "";
                            return $"{kv.Key.label}缺{kv.Value}(库{stock}{warn})";
                        });
                    sb.AppendLine($"  - 待料: {string.Join(", ", matParts)}");
                }

                var blocked = rows.Where(r => r.Blocker != null).ToList();
                int unverified = rows.Count(r => r.BlockerCheckFailed);
                if (blocked.Count > 0 || unverified > 0)
                {
                    var blockerParts = blocked.Take(3).Select(r => $"({r.X},{r.Z}){r.EntityDef}←{r.Blocker}");
                    string blockedText = blocked.Count > 0
                        ? $"{blocked.Count}处（{string.Join(", ", blockerParts)}{(blocked.Count > 3 ? " 等" : "")}）"
                        : "0处";
                    string unverifiedText = unverified > 0 ? $"，另有{unverified}处检查失败" : "";
                    sb.AppendLine($"  - 占位: {blockedText}{unverifiedText}");
                }
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[ListConstruction] 紧凑建造摘要失败: {ToolRegistry.FormatExceptionChain(ex)}");
            }
        }

        private static string StatusLabel(BuildStatus status) => status switch
        {
            BuildStatus.Blueprint => "蓝图",
            BuildStatus.InstallBlueprint => "安装蓝图",
            _ => "框架",
        };

        public (int minX, int minZ, int maxX, int maxZ)? GetTargetRange(JsonElement? args)
        {
            if (args == null) return null;
            if (!args.Value.TryGetProperty("pos_x", out var jX) || !jX.TryGetInt32(out var posX)) return null;
            if (!args.Value.TryGetProperty("pos_y", out var jY) || !jY.TryGetInt32(out var posY)) return null;
            int endX = posX, endY = posY;
            if (args.Value.TryGetProperty("end_x", out var jEx) && jEx.TryGetInt32(out var ex)) endX = ex;
            if (args.Value.TryGetProperty("end_y", out var jEy) && jEy.TryGetInt32(out var ey)) endY = ey;
            return (Math.Min(posX, endX), Math.Min(posY, endY), Math.Max(posX, endX), Math.Max(posY, endY));
        }

        private static bool MatchFilter(BuildableDef? entity, string label, string keyword, string defName)
        {
            var entityName = entity?.defName ?? "";
            if (!string.IsNullOrEmpty(defName)
                && !entityName.Equals(defName, StringComparison.OrdinalIgnoreCase))
                return false;

            if (string.IsNullOrEmpty(keyword)) return true;
            if (entityName.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (!string.IsNullOrEmpty(label) && label.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
            var entityLabel = entity?.label ?? "";
            if (entityLabel.IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        private sealed class Row
        {
            public BuildStatus Status;
            public string EntityDef = "";
            public string Stuff = "-";
            public int X;
            public int Z;
            public string Rotation = "N";
            public string Progress = "-";
            public string Label = "";
            /// <summary>尚缺的材料：材料定义与还缺的数量。安装蓝图不消耗材料，恒为空</summary>
            public readonly List<(ThingDef def, int needed)> MaterialNeeds = new();
            /// <summary>占位物的「名称(坐标)」。没有被占位，或检查失败时为 null，两种情况由 BlockerCheckFailed 区分</summary>
            public string? Blocker;
            /// <summary>阻塞物检查抛出了异常，此时无法判断该目标是否被占位</summary>
            public bool BlockerCheckFailed;

            public static Row FromBlueprint(Blueprint bp)
            {
                // 安装蓝图不消耗材料，其 TotalMaterialCost 会向游戏日志报错，不能调用
                bool isInstall = bp is Blueprint_Install;
                var entity = bp.def.entityDefToBuild;
                var row = new Row
                {
                    Status = isInstall ? BuildStatus.InstallBlueprint : BuildStatus.Blueprint,
                    EntityDef = entity?.defName ?? bp.def.defName,
                    // 只有建造蓝图记录了材料种类；安装蓝图的材质随被安装的建筑走，不在这里展开
                    Stuff = bp is Blueprint_Build build ? build.stuffToUse?.defName ?? "-" : "-",
                    X = bp.Position.x,
                    Z = bp.Position.z,
                    Rotation = RotLabel(bp.Rotation),
                    Progress = isInstall ? "-" : "0%",
                    Label = Sanitize(bp.Label)
                };
                if (!isInstall) CollectMaterialNeeds(row, bp);
                FindBlocker(bp, row);
                return row;
            }

            public static Row FromFrame(Frame frame)
            {
                var entity = frame.def.entityDefToBuild;
                var pct = Math.Max(0, Math.Min(100, (int)Math.Round(frame.PercentComplete * 100f)));
                var row = new Row
                {
                    Status = BuildStatus.Frame,
                    EntityDef = entity?.defName ?? frame.def.defName,
                    Stuff = frame.Stuff?.defName ?? frame.EntityToBuildStuff()?.defName ?? "-",
                    X = frame.Position.x,
                    Z = frame.Position.z,
                    Rotation = RotLabel(frame.Rotation),
                    Label = Sanitize(frame.Label)
                };
                CollectMaterialNeeds(row, frame);
                // 材料未送齐的框架无法施工，此时显示「待料」比显示 0% 更能说明停滞原因
                row.Progress = row.MaterialNeeds.Count > 0 ? "待料" : $"{pct}%";
                FindBlocker(frame, row);
                return row;
            }

            private static string RotLabel(Rot4 rot)
            {
                if (rot == Rot4.North) return "N";
                if (rot == Rot4.East) return "E";
                if (rot == Rot4.South) return "S";
                if (rot == Rot4.West) return "W";
                return rot.ToStringHuman();
            }

            private static string Sanitize(string s)
            {
                if (string.IsNullOrEmpty(s)) return "";
                return s.Replace("|", "/").Replace("\n", " ").Replace("\r", "");
            }
        }
    }
}

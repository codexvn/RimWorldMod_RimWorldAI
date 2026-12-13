using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Verse;
using RimWorld;
using RimWorldMCP.Helpers;

namespace RimWorldMCP
{
    /// <summary>游戏上下文构建工具——生成殖民地状态摘要文本</summary>
    public static class GameContextProvider
    {
        public static string BuildPauseStatus()
        {
            var tm = Find.TickManager;
            if (tm == null) return "游戏速度未知";
            if (GamePaceEnforcer.IsSlowSpeedRunning)
                return $"游戏运行中（{GameSpeedHelper.FormatMultiplier(GamePaceEnforcer.ActiveSlowMultiplier)} 倍慢速）";
            if (!tm.Paused) return "游戏运行中";

            var sb = new StringBuilder();
            sb.Append("游戏已暂停");
            if (tm.ForcePaused)
            {
                var reasons = BuildForcePauseReasons();
                sb.Append(reasons.Length > 0 ? $"（强制暂停: {reasons}）" : "（强制暂停）");
            }
            else if (GamePaceEnforcer.IsCriticalPauseHold)
            {
                sb.Append("（高危事件自动暂停）");
            }
            else sb.Append("（手动暂停）");

            if (GamePaceEnforcer.IsSlowSpeedConfigured)
                sb.Append($"；{GameSpeedHelper.SlowSpeedOnHold(tm.ForcePaused)}");
            return sb.ToString();
        }

        /// <summary>强制暂停的原因清单：锁定暂停的窗口、长事件、地块选择器。只能在游戏已加载时调用。</summary>
        public static string BuildForcePauseReasons()
        {
            var reasons = new List<string>();
            var ws = Find.WindowStack;
            if (ws != null)
            {
                for (int i = 0; i < ws.Count; i++)
                {
                    var w = ws[i];
                    if (w.forcePause && w.GetType().Name != "ImmediateWindow")
                        reasons.Add($"窗口\"{w.GetType().Name}\"锁定");
                }
            }
            if (LongEventHandler.ForcePause) reasons.Add("长事件处理中");
            if (Find.TilePicker?.Active == true) reasons.Add("地块选择器激活");
            return string.Join("; ", reasons);
        }

        public static string BuildGameContext()
        {
            var sb = new StringBuilder();
            var map = Find.CurrentMap;
            var colonists = PawnsFinder.AllMaps_FreeColonistsSpawned;

            sb.AppendLine("## 殖民地概况");
            sb.AppendLine($"- {BuildPauseStatus()}");
            sb.AppendLine(map != null
                ? $"- 地图: {map.Tile} | 大小: {map.Size.x}x{map.Size.z} | 时间: {GameTimeHelper.CurrentTime()}"
                : $"- 地图: 尚未进入地图（世界地图界面或地图加载中）| 时间: {GameTimeHelper.CurrentTime()}");

            int freeColonists = colonists.Count;
            var prisoners = PawnsFinder.AllMaps_PrisonersOfColony;
            sb.AppendLine($"- 自由殖民者: {freeColonists}人 | 囚犯: {prisoners.Count}人");
            try { MoodDiagnosticsHelper.AppendContextLine(sb, map, colonists); }
            catch (Exception ex) { McpLog.Warn($"[GameContext] 读取心情与期望摘要失败: {ex.Message}"); }

            var animals = PawnsFinder.AllMaps_Spawned
                .Where(p => p.Faction == Faction.OfPlayer && p.RaceProps.Animal).ToList();
            if (animals.Count > 0)
            {
                var animalGroups = animals.GroupBy(a => a.def.label).Select(g => $"{g.Key} x{g.Count()}");
                sb.AppendLine($"- 动物: {string.Join(", ", animalGroups)}");
            }

            sb.AppendLine();
            sb.AppendLine("## 资源库存概要");
            if (map != null)
            {
                var resources = map.resourceCounter?.AllCountedAmounts;
                if (resources != null)
                {
                    var keyDefs = new[] { "Steel", "WoodLog", "Plasteel", "ComponentIndustrial",
                        "ComponentSpacer", "Silver", "Gold", "Uranium", "Chemfuel" };
                    foreach (var defName in keyDefs)
                        foreach (var kv in resources)
                            if (kv.Key.defName == defName && kv.Value > 0)
                            { sb.AppendLine($"- {kv.Key.label}: {kv.Value}"); break; }

                    // 天数已经按殖民者人数折算，输出必须带上人数，否则会被读成全殖民地的总储备
                    int foodPortions = NativeAlertHelper.CountColonistFoodPortions(map);
                    string foodDays = colonists.Count > 0
                        ? $"，约 {NativeAlertHelper.CalcFoodDays(map, colonists.Count)} 天（按 {colonists.Count} 人、每人每天 {NativeAlertHelper.NutritionPerColonistPerDay:0.0#} 营养计）"
                        : "";
                    sb.AppendLine($"- 食物储备: 人体可食 {foodPortions} 份{foodDays}{NativeAlertHelper.BuildColonistFoodNote(map)}");
                }
            }

            sb.AppendLine();
            sb.AppendLine("## 电力");
            if (map?.powerNetManager?.AllNetsListForReading != null)
            {
                float totalGenerated = 0f, totalUsed = 0f, totalStored = 0f, totalStoredMax = 0f;
                foreach (var net in map.powerNetManager.AllNetsListForReading)
                {
                    foreach (var comp in net.powerComps)
                        if (comp.PowerOutput > 0) totalGenerated += comp.PowerOutput;
                        else if (comp.PowerOutput < 0) totalUsed += -comp.PowerOutput;
                    foreach (var batt in net.batteryComps)
                    { totalStored += batt.StoredEnergy; totalStoredMax += batt.Props.storedEnergyMax; }
                }
                sb.AppendLine($"- 发电: {totalGenerated / 1000f:F0} kW | 用电: {totalUsed / 1000f:F0} kW");
                if (totalStoredMax > 0)
                    sb.AppendLine($"- 储电: {totalStored / 1000f:F0} / {totalStoredMax / 1000f:F0} kWd ({totalStored / totalStoredMax * 100f:F0}%)");
                sb.AppendLine($"- 平衡: {(totalGenerated >= totalUsed ? "盈余" : "赤字")} {Math.Abs(totalGenerated - totalUsed) / 1000f:F0} kW");
            }
            else sb.AppendLine("- 无电网数据");

            sb.AppendLine();
            sb.AppendLine("## 研究进度");
            var rm = Find.ResearchManager;
            if (rm != null)
            {
                var curProj = rm.GetProject();
                if (curProj != null) sb.AppendLine($"- 当前: {curProj.label} ({(int)(curProj.ProgressPercent * 100f)}%)");
                else sb.AppendLine("- 当前: 无");
                try
                {
                    var allProjects = DefDatabase<ResearchProjectDef>.AllDefsListForReading;
                    int completedCount = allProjects.Count(p => p.IsFinished);
                    sb.AppendLine($"- 已完成: {completedCount}项 / {allProjects.Count}项");
                }
                catch (Exception ex) { McpLog.Warn($"[GameContext] 统计研究项目失败: {ex.Message}"); }
            }

            sb.AppendLine();
            sb.AppendLine("## 威胁与财富");
            if (map != null)
            {
                AppendEnemySummary(sb, map);
                try { RaidThreatEstimator.AppendContextLines(sb, map); }
                catch (Exception ex) { McpLog.Warn($"[GameContext] 读取财富与袭击点数失败: {ex.Message}"); }
                try
                {
                    var st = Find.Storyteller;
                    if (st != null)
                    {
                        sb.AppendLine($"- 难度: {st.difficultyDef?.label ?? "?"} | 叙事者: {st.def?.label ?? "?"}");
                    }
                }
                catch (Exception ex) { McpLog.Warn($"[GameContext] 读取难度信息失败: {ex.Message}"); }
            }

            sb.AppendLine();
            sb.AppendLine("## 天气与环境");
            if (map != null)
            {
                try
                {
                    sb.AppendLine($"- 室外温度: {map.mapTemperature.OutdoorTemp:F0}°C");
                    var weather = map.weatherManager?.curWeather;
                    if (weather != null)
                    {
                        sb.AppendLine($"- 天气: {weather.label}");
                        if (weather.rainRate > 0) sb.AppendLine($"- 降雨: {weather.rainRate * 100f:F0}%");
                        if (weather.snowRate > 0) sb.AppendLine($"- 降雪: {weather.snowRate * 100f:F0}%");
                    }
                    var season = GenLocalDate.Season(map);
                    if (season != Season.Undefined)
                    {
                        string sl = season switch { Season.Spring => "春", Season.Summer => "夏",
                            Season.Fall => "秋", Season.Winter => "冬", _ => season.ToString() };
                        sb.AppendLine($"- 季节: {sl}");
                    }
                }
                catch (Exception ex) { McpLog.Warn($"[GameContext] 读取天气失败: {ex.Message}"); }
            }

            sb.AppendLine();
            sb.AppendLine("## 活跃警报");
            try
            {
                var alerts = NativeAlertHelper.GetActiveAlerts();
                if (alerts.Count == 0) sb.AppendLine("- 无");
                else
                    foreach (var a in alerts.OrderByDescending(a => a.Priority).ThenBy(a => a.Label))
                    {
                        string prio = a.Priority switch { 2 => "!!", 1 => "! ", _ => "  " };
                        sb.AppendLine($"- [{prio}] {a.Label}");
                    }
            }
            catch (Exception ex) { McpLog.Warn($"[GameContext] 读取警报失败: {ex.Message}"); }

            sb.AppendLine();
            sb.AppendLine("## 当前工作单");
            if (map != null)
            {
                try
                {
                    var tables = map.listerBuildings?.AllBuildingsColonistOfClass<Building_WorkTable>()
                        ?? Enumerable.Empty<Building_WorkTable>();
                    bool hasBills = false;
                    foreach (var table in tables)
                    {
                        var bills = table.billStack?.Bills;
                        if (bills != null && bills.Count > 0)
                        {
                            hasBills = true;
                            sb.AppendLine($"### {table.def.label}");
                            foreach (var bill in bills)
                            {
                                string status = bill.suspended ? "(暂停)" : "";
                                sb.AppendLine($"- {bill.Label} {status}");
                            }
                        }
                    }
                    if (!hasBills) sb.AppendLine("- 暂无");
                }
                catch (Exception ex) { McpLog.Warn($"[GameContext] 读取工作单失败: {ex.Message}"); }
            }

            return sb.ToString().TrimEnd();
        }

        /// <summary>供 advance_tick 使用的紧凑环境摘要（室外温度 + 天气）</summary>
        internal static string BuildCompactWeather(Map map)
        {
            try
            {
                var temp = $"{map.mapTemperature.OutdoorTemp:F0}°C";
                var weather = map.weatherManager?.curWeather?.label;
                return string.IsNullOrEmpty(weather) ? $"室外 {temp}" : $"室外 {temp} {weather}";
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[GameContext] 读取紧凑天气失败: {ex.Message}");
                return "";
            }
        }

        /// <summary>供 advance_tick(include=["resources"]) 使用的紧凑食物/关键资源/电力/研究摘要</summary>
        internal static void AppendCompactResources(StringBuilder sb, Map map, IReadOnlyList<Pawn> colonists)
        {
            try
            {
                var resParts = new List<string>();
                int foodPortions = NativeAlertHelper.CountColonistFoodPortions(map);
                string foodText = colonists.Count > 0
                    ? $"食物 {foodPortions}份(约{NativeAlertHelper.CalcFoodDays(map, colonists.Count)}天)"
                    : $"食物 {foodPortions}份";
                resParts.Add(foodText);

                var resources = map.resourceCounter?.AllCountedAmounts;
                if (resources != null)
                {
                    var keyDefs = new[] { "Steel", "WoodLog", "ComponentIndustrial", "Plasteel", "Silver", "Chemfuel" };
                    var stockItems = new List<string>();
                    foreach (var defName in keyDefs)
                    {
                        foreach (var kv in resources)
                        {
                            if (kv.Key.defName == defName && kv.Value > 0)
                            {
                                stockItems.Add($"{kv.Key.label}{kv.Value}");
                                break;
                            }
                        }
                    }
                    if (stockItems.Count > 0)
                        resParts.Add(string.Join("/", stockItems));
                }
                sb.AppendLine($"- 资源: {string.Join(" | ", resParts)}");
            }
            catch (Exception ex) { McpLog.Warn($"[GameContext] 读取紧凑资源失败: {ex.Message}"); }

            try
            {
                var infraParts = new List<string>();
                var nets = map.powerNetManager?.AllNetsListForReading;
                if (nets != null && nets.Count > 0)
                {
                    float gen = 0f, use = 0f, stored = 0f, storedMax = 0f;
                    foreach (var net in nets)
                    {
                        foreach (var comp in net.powerComps)
                            if (comp.PowerOutput > 0) gen += comp.PowerOutput;
                            else if (comp.PowerOutput < 0) use += -comp.PowerOutput;
                        foreach (var batt in net.batteryComps)
                        { stored += batt.StoredEnergy; storedMax += batt.Props.storedEnergyMax; }
                    }
                    if (gen > 0f || use > 0f || storedMax > 0f)
                    {
                        string bal = gen >= use ? $"盈余{(gen - use) / 1000f:F1}kW" : $"赤字{(use - gen) / 1000f:F1}kW";
                        string battStr = storedMax > 0f ? $"，储电{stored / storedMax * 100f:F0}%" : "";
                        infraParts.Add($"电力 {gen / 1000f:F1}/{use / 1000f:F1}kW({bal}{battStr})");
                    }
                }

                var proj = Find.ResearchManager?.GetProject();
                infraParts.Add(proj != null
                    ? $"研究: {proj.label}({(int)(proj.ProgressPercent * 100f)}%)"
                    : "研究: 无");

                if (infraParts.Count > 0)
                    sb.AppendLine($"- 设施: {string.Join(" | ", infraParts)}");
            }
            catch (Exception ex) { McpLog.Warn($"[GameContext] 读取紧凑电力/研究失败: {ex.Message}"); }
        }

        /// <summary>供 advance_tick(include=["alerts"]) 使用的单行活跃警报摘要</summary>
        internal static void AppendCompactAlerts(StringBuilder sb)
        {
            try
            {
                var alerts = NativeAlertHelper.GetActiveAlerts();
                if (alerts.Count == 0)
                {
                    sb.AppendLine("- 活跃警报: 无");
                    return;
                }
                var items = alerts
                    .OrderByDescending(a => a.Priority)
                    .ThenBy(a => a.Label)
                    .Select(a =>
                    {
                        string prio = a.Priority switch { 2 => "!!", 1 => "!", _ => "" };
                        return string.IsNullOrEmpty(prio) ? a.Label : $"[{prio}]{a.Label}";
                    });
                sb.AppendLine($"- 活跃警报: {string.Join(", ", items)}");
            }
            catch (Exception ex) { McpLog.Warn($"[GameContext] 读取紧凑警报失败: {ex.Message}"); }
        }

        /// <summary>
        /// 按种类汇总地图上的敌方 pawn，每种给出最近个体的位置、方位与距离。
        /// 方位必须有基准点：取殖民者的平均位置代表殖民地，当前地图没有殖民者时退回地图中心并在输出中注明。
        /// </summary>
        internal static void AppendEnemySummary(StringBuilder sb, Map map, bool omitWhenEmpty = false)
        {
            var colonists = map.mapPawns.FreeColonistsSpawned;
            var origin = new IntVec3(map.Size.x / 2, 0, map.Size.z / 2);
            string originName = "地图中心";
            if (colonists.Count > 0)
            {
                int sumX = 0, sumZ = 0;
                foreach (var c in colonists)
                {
                    sumX += c.Position.x;
                    sumZ += c.Position.z;
                }
                origin = new IntVec3(sumX / colonists.Count, 0, sumZ / colonists.Count);
                originName = "殖民者中心";
            }

            int active = 0, downed = 0;
            // 种类 → (数量, 最近个体到基准点的距离, 最近个体的位置)
            var groups = new Dictionary<string, (int count, int dist, IntVec3 pos)>();
            foreach (var pawn in map.mapPawns.AllPawnsSpawned)
            {
                if (pawn.Dead || pawn.Fogged() || !pawn.HostileTo(Faction.OfPlayer)) continue;
                if (pawn.Downed)
                {
                    downed++;
                    continue;
                }
                active++;

                int dist = (int)pawn.Position.DistanceTo(origin);
                groups.TryGetValue(pawn.KindLabel, out var group);
                bool nearest = group.count == 0 || dist < group.dist;
                groups[pawn.KindLabel] = (group.count + 1, nearest ? dist : group.dist, nearest ? pawn.Position : group.pos);
            }

            if (active == 0 && downed == 0)
            {
                if (!omitWhenEmpty)
                    sb.AppendLine("- 地图敌人: 无");
                return;
            }

            sb.AppendLine($"- 地图敌人: {(active == 0 ? "无活跃敌人" : $"{active} 个活跃敌人")}" +
                (downed > 0 ? $"（另有 {downed} 个已倒地）" : ""));
            if (active == 0) return;

            sb.AppendLine($"  - 以下方位与距离以{originName} ({origin.x},{origin.z}) 为基准：");
            foreach (var kv in groups.OrderByDescending(g => g.Value.count).ThenBy(g => g.Key, StringComparer.Ordinal))
            {
                var g = kv.Value;
                string dir = DescribeDirection(origin, g.pos);
                sb.AppendLine($"  - {kv.Key} x{g.count}：最近 ({g.pos.x},{g.pos.z})，{(dir.Length > 0 ? dir + " " : "")}约 {g.dist} 格");
            }
        }

        /// <summary>
        /// 目标相对基准点的八方位中文名称（东北、西北、东南、西南等，东西在前、南北在后）。
        /// 地图网格 z 轴向北递增、x 轴向东递增。
        /// </summary>
        private static string DescribeDirection(IntVec3 origin, IntVec3 target)
        {
            int dx = target.x - origin.x;
            int dz = target.z - origin.z;
            string eastWest = dx > 0 ? "东" : dx < 0 ? "西" : "";
            string northSouth = dz > 0 ? "北" : dz < 0 ? "南" : "";
            return eastWest + northSouth;
        }
    }
}

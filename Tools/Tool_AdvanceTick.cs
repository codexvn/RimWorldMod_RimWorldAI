using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using UnityEngine;
using RimWorld;
using RimWorldMCP.Harmony;
using RimWorldMCP.Helpers;
using Verse;

namespace RimWorldMCP.Tools
{
    public class Tool_AdvanceTick : ITool, INoMapRequired
    {
        private static readonly string[] ValidObserveSections =
            { "mood", "resources", "threat", "alerts", "construction", "colonists", "raid" };

        private const string ObserveDescription =
            "可选，默认 []（仅返回极简时间/人口/敌人底板）。按需指定推进结束后附加的状态模块，各枚举返回内容与样例：\n" +
            "- mood：平均心情、崩溃风险人员与趋势、期望/娱乐类型缺口、多人负面情绪与风险人员扣分项。样例：`- 心情与期望: 平均 61% | 风险(1人): Alice 29%→18%(崩溃阈值35%) | 期望: 中等(娱乐类型 2/4，缺2种)` / `- 多人负面情绪: [持续]破烂衣物: 3人(-3)` / `  - Alice 扣分项: 缺乏娱乐-10, 疼痛-8`\n" +
            "- resources：食物份数与可用天数、关键建材库存、电网发电/用电/储电、当前研究进度。样例：`- 资源: 食物 24份(约2天) | 钢铁420/原木310/零部件8` / `- 设施: 电力 2.4/1.8kW(盈余0.6kW，储电78%) | 研究: 炮塔(64%)`\n" +
            "- threat：袭击计算财富拆解与当前袭击点数（与 raid 同传时自动去重）。样例：`- 袭击计算财富: 118,500（物品 62,000 / 建筑×0.5 31,500 / 生物 25,000）` / `- 当前袭击点数: 1,420 点（财富 850 + 人口/战宠 320，适应系数 1.05 × 难度 1.00）`\n" +
            "- alerts：活跃原生警报清单。样例：`- 活跃警报: [!!]极度崩溃风险, [!]食物不足`\n" +
            "- construction：未完成蓝图/框架计数、Top5 类型、待料缺口（⚠表示库存不足）与占位阻塞。样例：`- 建造: 蓝图 12 / 框架 3（Wall×10, Bed×2）` / `  - 待料: 钢铁缺120(库80⚠)` / `  - 占位: 1处（(142,135)Wall←松树(142,135)）`\n" +
            "- colonists：逐人紧凑位置、血量/流血、心情、全部非 100% 身体能力（高于或低于 100% 均提示并附 UI Hover 归因，含 Mod 能力）/偏离移速/Hediff 属性修正、状态标记与当前任务。样例：`- Alice(ID:1024) (140,132) 血86%/流血12% 心45% [能力:移动55%(左腿: 0 / 30), 操作125%(仿生臂) | 移速:2.53 格/秒(基4.60 格/秒; 移动: x55%)][征召] | 站立`\n" +
            "- raid：点数拆解、已解锁袭击/抵达方式及各敌对派系下波规模估算。样例：`- 海盗: 6~9人(中位8) | 兵种: 枪手×4, 近战×2 | 武器: 突击步枪(射31/穿16%) | 护甲: 利器40~65%`";

        private static bool IsAutoScreenshotEnabled =>
            RimWorldMCPMod.Instance?.Settings?.AutoScreenshotOnAdvance ?? true;

        public string Name => "advance_tick";
        public string Description => IsAutoScreenshotEnabled
            ? "受控推进游戏时间（冻结/慢速托管模式下的时间推进方式）。ticks 为推进量（2500=1小时，上限 60000）；speed 为推进的速度档位（档位 1/2/3/4 对应游戏的 normal/fast/superfast/ultrafast，名义倍率 1/3/6/15 倍，默认 4=Ultrafast；0.1/0.2/0.5 为本 Mod 通过补丁实现的慢速倍率）；interrupt_level 为事件中断阈值（info/warning/critical，默认 warning），低于阈值的事件不会中断推进但仍会随返回带出；observe 为可选状态枚举数组（默认 [] 仅返回极简时间/人口/敌人底板，按需附加 mood/resources/threat/alerts/construction/colonists/raid）。当前已开启结算自动截图：必须提供 pos_x/end_x/pos_y/end_y 闭区间坐标，推进结束后会切到该范围截取原分辨率带网格 JPEG 并复原镜头，同时返回文本与 Image content。我方单位受伤、任一此前未逃跑的殖民者新进入逃跑状态，或任一此前不空闲的殖民者变为空闲时也会中断。结束后按当前时间策略恢复。"
            : "受控推进游戏时间（冻结/慢速托管模式下的时间推进方式）。ticks 为推进量（2500=1小时，上限 60000）；speed 为推进的速度档位（档位 1/2/3/4 对应游戏的 normal/fast/superfast/ultrafast，名义倍率 1/3/6/15 倍，默认 4=Ultrafast；0.1/0.2/0.5 为本 Mod 通过补丁实现的慢速倍率）；interrupt_level 为事件中断阈值（info/warning/critical，默认 warning），低于阈值的事件不会中断推进但仍会随返回带出；observe 为可选状态枚举数组（默认 [] 仅返回极简时间/人口/敌人底板，按需附加 mood/resources/threat/alerts/construction/colonists/raid）。我方单位受伤、任一此前未逃跑的殖民者新进入逃跑状态，或任一此前不空闲的殖民者变为空闲时也会中断。结束后按当前时间策略恢复。";

        public JsonElement InputSchema
        {
            get
            {
                var ticksProp = new { type = "integer", description = "要运行的 tick 数（1~60000）。2500 tick = 1 游戏小时。" };
                var speedProp = new { type = "number", description = $"可选，默认 4。取值支持游戏档位序号 1/2/3/4（对应 normal/fast/superfast/ultrafast：{GameSpeedHelper.GearMultipliers}）以及慢速倍率 0.1/0.2/0.5（{GameSpeedHelper.SlowSpeedSummary}）。{GameSpeedHelper.MultiplierVaries}。" };
                var interruptProp = new { type = "string", @enum = new[] { "info", "warning", "critical" }, description = "可选，默认 warning。触发推进中断的最低事件等级：info（所有信件/消息/警报激活与解除）、warning（仪式失败、高危及以上警报、威胁/负面/死亡等）、critical（仅威胁/死亡/健康/负面/减速/被困及紧急警报）。未达阈值的事件仍会在返回中列出。" };
                var observeProp = new
                {
                    type = "array",
                    items = new
                    {
                        type = "string",
                        @enum = ValidObserveSections,
                        description = "状态模块名：mood=心情与扣分项, resources=资源/电力/研究, threat=财富与袭击点数, alerts=活跃警报, construction=建造待料/占位, colonists=逐人位置/血量/能力/任务, raid=各派系袭击估算"
                    },
                    description = ObserveDescription
                };

                if (IsAutoScreenshotEnabled)
                {
                    return JsonSerializer.SerializeToElement(new
                    {
                        type = "object",
                        properties = new
                        {
                            ticks = ticksProp,
                            speed = speedProp,
                            interrupt_level = interruptProp,
                            observe = observeProp,
                            pos_x = new { type = "integer", description = "必填（已开启自动截图）。取景范围最小 X 坐标（闭区间，截完自动复原镜头）。" },
                            end_x = new { type = "integer", description = "必填（已开启自动截图）。取景范围最大 X 坐标（含）。" },
                            pos_y = new { type = "integer", description = "必填（已开启自动截图）。取景范围最小 Y 坐标（闭区间）。" },
                            end_y = new { type = "integer", description = "必填（已开启自动截图）。取景范围最大 Y 坐标（含）。" }
                        },
                        required = new[] { "ticks", "pos_x", "end_x", "pos_y", "end_y" }
                    });
                }

                return JsonSerializer.SerializeToElement(new
                {
                    type = "object",
                    properties = new
                    {
                        ticks = ticksProp,
                        speed = speedProp,
                        interrupt_level = interruptProp,
                        observe = observeProp
                    },
                    required = new[] { "ticks" }
                });
            }
        }

        private sealed class PendingAdvance
        {
            public required int TargetTick { get; init; }
            public required int StartTick { get; init; }
            public required long StartTimestamp { get; init; }
            public required TaskCompletionSource<ToolResult> Tcs { get; init; }
            public required TimeSpeed SavedSpeed { get; init; }
            public required HashSet<int> InitialIdleIds { get; init; }
            public required HashSet<int> InitialFleeingIds { get; init; }
            public required EventLevel InterruptLevel { get; init; }
            public required HashSet<string> ObserveSections { get; init; }
        }

        private static PendingAdvance? _active;
        private static readonly object _lock = new();

        /// <summary>当前 advance 的订阅句柄 + 战斗日志缓冲</summary>
        private static List<CombatSummary>? _combatLogs;
        private static IDisposable? _combatSub;


        /// <summary>是否有等待中的 tick advance（AutoPauseGuard 据此跳过自动暂停）</summary>
        public static bool IsActive
        {
            get { lock (_lock) return _active != null; }
        }

        private static bool IsColonistFleeing(Pawn p) =>
            p.CurJobDef == JobDefOf.Flee ||
            p.CurJobDef == JobDefOf.FleeAndCower ||
            p.CurJobDef == JobDefOf.FleeAndCowerShort;

        private static string FormatGameDuration(int ticks)
        {
            if (ticks <= 0) return "0 tick";
            if (ticks >= 2500)
                return $"约 {ticks / 2500f:0.0} 游戏小时";
            float minutes = ticks * 60f / 2500f;
            if (minutes >= 1f)
                return $"约 {minutes:0.0} 游戏分钟";
            return $"约 {ticks / 60f:0.1} 游戏秒";
        }

        private static string FormatProgress(PendingAdvance item, int currentTick, bool interrupted)
        {
            int requested = Math.Max(0, item.TargetTick - item.StartTick);
            int elapsed = Math.Max(0, currentTick - item.StartTick);
            int remaining = Math.Max(0, requested - elapsed);
            double wallSec = (Stopwatch.GetTimestamp() - item.StartTimestamp) / (double)Stopwatch.Frequency;
            if (interrupted)
            {
                string dur = elapsed > 0 ? $"，{FormatGameDuration(elapsed)}" : "";
                return $"已推进 {elapsed} / {requested} tick{dur}，剩余 {remaining} tick，耗时 {wallSec:0.1}秒";
            }
            return $"已推进 {elapsed} tick（{FormatGameDuration(elapsed)}，耗时 {wallSec:0.1}秒）";
        }

        private static void DisposeCombatSubscription()
        {
            _combatSub?.Dispose();
            _combatSub = null;
            _combatLogs = null;
        }

        /// <summary>取消所有等待中的 advance_tick（中断按钮 / 玩家手动暂停触发）</summary>
        public static void CancelAll()
        {
            PendingAdvance? cancelled;
            lock (_lock)
            {
                cancelled = _active;
                _active = null;
            }
            DisposeCombatSubscription();
            var tm = Find.TickManager;
            int current = tm?.TicksGame ?? 0;
            // Advance 模式下：恢复暂停（手动中断标记为用户暂停，不误报高危暂停）
            if (GamePaceEnforcer.AdvanceTargetTick > 0)
            {
                GamePaceEnforcer.CompleteAdvance(forcePause: true, isUserPause: true);
            }
            else if (tm != null && cancelled != null)
            {
                tm.CurTimeSpeed = cancelled.SavedSpeed;
            }
            cancelled?.Tcs.TrySetResult(ToolResult.Success(
                $"advance_tick 已被中断（{FormatProgress(cancelled, current, interrupted: true)}），已恢复原速度。"));
        }

        /// <summary>每帧主线程调用</summary>
        public static void ProcessPending()
        {
            var tickManager = Find.TickManager;
            if (tickManager == null) return;
            int current = tickManager.TicksGame;

            PendingAdvance? active;
            lock (_lock)
            {
                active = _active;
                if (active == null) return;
            }

            bool highDanger = NotificationBus.HighDangerPending;
            string? highDangerReason = highDanger ? NotificationBus.LastHighDangerReason : null;
            if (highDanger)
            {
                NotificationBus.HighDangerPending = false;
                NotificationBus.LastHighDangerReason = null;
            }
            var maxEventLevel = NotificationBus.PeekMaxLevel();
            bool hasCriticalEvent = highDanger || maxEventLevel >= EventLevel.Critical;
            bool eventStop = highDanger || maxEventLevel >= active.InterruptLevel;

            // 殖民者受到攻击（Hook_Combat PostApplyDamage 置 HighDangerPending，已被 highDanger 覆盖）
            // 或此前未逃跑的殖民者新进入逃跑/恐慌状态 → 停止推进（推进前已在逃跑的不重复秒断）
            Pawn? newlyFleeing = null;
            if (!eventStop && !tickManager.Paused)
            {
                var map = Find.CurrentMap;
                if (map != null && map.IsPlayerHome)
                {
                    newlyFleeing = map.mapPawns.FreeColonistsSpawned
                        .FirstOrDefault(p => IsColonistFleeing(p) && !active.InitialFleeingIds.Contains(p.thingIDNumber));
                }
            }
            bool colonistsFleeing = newlyFleeing != null;

            bool reachedTarget = current >= active.TargetTick || GamePaceEnforcer.IsAdvanceComplete(current);

            Pawn? newlyIdle = null;
            if (!highDanger && !eventStop && !colonistsFleeing && !reachedTarget && !tickManager.Paused)
            {
                var map = Find.CurrentMap;
                if (map != null && map.IsPlayerHome)
                {
                    newlyIdle = map.mapPawns.FreeColonistsSpawned
                        .FirstOrDefault(p => p.mindState.IsIdle && !p.IsQuestLodger() && !p.Drafted
                            && !active.InitialIdleIds.Contains(p.thingIDNumber));
                }
            }
            bool colonistsIdle = newlyIdle != null;

            bool interrupted = false;
            bool isUserPause = false;
            bool forcePause = false;
            string interruptReason = "";

            if (tickManager.Paused)
            {
                interrupted = true;
                forcePause = true;
                isUserPause = true;
                if (tickManager.ForcePaused)
                {
                    var reasons = GameContextProvider.BuildForcePauseReasons();
                    interruptReason = reasons.Length > 0 ? $"游戏被强制暂停（{reasons}）" : "游戏被强制暂停";
                }
                else
                {
                    interruptReason = "玩家手动暂停";
                }
            }
            else if (hasCriticalEvent || colonistsFleeing)
            {
                // 高危事件或新逃跑优先于到达目标 tick，防止最后一帧同帧漏掉强制暂停
                interrupted = true;
                forcePause = true;
                if (hasCriticalEvent)
                {
                    var brief = NotificationBus.PeekBriefSummary(3, EventLevel.Critical);
                    if (!string.IsNullOrEmpty(brief))
                        interruptReason = $"事件触发 — {brief}";
                    else if (!string.IsNullOrEmpty(highDangerReason))
                        interruptReason = $"事件触发 — {highDangerReason}";
                    else
                        interruptReason = "事件触发 — 高危事件";
                }
                else
                {
                    interruptReason = $"殖民者逃跑中 ({newlyFleeing!.LabelShort})";
                }
            }
            else if (reachedTarget)
            {
                interrupted = false;
            }
            else if (eventStop || colonistsIdle)
            {
                interrupted = true;
                if (eventStop)
                {
                    var brief = NotificationBus.PeekBriefSummary(3, active.InterruptLevel);
                    interruptReason = string.IsNullOrEmpty(brief) ? "事件触发" : $"事件触发 — {brief}";
                }
                else
                {
                    interruptReason = $"殖民者出现空闲 ({newlyIdle!.LabelShort})";
                }
            }
            else
            {
                return;
            }

            lock (_lock)
            {
                if (!ReferenceEquals(_active, active)) return;
                _active = null;
            }

            if (GamePaceEnforcer.AdvanceTargetTick > 0)
                GamePaceEnforcer.CompleteAdvance(forcePause, isUserPause);
            else if (!forcePause)
                tickManager.CurTimeSpeed = active.SavedSpeed;

            string tail = BuildEventReport(active.StartTick) + BuildBattleReport() + "\n\n" + BuildGameStatus(active.ObserveSections);
            string header = interrupted
                ? $"advance_tick 已中断（{FormatProgress(active, current, interrupted: true)}）: {interruptReason}。"
                : $"advance_tick 推进完成（{FormatProgress(active, current, interrupted: false)}）。";
            active.Tcs.TrySetResult(ToolResult.Success(header + tail));
        }

        /// <summary>格式化推进区间内发生的游戏事件（Letter/Message/Alert），随 advance_tick 返回</summary>
        private static string BuildEventReport(int sinceTick)
        {
            try
            {
                var text = Harmony.NotificationBus.DrainFormattedSince(sinceTick);
                return string.IsNullOrEmpty(text) ? "" : "\n\n## 期间事件\n" + text;
            }
            catch (Exception ex) { McpLog.Warn($"[AdvanceTick] 事件清单收集失败: {ex.GetType().Name}: {ex.Message}"); return ""; }
        }

        private static string BuildBattleReport()
        {
            try
            {
                _combatSub?.Dispose();
                _combatSub = null;
                var buffer = _combatLogs;
                _combatLogs = null;
                return buffer != null ? BattleLogCollector.BuildTextReport(buffer) : "";
            }
            catch (Exception ex) { McpLog.Warn($"[AdvanceTick] 收集战斗日志失败: {ex.Message}"); return ""; }
        }

        private static string BuildGameStatus(HashSet<string> observe)
        {
            var map = Find.CurrentMap;
            var sb = new StringBuilder();
            int curTick = Find.TickManager?.TicksGame ?? 0;

            if (map == null)
            {
                sb.AppendLine($"## 游戏状态 (Tick {curTick})");
                sb.AppendLine("当前无地图。");
                return sb.ToString();
            }

            string timeStr = GameTimeHelper.CurrentTime();
            string weather = GameContextProvider.BuildCompactWeather(map);
            string meta = string.IsNullOrEmpty(weather)
                ? $"{timeStr} | Tick {curTick}"
                : $"{timeStr} | Tick {curTick} | {weather}";
            sb.AppendLine($"## 游戏状态 ({meta})");

            var colonists = PawnsFinder.AllMaps_FreeColonistsSpawned;
            int idle = 0, sleeping = 0, downed = 0, drafted = 0;
            foreach (var c in colonists)
            {
                if (c.mindState.IsIdle) idle++;
                if (!c.Awake()) sleeping++;
                if (c.Downed) downed++;
                if (c.Drafted) drafted++;
            }

            var popFlags = new List<string>(4);
            if (idle > 0) popFlags.Add($"空闲{idle}");
            if (sleeping > 0) popFlags.Add($"睡眠{sleeping}");
            if (downed > 0) popFlags.Add($"倒地{downed}");
            if (drafted > 0) popFlags.Add($"征召{drafted}");
            string flagSuffix = popFlags.Count > 0 ? $"（{string.Join("，", popFlags)}）" : "";
            sb.AppendLine($"- 殖民者: {colonists.Count} 人{flagSuffix}");

            GameContextProvider.AppendEnemySummary(sb, map, omitWhenEmpty: true);

            if (observe.Count == 0)
                return sb.ToString().TrimEnd();

            if (observe.Contains("mood"))
            {
                try { MoodDiagnosticsHelper.AppendCompactMoodSection(sb, map, colonists); }
                catch (Exception ex) { McpLog.Warn($"[AdvanceTick] 附带 mood 状态失败: {ex.Message}"); }
            }

            if (observe.Contains("resources"))
            {
                try { GameContextProvider.AppendCompactResources(sb, map, colonists); }
                catch (Exception ex) { McpLog.Warn($"[AdvanceTick] 附带 resources 状态失败: {ex.Message}"); }
            }

            // raid 推演本身已包含有效财富与袭击点数拆解，同时指定 threat+raid 时不重复打印
            if (observe.Contains("threat") && !observe.Contains("raid"))
            {
                try { RaidThreatEstimator.AppendContextLines(sb, map); }
                catch (Exception ex) { McpLog.Warn($"[AdvanceTick] 附带 threat 状态失败: {ex.Message}"); }
            }

            if (observe.Contains("alerts"))
            {
                try { GameContextProvider.AppendCompactAlerts(sb); }
                catch (Exception ex) { McpLog.Warn($"[AdvanceTick] 附带 alerts 状态失败: {ex.Message}"); }
            }

            if (observe.Contains("construction"))
            {
                try { Tool_ListConstruction.AppendCompactSummary(sb, map); }
                catch (Exception ex) { McpLog.Warn($"[AdvanceTick] 附带 construction 状态失败: {ex.Message}"); }
            }

            if (observe.Contains("colonists"))
            {
                try { AppendCompactColonists(sb, colonists); }
                catch (Exception ex) { McpLog.Warn($"[AdvanceTick] 附带 colonists 状态失败: {ex.Message}"); }
            }

            if (observe.Contains("raid"))
            {
                try { RaidThreatEstimator.AppendDefenseRaidReport(sb, map); }
                catch (Exception ex) { McpLog.Warn($"[AdvanceTick] 附带 raid 状态失败: {ex.Message}"); }
            }

            return sb.ToString().TrimEnd();
        }

        private static void AppendCompactColonists(StringBuilder sb, IReadOnlyList<Pawn> colonists)
        {
            if (colonists.Count == 0) return;
            sb.AppendLine("- 殖民者明细:");
            foreach (var c in colonists.OrderBy(p => p.thingIDNumber))
            {
                string name = PlainTextHelper.Strip(c.Name?.ToStringShort ?? c.LabelShortCap);
                int hpPct = Mathf.RoundToInt((c.health?.summaryHealth?.SummaryHealthPercent ?? 1f) * 100f);
                float bleed = c.health?.hediffSet?.BleedRateTotal ?? 0f;
                string bleedStr = bleed > 0.05f ? $"/流血{bleed * 100f:0}%" : "";
                string moodStr = c.needs?.mood != null ? $" 心{Mathf.RoundToInt(c.needs.mood.CurLevelPercentage * 100f)}%" : "";
                string impairTag = PawnHealthHelper.BuildAdvanceTickImpairmentTag(c);
                var flags = new StringBuilder();
                if (c.Downed) flags.Append("[倒地]");
                if (c.Drafted) flags.Append("[征召]");
                if (c.MentalStateDef != null) flags.Append($"[{PlainTextHelper.Strip(c.MentalStateDef.LabelCap)}]");
                string job = c.CurJob != null ? PlainTextHelper.Strip(c.CurJob.GetReport(c)) : "空闲";
                sb.AppendLine($"  - {name}(ID:{c.thingIDNumber}) ({c.Position.x},{c.Position.z}) 血{hpPct}%{bleedStr}{moodStr}{impairTag}{flags} | {job}");
            }
        }


        public async Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            if (args == null) return ToolResult.Error("缺少参数");
            if (!args.Value.TryGetProperty("ticks", out var jTicks) || !jTicks.TryGetInt32(out var ticks))
                return ToolResult.Error("缺少必填参数: ticks");
            if (ticks <= 0) return ToolResult.Error("ticks 必须 > 0");
            if (ticks > 60000) return ToolResult.Error("ticks 过大，单次最多 60000 tick（24 游戏小时）");

            // 推进速度：默认第 4 档 Ultrafast；0.1/0.2/0.5 为本 Mod 的慢速倍率
            float speedVal = 4f;
            if (args.Value.TryGetProperty("speed", out var jSpeed) && jSpeed.ValueKind != JsonValueKind.Null)
            {
                // speed 传了就必须是数字：字符串等非法取值若被忽略，调用方会以为已经按指定的档位推进
                if (jSpeed.ValueKind != JsonValueKind.Number || !jSpeed.TryGetSingle(out speedVal))
                    return ToolResult.Error("speed 必须是数字: 0.1, 0.2, 0.5, 1, 2, 3, 4（默认 4 = Ultrafast）");
            }
            float slowMultiplier = 0f;
            foreach (var opt in McpModSettings.SlowSpeedOptions)
            {
                if (Math.Abs(speedVal - opt) < 0.001f)
                {
                    slowMultiplier = opt;
                    break;
                }
            }
            if (slowMultiplier == 0f && (speedVal < 1f || speedVal > 4f || speedVal != (int)speedVal))
                return ToolResult.Error("speed 可选值: 0.1, 0.2, 0.5, 1, 2, 3, 4（默认 4 = Ultrafast）");
            var advanceSpeed = slowMultiplier > 0f ? TimeSpeed.Normal : (TimeSpeed)(int)speedVal;

            var interruptLevel = EventLevel.Warning;
            if (args.Value.TryGetProperty("interrupt_level", out var jLevel) && jLevel.ValueKind != JsonValueKind.Null)
            {
                if (jLevel.ValueKind != JsonValueKind.String)
                    return ToolResult.Error("interrupt_level 必须是字符串: info, warning, critical（默认 warning）");
                switch (jLevel.GetString()?.Trim().ToLowerInvariant())
                {
                    case "info": interruptLevel = EventLevel.Info; break;
                    case "warning": interruptLevel = EventLevel.Warning; break;
                    case "critical": interruptLevel = EventLevel.Critical; break;
                    default:
                        return ToolResult.Error("interrupt_level 可选值: info, warning, critical（默认 warning）");
                }
            }

            var observeSections = new HashSet<string>(StringComparer.Ordinal);
            if (args.Value.TryGetProperty("observe", out var jObserve) && jObserve.ValueKind != JsonValueKind.Null)
            {
                if (jObserve.ValueKind != JsonValueKind.Array)
                    return ToolResult.Error($"observe 必须是字符串数组，可选值: {string.Join(", ", ValidObserveSections)}");
                foreach (var elem in jObserve.EnumerateArray())
                {
                    if (elem.ValueKind != JsonValueKind.String)
                        return ToolResult.Error($"observe 元素必须是字符串，可选值: {string.Join(", ", ValidObserveSections)}");
                    var key = (elem.GetString() ?? "").Trim().ToLowerInvariant();
                    if (!ValidObserveSections.Contains(key))
                        return ToolResult.Error($"observe 包含未知状态项 \"{key}\"，可选值: {string.Join(", ", ValidObserveSections)}");
                    observeSections.Add(key);
                }
            }

            bool autoScreenshot = IsAutoScreenshotEnabled;
            ScreenshotRequest? screenshotRequest = null;
            if (autoScreenshot)
            {
                screenshotRequest = ScreenshotRequest.ParseRange(args, out var rangeError, requireFullRange: true);
                if (screenshotRequest == null)
                    return ToolResult.Error(rangeError!);
            }

            if (LongEventHandler.ForcePause)
                return ToolResult.Error("游戏正在加载中，主线程暂时不可用，请稍后重试。");

            // 与 McpCommand.Completion 同理：推进在主线程回调里结算，不设 RunContinuationsAsynchronously
            // 的话 await 之后的代码会内联回游戏主线程执行
            var tcs = new TaskCompletionSource<ToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);

            string backlogEvents = "";
            await McpCommandQueue.DispatchAsync<object>(() =>
            {
                var tm = Find.TickManager;
                if (tm == null)
                {
                    tcs.TrySetResult(ToolResult.Error("TickManager 不可用"));
                    return null!;
                }

                if (tm.ForcePaused)
                {
                    var reasons = GameContextProvider.BuildForcePauseReasons();
                    tcs.TrySetResult(ToolResult.Error(
                        $"游戏当前被强制暂停{(reasons.Length > 0 ? $"（{reasons}）" : "")}，无法推进时间。请先处理对应窗口或事件。"));
                    return null!;
                }

                lock (_lock)
                {
                    if (_active != null)
                    {
                        tcs.TrySetResult(ToolResult.Error("已有正在进行中的 advance_tick，请等待其完成或先中断后再试。"));
                        return null!;
                    }
                }

                int target = tm.TicksGame + ticks;
                int startTick = tm.TicksGame;
                var savedSpeed = tm.CurTimeSpeed;

                // 推进开始之前积压的事件不属于本次推进。不清掉的话，ProcessPending 的第一帧就会把它们当成本次推进
                // 期间的事件，在第 0 tick 就打断推进；这个队列又只有本工具消费，直接丢掉就再没有机会报告给模型，
                // 所以取出来随本次结果带回。同一次调用还会复位高危标志，否则殖民者受击这类不入队的标志会留下同样的打断
                backlogEvents = Harmony.NotificationBus.DrainBacklog();

                var idleIds = new HashSet<int>();
                var fleeingIds = new HashSet<int>();
                var currentMap = Find.CurrentMap;
                if (currentMap != null)
                {
                    foreach (var p in currentMap.mapPawns.FreeColonistsSpawned)
                    {
                        if (p.mindState.IsIdle && !p.IsQuestLodger() && !p.Drafted)
                            idleIds.Add(p.thingIDNumber);
                        if (IsColonistFleeing(p))
                            fleeingIds.Add(p.thingIDNumber);
                    }
                }

                // 托管模式（暂停/慢速）、手动慢速或当前处于暂停时，统一走 Advance 受控通道
                if (tm.Paused || GamePaceEnforcer.CurrentIdleMode != AgentIdlePaceMode.Off || GamePaceEnforcer.ManualSlowSpeed > 0f || slowMultiplier > 0f)
                {
                    GamePaceEnforcer.StartAdvance(target, savedSpeed, advanceSpeed, slowMultiplier);
                }

                // 订阅战斗日志
                DisposeCombatSubscription();
                _combatLogs = new List<CombatSummary>();
                _combatSub = BattleLogCollector.Subscribe(s => _combatLogs?.Add(s));
                lock (_lock)
                {
                    _active = new PendingAdvance
                    {
                        TargetTick = target,
                        StartTick = startTick,
                        StartTimestamp = Stopwatch.GetTimestamp(),
                        Tcs = tcs,
                        SavedSpeed = savedSpeed,
                        InitialIdleIds = idleIds,
                        InitialFleeingIds = fleeingIds,
                        InterruptLevel = interruptLevel,
                        ObserveSections = observeSections,
                    };
                }
                tm.CurTimeSpeed = slowMultiplier > 0f ? TimeSpeed.Normal : advanceSpeed;
                return null!;
            });

            var result = await tcs.Task;
            if (!string.IsNullOrEmpty(backlogEvents))
                result.Text = $"## 推进开始前积压的事件（未打断本次推进）\n{backlogEvents}\n\n{result.Text}";

            if (!result.IsError
                && screenshotRequest != null
                && IsAutoScreenshotEnabled
                && Find.CurrentMap != null)
            {
                var shot = await Tool_TakeScreenshot.CaptureAsync(screenshotRequest).ConfigureAwait(false);
                if (!shot.IsError && shot.ImageData is { Length: > 0 })
                {
                    result.ImageData = shot.ImageData;
                    result.ImageMimeType = shot.ImageMimeType;
                    result.Text = $"{result.Text}\n\n## 截图\n{shot.Text}";
                }
                else
                {
                    McpLog.Warn($"[AdvanceTick] 结算自动截图失败: {shot.Text}");
                    result.Text = $"{result.Text}\n\n## 截图\n自动截图失败：{shot.Text}";
                }
            }

            return result;
        }
        public (int minX, int minZ, int maxX, int maxZ)? GetTargetRange(JsonElement? args) => null;
    }
}
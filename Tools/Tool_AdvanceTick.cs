using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using UnityEngine;
using RimWorld;
using RimWorldMCP.Harmony;
using Verse;

namespace RimWorldMCP.Tools
{
    public class Tool_AdvanceTick : ITool, INoMapRequired
    {
        public string Name => "advance_tick";
        public string Description => "受控推进游戏时间（冻结模式下的唯一时间前进方式）。ticks 为推进量（2500=1小时，上限 60000）；speed 为推进速度（0.5/1/2/3/4，默认 4=Ultrafast）。stop_on 为事件停止阈值（info=默认，任何事件即停止；warning/critical 可放宽以减少中断）。推进中殖民者受击/逃跑/集体空闲也会停止。返回携带状态摘要、期间事件清单与战斗报告。完成后自动恢复冻结。";
        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                ticks = new { type = "integer", description = "要运行的 tick 数（0~60000）。2500 tick = 1 游戏小时。推荐 0.5~4 小时，和平时期用 2~4 小时大步推进。" },
                speed = new { type = "number", description = "推进速度（可选，默认 4=Ultrafast）。1/2/3/4 = 对应倍速；0.5 = 半速（1 倍速与暂停交替，适合观察战斗细节）" },
                stop_on = new { type = "string", description = "事件停止阈值（可选，默认 info）。info=任何事件停止；warning=警告级及以上；critical=仅袭击/死亡等重大事件", @enum = new[] { "info", "warning", "critical" } }
            },
            required = new[] { "ticks" }
        });

        // pending: targetTick → (TCS, savedSpeed, initialIdleIds)
        private static readonly Dictionary<int, (TaskCompletionSource<ToolResult> tcs, TimeSpeed savedSpeed, HashSet<int> initialIdleIds, int startTick)> _pending = new();
        private static readonly object _lock = new();

        /// <summary>当前 advance 的订阅句柄 + 战斗日志缓冲</summary>
        private static List<CombatSummary>? _combatLogs;
        private static IDisposable? _combatSub;

        /// <summary>本次推进的事件停止阈值（ExecuteAsync 设置，ProcessPending 每帧读取）</summary>
        private static volatile Harmony.EventLevel _stopThreshold = Harmony.EventLevel.Info;

        /// <summary>是否有等待中的 tick advance（AutoPauseGuard 据此跳过自动暂停）</summary>
        public static bool IsActive
        {
            get { lock (_lock) return _pending.Count > 0; }
        }

        /// <summary>取消所有等待中的 advance_tick（中断按钮 / 玩家手动暂停触发）</summary>
        public static void CancelAll()
        {
            List<(TaskCompletionSource<ToolResult> tcs, TimeSpeed savedSpeed, HashSet<int> idleIds, int startTick)> cancelled;
            lock (_lock)
            {
                cancelled = new List<(TaskCompletionSource<ToolResult> tcs, TimeSpeed savedSpeed, HashSet<int> idleIds, int startTick)>(_pending.Values);
                _pending.Clear();
            }
            // Advance 模式下：恢复暂停
            if (GamePaceEnforcer.AdvanceTargetTick > 0)
            {
                GamePaceEnforcer.CompleteAdvance();
            }
            else
            {
                var tm = Find.TickManager;
                var restoreSpeed = cancelled.Count > 0 ? cancelled[0].savedSpeed : TimeSpeed.Superfast;
                if (tm != null) tm.CurTimeSpeed = restoreSpeed;
            }
            foreach (var (tcs, _, _, _) in cancelled)
                tcs.TrySetResult(ToolResult.Success("advance_tick 已被中断，已恢复原速度。"));
        }

        /// <summary>每帧主线程调用</summary>
        public static void ProcessPending()
        {
            var tickManager = Find.TickManager;
            if (tickManager == null) return;
            int current = tickManager.TicksGame;

            List<(int target, TaskCompletionSource<ToolResult> tcs, TimeSpeed savedSpeed, HashSet<int> idleIds, int startTick)>? completed = null;
            bool interrupted = false;
            string interruptReason = "";
            TimeSpeed? savedSpeed = null;

            bool highDanger = NotificationBus.HighDangerPending;
            if (highDanger) NotificationBus.HighDangerPending = false;
            // 推进期间出现警告级及以上事件即停止（事件明细随返回带出，由 AI 评估处理）
            bool eventStop = highDanger || NotificationBus.PeekMaxLevel() >= _stopThreshold;

            // 殖民者受到攻击（Hook_Combat PostApplyDamage 置 HighDangerPending，已被 highDanger 覆盖）
            // 或殖民者进入逃跑/恐慌状态 → 停止推进
            bool colonistsFleeing = false;
            if (!eventStop && !tickManager.Paused)
            {
                var map = Find.CurrentMap;
                if (map != null && map.IsPlayerHome)
                {
                    colonistsFleeing = map.mapPawns.FreeColonistsSpawned.Any(p =>
                        p.CurJobDef == JobDefOf.Flee ||
                        p.CurJobDef == JobDefOf.FleeAndCower ||
                        p.CurJobDef == JobDefOf.FleeAndCowerShort);
                }
            }

            bool colonistsIdle = false;
            if (!highDanger && !eventStop && !colonistsFleeing && !tickManager.Paused)
            {
                var map = Find.CurrentMap;
                if (map != null && map.IsPlayerHome)
                {
                    var seenIds = new HashSet<int>();
                    foreach (var kv in _pending)
                        seenIds.UnionWith(kv.Value.initialIdleIds);
                    colonistsIdle = map.mapPawns.FreeColonistsSpawned
                        .Any(p => p.mindState.IsIdle && !p.IsQuestLodger() && !p.Drafted
                            && !seenIds.Contains(p.thingIDNumber));
                }
            }

            if (GamePaceEnforcer.IsAdvanceComplete(current))
            {
                lock (_lock)
                {
                    if (_pending.Count > 0)
                    {
                        completed = _pending.Select(kv => (kv.Key, kv.Value.tcs, kv.Value.savedSpeed, kv.Value.initialIdleIds, kv.Value.startTick)).ToList();
                        if (completed.Count > 0) savedSpeed = completed[0].savedSpeed;
                        _pending.Clear();
                    }
                }
                if (completed != null)
                {
                    GamePaceEnforcer.CompleteAdvance();
                    foreach (var (_, tcs, _, _, _) in completed)
                        tcs.TrySetResult(ToolResult.Success(BuildGameStatus() + "\n\nadvance_tick 推进完成。" + BuildBattleReport() + BuildEventReport(completed[0].startTick)));
                }
                return;
            }

            lock (_lock)
            {
                if (_pending.Count == 0) return;

                if (tickManager.Paused)
                {
                    interrupted = true;
                    interruptReason = "玩家手动暂停";
                    completed = _pending.Select(kv => (kv.Key, kv.Value.tcs, kv.Value.savedSpeed, kv.Value.initialIdleIds, kv.Value.startTick)).ToList();
                    if (completed.Count > 0) savedSpeed = completed[0].savedSpeed;
                    _pending.Clear();
                }
                else if (eventStop || colonistsFleeing || colonistsIdle)
                {
                    interrupted = true;
                    interruptReason = eventStop ? "事件触发（警告级及以上）"
                        : colonistsFleeing ? "殖民者逃跑/恐慌"
                        : "殖民者出现空闲";
                    completed = _pending.Select(kv => (kv.Key, kv.Value.tcs, kv.Value.savedSpeed, kv.Value.initialIdleIds, kv.Value.startTick)).ToList();
                    if (completed.Count > 0) savedSpeed = completed[0].savedSpeed;
                    _pending.Clear();
                }
                else
                {
                    var reached = new List<(int target, TaskCompletionSource<ToolResult> tcs, TimeSpeed savedSpeed, HashSet<int> idleIds, int startTick)>();
                    foreach (var kv in _pending)
                        if (current >= kv.Key)
                            reached.Add((kv.Key, kv.Value.tcs, kv.Value.savedSpeed, kv.Value.initialIdleIds, kv.Value.startTick));
                    foreach (var r in reached) _pending.Remove(r.target);
                    if (reached.Count > 0)
                    {
                        completed = reached;
                        savedSpeed = reached[0].savedSpeed;
                    }
                }
            }

            if (completed == null) return;

            if (interrupted)
            {
                if (GamePaceEnforcer.AdvanceTargetTick > 0)
                    GamePaceEnforcer.CompleteAdvance();
                else if (savedSpeed.HasValue)
                {
                    var tm = Find.TickManager;
                    if (tm != null) tm.CurTimeSpeed = savedSpeed.Value;
                }
                foreach (var (_, tcs, _, _, _) in completed)
                    tcs.TrySetResult(ToolResult.Success($"advance_tick 已中断: {interruptReason}。\n\n{BuildGameStatus()}" + BuildBattleReport() + BuildEventReport(completed[0].startTick)));
            }
            else
            {
                if (GamePaceEnforcer.AdvanceTargetTick > 0)
                    GamePaceEnforcer.CompleteAdvance();
                else if (savedSpeed.HasValue)
                {
                    var tm = Find.TickManager;
                    if (tm != null) tm.CurTimeSpeed = savedSpeed.Value;
                }
                foreach (var (_, tcs, _, _, _) in completed)
                    tcs.TrySetResult(ToolResult.Success(BuildGameStatus() + "\n\nadvance_tick 推进完成。" + BuildBattleReport() + BuildEventReport(completed[0].startTick)));
            }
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

        private static string BuildGameStatus()
        {
            var map = Find.CurrentMap;
            var sb = new StringBuilder();
            sb.AppendLine($"## 游戏状态 (Tick {Find.TickManager?.TicksGame ?? 0})");

            if (map == null) { sb.AppendLine("当前无地图。"); return sb.ToString(); }

            var colonists = PawnsFinder.AllMaps_FreeColonistsSpawned;
            sb.AppendLine($"- 殖民者: {colonists.Count} 人");

            int enemies = map.mapPawns.AllPawnsSpawned.Count(p => p.HostileTo(Faction.OfPlayer) && !p.Fogged());
            if (enemies > 0) sb.AppendLine($"- 敌人: {enemies}");

            int idle = 0, sleeping = 0;
            foreach (var c in colonists)
            {
                if (c.mindState.IsIdle) idle++;
                if (!c.Awake()) sleeping++;
            }
            if (idle > 0) sb.AppendLine($"- 空闲: {idle} 人");
            if (sleeping > 0) sb.AppendLine($"- 睡眠: {sleeping} 人");

            return sb.ToString();
        }

        // ============== 低速检测 ==============

        private const double LowSpeedThresholdSec = 30.0;

        /// <summary>每帧检测：运行中但低于 3 倍速持续超阈值则标记通知</summary>

        private static bool EnemyOnMap()
        {
            var map = Find.CurrentMap;
            return map != null && map.mapPawns.AllPawnsSpawned.Any(p => p.HostileTo(Faction.OfPlayer) && !p.Fogged() && !p.Dead);
        }


        public async Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            if (args == null) return ToolResult.Error("缺少参数");
            if (!args.Value.TryGetProperty("ticks", out var jTicks) || !jTicks.TryGetInt32(out var ticks))
                return ToolResult.Error("缺少必填参数: ticks");
            if (ticks <= 0) return ToolResult.Error("ticks 必须 > 0");
            if (ticks > 60000) return ToolResult.Error("ticks 过大，单次最多 60000 tick（24 游戏小时）");

            // 推进期间事件停止阈值：默认仅 Critical（袭击/死亡/重大威胁），可选 Warning 收紧
            string stopOn = "info";
            if (args.Value.TryGetProperty("stop_on", out var jStop) && jStop.ValueKind == JsonValueKind.String)
            {
                stopOn = jStop.GetString()?.ToLowerInvariant() ?? "critical";
                if (stopOn != "info" && stopOn != "warning" && stopOn != "critical")
                    return ToolResult.Error("stop_on 可选值: info（默认，任何事件停止）, warning（警告级及以上）, critical（仅重大事件）");
            }
            _stopThreshold = stopOn == "critical" ? Harmony.EventLevel.Critical
                : stopOn == "warning" ? Harmony.EventLevel.Warning
                : Harmony.EventLevel.Info;

            // 推进速度：默认 Ultrafast（配合解除速度上限的 mod）；0.5 = 半速交替（观察用）
            float speedVal = 4f;
            if (args.Value.TryGetProperty("speed", out var jSpeed) && jSpeed.ValueKind == JsonValueKind.Number)
                speedVal = (float)jSpeed.GetDouble();
            bool halfSpeed = speedVal == 0.5f;
            if (!halfSpeed && (speedVal < 1f || speedVal > 4f || speedVal != (int)speedVal))
                return ToolResult.Error("speed 可选值: 0.5, 1, 2, 3, 4（默认 4 = Ultrafast）");
            var advanceSpeed = halfSpeed ? TimeSpeed.Normal : (TimeSpeed)(int)speedVal;

            if (LongEventHandler.ForcePause)
                return ToolResult.Error("游戏正在加载中，主线程暂时不可用，请稍后重试。");

            var tcs = new TaskCompletionSource<ToolResult>();

            await McpCommandQueue.DispatchAsync<object>(() =>
            {
                var tm = Find.TickManager;
                if (tm == null)
                {
                    tcs.TrySetResult(ToolResult.Error("TickManager 不可用"));
                    return null!;
                }

                int target = tm.TicksGame + ticks;
                int startTick = tm.TicksGame;
                var savedSpeed = tm.CurTimeSpeed;

                var idleIds = new HashSet<int>();
                var currentMap = Find.CurrentMap;
                if (currentMap != null)
                {
                    foreach (var p in currentMap.mapPawns.FreeColonistsSpawned)
                        if (p.mindState.IsIdle && !p.IsQuestLodger() && !p.Drafted)
                            idleIds.Add(p.thingIDNumber);
                }

                // Plan/Act 强制暂停模式 → 走 Advance 受控通道
                // 如果游戏被暂停（Plan/Act 模式），走 Advance 受控通道
                if (tm.Paused)
                {
                    GamePaceEnforcer.StartAdvance(target, savedSpeed, advanceSpeed, halfSpeed);
                    tm.TogglePaused();
                }

                // 订阅战斗日志
                _combatLogs = new List<CombatSummary>();
                _combatSub = BattleLogCollector.Subscribe(s => _combatLogs?.Add(s));
                lock (_lock) { _pending[target] = (tcs, savedSpeed, idleIds, startTick); }
                tm.CurTimeSpeed = halfSpeed ? TimeSpeed.Normal : advanceSpeed;
                return null!;
            });

            return await tcs.Task;
        }
        public (int minX, int minZ, int maxX, int maxZ)? GetTargetRange(JsonElement? args) => null;
    }
}
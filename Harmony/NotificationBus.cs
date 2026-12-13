using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using RimWorldMCP.Constants;
using RimWorldMCP.Helpers;
using Verse;

namespace RimWorldMCP.Harmony
{
    /// <summary>事件路由目标</summary>
    public enum EventRoute { Overseer, Economy, Combat, Medic, All, None }

    /// <summary>统一事件模型（原 AgentRuntime.ColonyEvent，内联至此）</summary>
    public class ColonyEvent
    {
        public string Category { get; set; } = "";
        public string Severity { get; set; } = "";
        public string Summary { get; set; } = "";
        public object? Payload { get; set; }
        public int Tick { get; set; }
    }

    /// <summary>自有警报数据（拷贝，不持游戏对象引用）</summary>
    public class AlertInfo
    {
        public string Key { get; set; } = string.Empty;       // 类型名，如 "Alert_NeedDoctor"
        public string Label { get; set; } = string.Empty;
        public int Priority { get; set; }
        public string?[] Culprits { get; set; } = System.Array.Empty<string?>();
    }

    /// <summary>事件等级 — 决定暂停/注入/忽略</summary>
    public enum EventLevel
    {
        Silent = 0,   // 不推送也不注入
        Info = 1,     // 注入工具结果
        Warning = 2,  // 注入工具结果（稍优先）
        Critical = 3  // 暂停游戏
    }

    public static class NotificationBus
    {
        // 待推送通知队列
        public static readonly ConcurrentQueue<Notification> Pending = new();

        // 自有警报镜像：类型名 → 拷贝的警报数据（不持游戏对象引用）
        private static readonly Dictionary<string, AlertInfo> ActiveAlerts = new();

        // Letter 去重（容量上限 5000）
        private const int MaxNotifiedLetters = 5000;
        private static readonly HashSet<int> NotifiedLetters = new();

        // Message 去重（容量上限 2000）
        private const int MaxNotifiedMessages = 2000;
        private static readonly HashSet<string> NotifiedMessages = new();

        /// <summary>事件通知标记 — 高危事件或我方受伤置真 (L3 Critical)</summary>
        public static volatile bool HighDangerPending;

        /// <summary>单调递增的高危事件序号，供慢速待机判断是否有「新增」Critical 事件，避免玩家手动解除暂停后被同一条未消费事件反复重锁</summary>
        private static int _criticalSeq;
        public static int CriticalSeq => Volatile.Read(ref _criticalSeq);

        /// <summary>无队列通知的高危触发原因（如 Hook_Combat 伤害），供 advance_tick 中断原因行展示</summary>
        public static volatile string? LastHighDangerReason;

        /// <summary>统一触发高危信号并递增序号</summary>
        public static void MarkHighDanger(string? reason = null)
        {
            if (!string.IsNullOrEmpty(reason))
                LastHighDangerReason = reason;
            HighDangerPending = true;
            Interlocked.Increment(ref _criticalSeq);
        }

        /// <summary>原版 AlertPriority 为 High/Critical，但属于心情波动期高频抖动警报，降级为 Info（不打断默认 warning 阈值推进与慢速待机，仍随期间事件返回）</summary>
        private static readonly HashSet<string> InfoDowngradedAlerts = new(StringComparer.Ordinal)
        {
            "Alert_MinorBreakRisk",
            "Alert_MajorOrExtremeBreakRisk",
        };

        /// <summary>原版 AlertPriority 为 Critical，但属于非即时致命状态的警报，降级为 Warning 避免慢速待机反复强停</summary>
        private static readonly HashSet<string> DowngradedCriticalAlerts = new(StringComparer.Ordinal)
        {
            "Alert_DisallowedBuildingInsideMonument",
            "Alert_ImmobileCaravan",
        };

        // ========== 供 Patch 调用 ==========

        public static void Enqueue(Notification n)
        {
            Pending.Enqueue(n);
            McpLog.Info($"[notify] + {n.Type} danger={n.DangerLabel} pri={n.Priority} label={n.Label}");
            var level = GetEventLevel(n);
            if (level == EventLevel.Critical)
                MarkHighDanger();

            var evt = new ColonyEvent
            {
                Category = MapCategory(n.Type, n.DangerLabel),
                Severity = level switch
                {
                    EventLevel.Critical => "Critical",
                    EventLevel.Warning => "Warning",
                    EventLevel.Silent => "Silent",
                    _ => "Info"
                },
                // 信件正文与名字带富文本标记，推送前去掉，与工具结果的口径一致
                Summary = PlainTextHelper.Strip(n.Type switch
                {
                    NotificationType.Letter => !string.IsNullOrEmpty(n.Text) && n.Text != n.Label
                        ? $"{n.DangerLabel} | {n.Label}{FormatLocationSuffix(n.Location)} — {n.Text}"
                        : $"{n.DangerLabel} | {n.Label}{FormatLocationSuffix(n.Location)}",
                    NotificationType.Message => $"{n.DangerLabel} | {n.Text}{FormatLocationSuffix(n.Location)}",
                    NotificationType.AlertStart => n.Culprits is { Count: > 0 }
                        ? $"[{n.PriorityLabel}] {n.Label} ({string.Join("、", n.Culprits.Take(3))})"
                        : $"[{n.PriorityLabel}] {n.Label}",
                    NotificationType.AlertEnd => $"解除: {n.Label}",
                    _ => n.Label ?? n.Text ?? ""
                }),
                Tick = n.Tick
            };

            try
            {
                var sseJson = System.Text.Json.JsonSerializer.Serialize(new
                {
                    type = "event",
                    evt.Category,
                    evt.Severity,
                    evt.Summary,
                    evt.Tick,
                    level = (int)level,
                    letterId = n.Id > 0 ? n.Id : (int?)null
                });
                var host = McpServiceManager.Host;
                if (host != null)
                {
                    host.SendEvent(McpChannels.GameNotification, sseJson);
                    McpLog.Info($"[NotificationBus] SSE 已推送: type={n.Type} level={level}");
                }
                else
                {
                    McpLog.Warn($"[NotificationBus] SSE 推送跳过: McpServiceManager.Host 为 null (MCP服务未启动)");
                }
            }
            catch (Exception ex) { McpLog.Warn($"[NotificationBus] SSE 推送失败: {ex.Message}"); }
        }

        /// <summary>事件等级判定 — 统一入口</summary>
        public static EventLevel GetEventLevel(Notification n) =>
            n.IsSilent ? EventLevel.Silent : GetEventLevel(n.Type, n.DangerLabel, n.Priority, n.AlertKey);

        /// <summary>事件等级判定 — 按类型、危险标签、警报优先级与警报键分级</summary>
        public static EventLevel GetEventLevel(NotificationType type, string dangerLabel, int priority = 0, string? alertKey = null)
        {
            switch (type)
            {
                case NotificationType.Letter:
                    return dangerLabel switch
                    {
                        "重大威胁" or "小型威胁" or "死亡" or "首领战" or "不利事件" => EventLevel.Critical,
                        "仪式失败" => EventLevel.Warning,
                        "角色选择" or "游戏结束" or "汇总信件" => EventLevel.Silent,
                        _ => EventLevel.Info  // 有利事件, 事件, 访客/加入, 成长, 任务, 仪式成功
                    };
                case NotificationType.Message:
                    if (!string.IsNullOrEmpty(alertKey))
                    {
                        if (InfoDowngradedAlerts.Contains(alertKey))
                            return EventLevel.Info;
                        if (DowngradedCriticalAlerts.Contains(alertKey))
                            return EventLevel.Warning;
                    }
                    return dangerLabel switch
                    {
                        "重大威胁" or "小型威胁" or "死亡" or "伤病" or "不利事件" or "游戏减速" or "被困-紧急" or "被困" => EventLevel.Critical,
                        "操作无效" or "静默" => EventLevel.Silent,
                        _ => EventLevel.Info  // 事件, 有利事件, 完成, 已解除, 提醒, 提示
                    };
                case NotificationType.AlertStart:
                    if (!string.IsNullOrEmpty(alertKey))
                    {
                        if (InfoDowngradedAlerts.Contains(alertKey))
                            return EventLevel.Info;
                        if (priority == 2 && DowngradedCriticalAlerts.Contains(alertKey))
                            return EventLevel.Warning;
                    }
                    return priority switch
                    {
                        2 => EventLevel.Critical,   // RimWorld AlertPriority.Critical
                        1 => EventLevel.Warning,    // AlertPriority.High
                        _ => EventLevel.Info        // Medium 等不打断
                    };
                case NotificationType.AlertEnd:
                    return EventLevel.Info;
                default:
                    return EventLevel.Info;
            }
        }

        /// <summary>是否高危事件 (L3 Critical)，保持向后兼容</summary>
        internal static bool IsHighDanger(NotificationType type, string dangerLabel, int alertPriority)
        {
            return GetEventLevel(type, dangerLabel, alertPriority) == EventLevel.Critical;
        }

        private static int _lastSpeedSlowdownTick;
        private const int SpeedSlowdownThrottleTicks = 600; // 10 秒内不重复

        /// <summary>游戏速度被强制降低时调用（供 Harmony Patch 使用），10 秒限流。</summary>
        public static void NotifySpeedSlowdown(string reason)
        {
            var tick = Find.TickManager?.TicksGame ?? 0;
            if (tick - _lastSpeedSlowdownTick < SpeedSlowdownThrottleTicks) return;
            _lastSpeedSlowdownTick = tick;

            Pending.Enqueue(new Notification
            {
                Type = NotificationType.Message,
                DangerLabel = "游戏减速",
                Text = reason,
                Tick = tick
            });
            MarkHighDanger();
        }

        public static bool IsLetterNotified(int letterId) => NotifiedLetters.Contains(letterId);

        public static void MarkLetterNotified(int letterId)
        {
            if (NotifiedLetters.Count >= MaxNotifiedLetters)
                NotifiedLetters.Clear();
            NotifiedLetters.Add(letterId);
        }

        public static bool IsMessageNotified(string loadId) => NotifiedMessages.Contains(loadId);

        public static void MarkMessageNotified(string loadId)
        {
            if (NotifiedMessages.Count >= MaxNotifiedMessages)
                NotifiedMessages.Clear();
            NotifiedMessages.Add(loadId);
        }

        /// <summary>警报变为活跃：存入镜像（不持 Alert 引用）。</summary>
        public static void OnAlertStarted(string key, string label, int priority, string?[] culprits)
        {
            ActiveAlerts[key] = new AlertInfo { Key = key, Label = label, Priority = priority, Culprits = culprits };
            McpLog.Info($"[notify] alert+ pri={priority} key={key} label={label}");
        }

        /// <summary>警报解除：从镜像移除。</summary>
        public static void OnAlertEnded(string key)
        {
            ActiveAlerts.Remove(key);
            McpLog.Info($"[notify] alert- key={key}");
        }

        /// <summary>获取上次解禁警报的标签。</summary>
        public static string? GetAlertLabel(string key)
        {
            return ActiveAlerts.TryGetValue(key, out var info) ? info.Label : null;
        }

        // ========== 供 Tick / Tool 调用 ==========

        /// <summary>窥视待处理事件的最高等级（不消费）。advance_tick 推进期间的停止判定用。</summary>
        public static EventLevel PeekMaxLevel()
        {
            var max = EventLevel.Silent;
            foreach (var n in Pending)
            {
                var l = GetEventLevel(n);
                if (l > max) max = l;
            }
            return max;
        }

        /// <summary>从 LookTargets 提取去重后的可见地图坐标摘要，例如 "(12,45)" 或 "(12,45)、(14,47) 等 5 处"。</summary>
        public static string? FormatLookTargets(LookTargets? lookTargets, int maxCoords = 3)
        {
            var targets = lookTargets?.targets;
            if (targets == null || targets.Count == 0) return null;

            var coords = new List<(int x, int z)>();
            var seen = new HashSet<(int x, int z)>();
            foreach (var t in targets)
            {
                if (!t.IsValid || !t.IsMapTarget) continue;
                var cell = t.Cell;
                if (!cell.IsValid) continue;
                var map = t.Map;
                if (map != null && (!cell.InBounds(map) || cell.Fogged(map))) continue;
                var pt = (cell.x, cell.z);
                if (seen.Add(pt))
                    coords.Add(pt);
            }
            if (coords.Count == 0) return null;

            var shown = coords.Take(maxCoords).Select(p => $"({p.x},{p.z})");
            return coords.Count > maxCoords
                ? $"{string.Join("、", shown)} 等 {coords.Count} 处"
                : string.Join("、", shown);
        }

        private static string FormatLocationSuffix(string? location) =>
            string.IsNullOrEmpty(location) ? "" : $" @ {location}";

        /// <summary>窥视前几条达到指定等级的事件的一行摘要（不消费），用于中断原因行让 AI 不截断也能看到发生了什么</summary>
        public static string PeekBriefSummary(int max = 3, EventLevel minLevel = EventLevel.Silent)
        {
            var parts = new List<string>();
            foreach (var n in Pending)
            {
                if (parts.Count >= max) break;
                if (GetEventLevel(n) < minLevel) continue;
                var label = n.Type switch
                {
                    NotificationType.Letter => $"[{n.DangerLabel}] {n.Label}{FormatLocationSuffix(n.Location)}",
                    NotificationType.Message => $"[{n.DangerLabel}] {n.Text ?? n.Label}{FormatLocationSuffix(n.Location)}",
                    NotificationType.AlertStart => $"⚠ {n.Label}",
                    NotificationType.AlertEnd => $"✓ {n.Label}已解除",
                    _ => n.Label
                };
                parts.Add(label);
            }
            return parts.Count > 0 ? string.Join("; ", parts) : "";
        }

        /// <summary>
        /// 取走推进开始之前积压的事件并返回它们的文字，同时复位「已有高危事件」标志。
        /// 两件事必须在同一个动作里做：标志在 Critical 级事件入队、殖民者受击、强制减速三处置真，
        /// 只清队列不复位的话，推进的第一帧仍会读到残留的标志而被打断，此时队列已空，原因行也写不出是什么事件。
        /// </summary>
        public static string DrainBacklog()
        {
            HighDangerPending = false;
            LastHighDangerReason = null;
            return DrainFormattedSince(0);
        }

        /// <summary>取走全部事件并格式化 sinceTick 之后的部分（advance_tick 返回附带）；更早滞留的一并丢弃。</summary>
        public static string DrainFormattedSince(int sinceTick, int maxLines = 12)
        {
            var sb = new System.Text.StringBuilder();
            int shown = 0, dropped = 0;
            while (Pending.TryDequeue(out var n))
            {
                if (n.Tick < sinceTick) continue;
                if (shown >= maxLines) { dropped++; continue; }
                shown++;
                AppendNotification(sb, n);
            }
            if (dropped > 0) sb.AppendLine($"…（另有 {dropped} 条事件未列出）");
            return sb.ToString().TrimEnd();
        }

        private static void AppendNotification(System.Text.StringBuilder sb, Notification n)
        {
            switch (n.Type)
            {
                case NotificationType.Letter:
                    sb.AppendLine($"[{n.DangerLabel}] {n.Label}{FormatLocationSuffix(n.Location)}");
                    if (!string.IsNullOrEmpty(n.Text)) sb.AppendLine(n.Text);
                    break;
                case NotificationType.Message:
                    sb.AppendLine($"[{n.DangerLabel}] {n.Text}{FormatLocationSuffix(n.Location)}");
                    break;
                case NotificationType.AlertStart:
                    sb.Append($"! [{n.PriorityLabel}] {n.Label}");
                    if (n.Culprits != null && n.Culprits.Count > 0) sb.Append($": {string.Join(", ", n.Culprits.Take(5))}");
                    sb.AppendLine();
                    break;
                case NotificationType.AlertEnd:
                    sb.AppendLine($"   [{n.Label} 已解除]");
                    break;
            }
        }

        /// <summary>取走所有待推送通知。</summary>
        public static List<Notification> Drain()
        {
            var list = new List<Notification>();
            while (Pending.TryDequeue(out var n))
                list.Add(n);
            if (list.Count > 0)
                McpLog.Info($"[notify] drain {list.Count}件, 队列剩余 {Pending.Count}");
            return list;
        }

        /// <summary>获取当前活跃警报的只读快照（返回副本，不持游戏引用）。</summary>
        public static IReadOnlyList<AlertInfo> GetActiveAlerts()
        {
            return ActiveAlerts.Values.ToList();
        }

        /// <summary>取走待推送通知并格式化。</summary>

        private static string MapCategory(NotificationType type, string dangerLabel)
        {
            return dangerLabel switch
            {
                "重大威胁" or "小型威胁" or "首领战" => "Combat",
                "死亡" => "Combat",
                "伤病" => "Health",
                "食物" => "Food",
                "被困" or "被困-紧急" => "Survival",
                "有利事件" or "事件" or "访客/加入" or "成长" => "Economy",
                "研究" => "Research",
                "建造" or "制作" or "蓝图" => "Construction",
                "仪式失败" or "仪式成功" => "Mood",
                _ => "Economy"
            };
        }

        /// <summary>清空所有状态（新游戏开始时调用）。</summary>
        public static void Reset()
        {
            var pendingCount = Pending.Count;
            var alertCount = ActiveAlerts.Count;
            var letterCount = NotifiedLetters.Count;
            var msgCount = NotifiedMessages.Count;
            NotifiedLetters.Clear();
            NotifiedMessages.Clear();
            ActiveAlerts.Clear();
            Hook_Combat.ResetCooldowns();
            _lastSpeedSlowdownTick = 0;
            HighDangerPending = false;
            LastHighDangerReason = null;
            GamePaceEnforcer.SyncCriticalSeq();
            while (Pending.TryDequeue(out _)) { }
            McpLog.Info($"[notify] reset — 清空 pending={pendingCount} alerts={alertCount} letters={letterCount} msgs={msgCount}");
        }
    }
}

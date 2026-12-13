using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using RimWorldMCP;
using RimWorldMCP.Tools;
using Verse;

namespace RimWorldMCP.Harmony
{
    [StaticConstructorOnStartup]
    public static class Hook_Notification
    {
        static Hook_Notification()
        {
            var harmony = new HarmonyLib.Harmony("com.rimworldmcp.notification");
            harmony.PatchAll(typeof(Hook_Notification).Assembly);
            McpLog.Info("Harmony notification patches installed.");
        }

        // ========== Letter 拦截 ==========

        [HarmonyPatch(typeof(LetterStack), nameof(LetterStack.ReceiveLetter),
            typeof(Letter), typeof(string), typeof(int), typeof(bool))]
        public static class Patch_LetterStack_ReceiveLetter
        {
            static void Prefix(Letter let)
            {
                if (let == null) return;
                if (NotificationBus.IsLetterNotified(let.ID)) return;
                NotificationBus.MarkLetterNotified(let.ID);

                string label = let.Label.Resolve();
                string? text = null;
                if (let is ChoiceLetter cl)
                {
                    text = cl.Text.Resolve();
                    if (text.Length > 500) text = text.Substring(0, 497) + "...";
                }

                NotificationBus.Enqueue(new Notification
                {
                    Type = NotificationType.Letter,
                    Label = label,
                    Text = text,
                    DangerLabel = ClassifyLetter(let.def),
                    Tick = Find.TickManager?.TicksGame ?? 0,
                    Id = let.ID,
                    Location = NotificationBus.FormatLookTargets(let.lookTargets)
                });
            }
        }

        // ========== Message 拦截 ==========

        /// <summary>Alert_Critical.AlertActiveUpdate 期间记录当前警报类型名，用于识别原版派生的 MessageCriticalAlert</summary>
        private static string? _activeCriticalAlertKey;

        [HarmonyPatch(typeof(Alert_Critical), nameof(Alert_Critical.AlertActiveUpdate))]
        public static class Patch_AlertCritical_AlertActiveUpdate
        {
            static void Prefix(Alert_Critical __instance)
            {
                _activeCriticalAlertKey = __instance?.GetType().Name;
            }

            static Exception? Finalizer(Exception? __exception)
            {
                _activeCriticalAlertKey = null;
                return __exception;
            }
        }

        [HarmonyPatch(typeof(Messages), nameof(Messages.Message),
            typeof(Message), typeof(bool))]
        public static class Patch_Messages_Message
        {
            static void Prefix(Message msg)
            {
                try
                {
                    if (msg == null || string.IsNullOrEmpty(msg.text)) return;
                    // 忽略本 Mod 截帧产生的临时 png 保存提示，避免混入事件流与下次推进积压
                    if (msg.def == MessageTypeDefOf.TaskCompletion
                        && msg.text.IndexOf("mcp_", StringComparison.OrdinalIgnoreCase) >= 0
                        && msg.text.IndexOf(".png", StringComparison.OrdinalIgnoreCase) >= 0)
                        return;

                    string id;
                    var loadRef = msg as ILoadReferenceable;
                    if (loadRef != null)
                        id = loadRef.GetUniqueLoadID();
                    else
                        id = $"{msg.def?.defName ?? "message"}:{msg.text.GetHashCode()}";
                    if (string.IsNullOrEmpty(id)) id = $"{msg.def?.defName ?? "message"}:{msg.text.GetHashCode()}";
                    if (NotificationBus.IsMessageNotified(id)) return;
                    NotificationBus.MarkMessageNotified(id);

                    string text = msg.text;
                    if (text.Length > 300) text = text.Substring(0, 297) + "...";

                    NotificationBus.Enqueue(new Notification
                    {
                        Type = NotificationType.Message,
                        Text = text,
                        DangerLabel = ClassifyMessage(msg.def),
                        Tick = Find.TickManager?.TicksGame ?? 0,
                        Location = NotificationBus.FormatLookTargets(msg.lookTargets),
                        AlertKey = _activeCriticalAlertKey,
                        IsSilent = msg.def == MessageTypeDefOf.SilentInput
                    });
                }
                catch (Exception ex)
                {
                    McpLog.Warn($"[Hook_Notification] Message hook failed: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        // ========== Alert 拦截 ==========

        [HarmonyPatch(typeof(AlertsReadout), "CheckAddOrRemoveAlert",
            typeof(Alert), typeof(bool))]
        public static class Patch_CheckAddOrRemoveAlert
        {
            static void Prefix(Alert alert, out bool __state)
            {
                __state = alert.Active;
            }

            static void Postfix(Alert alert, bool __state)
            {
                bool wasActive = __state;
                bool isActive = alert.Active;
                if (wasActive == isActive) return;

                string key = alert.GetType().Name;

                // 拷贝数据，不持 Alert 引用
                var culprits = GetCulpritNames(alert);
                var culpritsArr = culprits?.ToArray() ?? System.Array.Empty<string?>();

                if (isActive)
                {
                    string label = alert.Label;
                    NotificationBus.OnAlertStarted(key, label, (int)alert.Priority, culpritsArr);
                }
                else
                {
                    // 从自有镜像取标签（alert.Label 此时为空）
                    string? label = NotificationBus.GetAlertLabel(key);
                    if (string.IsNullOrEmpty(label)) label = key;
                    NotificationBus.OnAlertEnded(key);

                    // AlertEnd 也入队推送
                    NotificationBus.Enqueue(new Notification
                    {
                        Type = NotificationType.AlertEnd,
                        Label = label!,
                        Tick = Find.TickManager?.TicksGame ?? 0
                    });
                    return;
                }

                // AlertStart 入队推送
                NotificationBus.Enqueue(new Notification
                {
                    Type = NotificationType.AlertStart,
                    Label = alert.Label,
                    Priority = (int)alert.Priority,
                    Culprits = culprits,
                    Tick = Find.TickManager?.TicksGame ?? 0,
                    AlertKey = key
                });
            }

            private static List<string>? GetCulpritNames(Alert alert)
            {
                try
                {
                    var report = alert.GetReport();
                    var pawns = report.culpritsPawns;
                    if (pawns != null && pawns.Count > 0)
                        return pawns.Take(5).Select(p => p.Name.ToStringShort).ToList();
                }
                catch (Exception ex) { McpLog.Warn($"[Hook_Notification] 读取 Alert 目标失败: {ex.Message}"); }
                return null;
            }
        }

        // ========== 游戏减速拦截 ==========

        [HarmonyPatch(typeof(TimeSlower), nameof(TimeSlower.SignalForceNormalSpeed))]
        public static class Patch_SignalForceNormalSpeed
        {
            static void Postfix()
            {
                NotificationBus.NotifySpeedSlowdown("游戏速度强制降至1x (800 ticks)");
                Tool_GetGameSpeed.LastSlowdownReason = "突发威胁";
                Tool_GetGameSpeed.LastSlowdownTicksUntil = Find.TickManager.TicksGame + 800;
            }
        }

        [HarmonyPatch(typeof(TimeSlower), nameof(TimeSlower.SignalForceNormalSpeedShort))]
        public static class Patch_SignalForceNormalSpeedShort
        {
            static void Postfix()
            {
                NotificationBus.NotifySpeedSlowdown("游戏速度强制降至1x (240 ticks)");
                Tool_GetGameSpeed.LastSlowdownReason = "战斗/火灾/越狱";
                Tool_GetGameSpeed.LastSlowdownTicksUntil = Find.TickManager.TicksGame + 240;
            }
        }

        // 游戏退出/返回主菜单清理由 Agent 侧 ACP session host 负责

        // ========== 分类辅助 ==========

        private static string ClassifyLetter(LetterDef def)
        {
            if (def == LetterDefOf.ThreatBig) return "重大威胁";
            if (def == LetterDefOf.ThreatSmall) return "小型威胁";
            if (def == LetterDefOf.NegativeEvent) return "不利事件";
            if (def == LetterDefOf.PositiveEvent) return "有利事件";
            if (def == LetterDefOf.Death) return "死亡";
            if (def == LetterDefOf.NeutralEvent) return "事件";
            if (def == LetterDefOf.AcceptVisitors || def == LetterDefOf.AcceptJoiner) return "访客/加入";
            if (def == LetterDefOf.BabyBirth || def == LetterDefOf.BabyToChild
                || def == LetterDefOf.ChildToAdult || def == LetterDefOf.ChildBirthday) return "成长";
            if (def == LetterDefOf.RelicHuntInstallationFound || def == LetterDefOf.EntityDiscovered) return "任务";
            if (def == LetterDefOf.RitualOutcomePositive) return "仪式成功";
            if (def == LetterDefOf.RitualOutcomeNegative) return "仪式失败";
            if (def == LetterDefOf.ChoosePawn) return "角色选择";
            if (def == LetterDefOf.GameEnded) return "游戏结束";
            if (def == LetterDefOf.Bossgroup) return "首领战";
            if (def == LetterDefOf.BundleLetter) return "汇总信件";
            if (def == LetterDefOf.AcceptCreepJoiner) return "访客/加入";
            return "通知";
        }

        // ========== MCP 服务延迟启动：主菜单 UI 就绪后 ==========

        [HarmonyPatch(typeof(UIRoot_Entry), "Init")]
        public static class Patch_UIRoot_Entry_Init
        {
            static void Postfix()
            {
                McpServiceManager.Start();
            }
        }

        // ========== 分类辅助 ==========

        private static string ClassifyMessage(MessageTypeDef? def)
        {
            if (def == MessageTypeDefOf.ThreatBig) return "重大威胁";
            if (def == MessageTypeDefOf.ThreatSmall) return "小型威胁";
            if (def == MessageTypeDefOf.PawnDeath) return "死亡";
            if (def == MessageTypeDefOf.NegativeHealthEvent) return "伤病";
            if (def == MessageTypeDefOf.NegativeEvent) return "不利事件";
            if (def == MessageTypeDefOf.NeutralEvent) return "事件";
            if (def == MessageTypeDefOf.PositiveEvent) return "有利事件";
            if (def == MessageTypeDefOf.TaskCompletion) return "完成";
            if (def == MessageTypeDefOf.SituationResolved) return "已解除";
            if (def == MessageTypeDefOf.RejectInput) return "操作无效";
            if (def == MessageTypeDefOf.CautionInput) return "提醒";
            if (def == MessageTypeDefOf.SilentInput) return "提示";
            return def?.defName ?? "消息";
        }
    }
}

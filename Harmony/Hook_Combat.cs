using System.Collections.Generic;
using System.Text.Json;
using Verse;
using RimWorld;
using RimWorldMCP.Constants;

namespace RimWorldMCP.Harmony
{
    [StaticConstructorOnStartup]
    public static class Hook_Combat
    {
        private static readonly HarmonyLib.Harmony _instance = new("com.rimworldmcp.combat");

        /// <summary>同一单位的伤害中断冷却（180 tick ≈ 3 游戏秒），避免连续近战/环境伤害反复秒断</summary>
        private const int DamageAlertCooldownTicks = 180;
        private static readonly Dictionary<int, int> _lastDamageAlertTick = new();

        static Hook_Combat()
        {
            _instance.Patch(
                original: HarmonyLib.AccessTools.Method(typeof(BattleLog), nameof(BattleLog.Add)),
                postfix: new HarmonyLib.HarmonyMethod(typeof(Hook_Combat), nameof(BattleLog_Add_Postfix)));
            _instance.Patch(
                original: HarmonyLib.AccessTools.Method(typeof(Pawn), nameof(Pawn.PostApplyDamage)),
                postfix: new HarmonyLib.HarmonyMethod(typeof(Hook_Combat), nameof(Pawn_PostApplyDamage_Postfix)));
            McpLog.Info("[Hook_Combat] BattleLog.Add + PostApplyDamage Hook 已注册");
        }

        public static void BattleLog_Add_Postfix(LogEntry entry)
        {
            try
            {
                BattleLogCollector.Publish(entry); // 分发到全部订阅者
                var s = BattleLogCollector.Extract(entry);
                if (s == null || s.Text.NullOrEmpty()) return;

                var json = JsonSerializer.Serialize(BattleLogCollector.ToPayload(s));
                McpServiceManager.Host?.SendEvent(McpChannels.GameCombat, json);
            }
            catch (System.Exception ex) { McpLog.Warn($"[Hook_Combat] 推送失败: {ex.Message}"); }
        }

        /// <summary>清空伤害冷却表（切档/新开局时调用，避免跨存档残留）</summary>
        public static void ResetCooldowns() => _lastDamageAlertTick.Clear();

        /// <summary>自由殖民者受伤 → 标记高危（过滤社交斗殴互殴，并对同一单位连续受击做节流，倒地必中断）</summary>
        public static void Pawn_PostApplyDamage_Postfix(Pawn __instance, DamageInfo dinfo, float totalDamageDealt)
        {
            try
            {
                if (__instance == null || !__instance.IsFreeColonist || __instance.Dead || totalDamageDealt <= 0f)
                    return;

                // 社交斗殴互殴：开打时已有事件通知，未倒地前不因每拳反复强停 advance_tick
                if (!__instance.Downed
                    && dinfo.Instigator is Pawn attacker
                    && attacker.Faction == Faction.OfPlayer
                    && (__instance.MentalStateDef == MentalStateDefOf.SocialFighting
                        || attacker.MentalStateDef == MentalStateDefOf.SocialFighting))
                    return;

                int tick = Find.TickManager?.TicksGame ?? 0;
                int pawnId = __instance.thingIDNumber;
                if (!__instance.Downed
                    && _lastDamageAlertTick.TryGetValue(pawnId, out int lastTick)
                    && tick >= lastTick
                    && tick - lastTick < DamageAlertCooldownTicks)
                    return;

                _lastDamageAlertTick[pawnId] = tick;
                string source = dinfo.Instigator != null ? $"（来自 {dinfo.Instigator.LabelShort}）" : "";
                string downedNote = __instance.Downed ? "并倒地" : "";
                NotificationBus.MarkHighDanger($"{__instance.LabelShort} 受伤 {totalDamageDealt:0}{downedNote}{source}");
            }
            catch (System.Exception ex) { McpLog.Warn($"[Hook_Combat] 伤害标记失败: {ex.Message}"); }
        }
    }
}

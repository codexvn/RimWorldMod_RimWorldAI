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

        /// <summary>殖民者受到任何伤害 → 标记高危，advance_tick 下一帧即停止</summary>
        public static void Pawn_PostApplyDamage_Postfix(Pawn __instance, DamageInfo dinfo, float totalDamageDealt)
        {
            try
            {
                if (__instance?.Faction == Faction.OfPlayer && !__instance.Dead && totalDamageDealt > 0f)
                    Harmony.NotificationBus.HighDangerPending = true;
            }
            catch (System.Exception ex) { McpLog.Warn($"[Hook_Combat] 伤害标记失败: {ex.Message}"); }
        }
    }
}

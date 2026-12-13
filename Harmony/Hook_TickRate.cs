using Verse;

namespace RimWorldMCP.Harmony
{
    /// <summary>
    /// Harmony Patch: 拦截 TickManager.TickRateMultiplier getter。
    /// 当慢速模式（持续慢速、advance_tick 0.1/0.2/0.5x 或 AI 等待期慢速）激活且游戏未暂停时，
    /// 直接将 tick 倍率设为对应小数倍率，实现丝滑慢速。
    /// </summary>
    [StaticConstructorOnStartup]
    public static class Hook_TickRate
    {
        private static readonly HarmonyLib.Harmony _harmony = new HarmonyLib.Harmony("RimWorldMCP.TickRate");

        static Hook_TickRate()
        {
            var original = HarmonyLib.AccessTools.PropertyGetter(typeof(TickManager), nameof(TickManager.TickRateMultiplier));
            if (original == null)
            {
                McpLog.Error("Hook_TickRate: TickManager.TickRateMultiplier getter 不存在");
                return;
            }
            _harmony.Patch(original,
                postfix: new HarmonyLib.HarmonyMethod(typeof(Hook_TickRate), nameof(Postfix_TickRateMultiplier)));
        }

        public static void Postfix_TickRateMultiplier(ref float __result)
        {
            if (__result > 0f)
            {
                float slow = GamePaceEnforcer.ActiveSlowMultiplier;
                if (slow > 0f)
                    __result = slow;
            }
        }
    }
}

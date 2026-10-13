using UnityEngine;
using Verse;

namespace RimWorldMCP
{
    /// <summary>
    /// 游戏时间控制中枢：
    /// - 默认冻结：AgentFreezeGame 开启时，非 advance 窗口自动暂停（AI 管理模式，仅 advance_tick 推进时间）
    /// - advance 受控推进：可指定速度（默认 3 倍），支持 0.5 倍半速交替
    /// - 持续半速模式：toggle_pause(speed="half") 开启的观察用慢速
    /// </summary>
    public static class GamePaceEnforcer
    {
        /// <summary>当前 Advance 推进的目标 tick，0 表示不在 Advance 阶段</summary>
        public static volatile int AdvanceTargetTick;

        /// <summary>当前 Advance 推进的原始速度（完成后恢复用）</summary>
        public static TimeSpeed AdvanceOriginalSpeed;

        /// <summary>Advance 推进速度（默认 Superfast=3 倍）</summary>
        public static TimeSpeed AdvanceSpeed = TimeSpeed.Superfast;

        /// <summary>Advance 是否以 0.5 倍半速推进（Normal/暂停按真实时间交替）</summary>
        public static bool AdvanceHalfSpeed;

        /// <summary>持续半速模式（toggle_pause speed=half 开启）</summary>
        public static volatile bool HalfSpeedMode;

        private static readonly object _lock = new();
        private static bool _halfPausedByUs;
        private static float _nextHalfSwitch;

        public static bool AdvanceActive => AdvanceTargetTick > 0;

        /// <summary>开始 Advance 受控推进</summary>
        public static void StartAdvance(int targetTick, TimeSpeed originalSpeed, TimeSpeed speed, bool halfSpeed)
        {
            lock (_lock)
            {
                AdvanceTargetTick = targetTick;
                AdvanceOriginalSpeed = originalSpeed;
                AdvanceSpeed = speed;
                AdvanceHalfSpeed = halfSpeed;
                _halfPausedByUs = false;
            }
            McpLog.Info($"[GamePaceEnforcer] Advance 开始: target={targetTick}, speed={(halfSpeed ? "0.5x" : speed.ToString())}");
        }

        /// <summary>Advance 推进完成：恢复原速度并暂停</summary>
        public static void CompleteAdvance()
        {
            lock (_lock)
            {
                AdvanceTargetTick = 0;
                AdvanceHalfSpeed = false;
                var savedSpeed = AdvanceOriginalSpeed;
                var tm = Find.TickManager;
                if (tm != null)
                {
                    tm.CurTimeSpeed = savedSpeed;
                    if (!tm.Paused)
                        tm.TogglePaused();
                }
                McpLog.Info($"[GamePaceEnforcer] Advance 完成，恢复暂停");
            }
        }

        /// <summary>每帧检查：Advance 推进是否已到达目标</summary>
        public static bool IsAdvanceComplete(int currentTick)
        {
            return AdvanceTargetTick > 0 && currentTick >= AdvanceTargetTick;
        }

        /// <summary>
        /// 每帧调用（GameComponentUpdate）：
        /// 1) 半速交替（持续模式或 advance 半速窗口）——Normal 与暂停各 0.5 秒轮换；
        /// 2) 默认冻结——AgentFreezeGame 开启且非 advance 窗口时自动暂停。
        /// 玩家手动暂停优先（半速只恢复自己按下的暂停，不代玩家解除）。
        /// </summary>
        public static void GameTick()
        {
            var tm = Find.TickManager;
            if (tm == null || Current.ProgramState != ProgramState.Playing) return;

            bool halfWanted = (HalfSpeedMode && !AdvanceActive) || (AdvanceActive && AdvanceHalfSpeed);
            if (halfWanted)
            {
                var now = Time.realtimeSinceStartup;
                if (now >= _nextHalfSwitch)
                {
                    _nextHalfSwitch = now + 0.5f;
                    if (_halfPausedByUs)
                    {
                        _halfPausedByUs = false;
                        tm.CurTimeSpeed = TimeSpeed.Normal;
                    }
                    else if (!tm.Paused)
                    {
                        _halfPausedByUs = true;
                        tm.CurTimeSpeed = TimeSpeed.Paused;
                    }
                }
                return; // 半速窗口内不做默认冻结
            }

            if (_halfPausedByUs) _halfPausedByUs = false;

            var settings = RimWorldMCPMod.Instance?.Settings;
            if (settings is { AgentFreezeGame: true } && !AdvanceActive && !tm.Paused)
                tm.TogglePaused();
        }

        /// <summary>退出持续半速模式（切换到其他速度/暂停时调用）</summary>
        public static void StopHalfSpeed()
        {
            HalfSpeedMode = false;
            _halfPausedByUs = false;
        }
    }
}
using RimWorldMCP.Harmony;
using Verse;

namespace RimWorldMCP
{
    /// <summary>
    /// 游戏时间控制中枢：
    /// - AI 等待期策略（IdlePaceMode）：
    ///   * Off：不接管（手动游玩）
    ///   * Pause：默认冻结，非 advance 窗口自动暂停
    ///   * HalfSpeed：非 advance 窗口以可配置慢速倍率运行（默认 0.2x，由 Hook_TickRate 接管），遇到 Critical 高危事件自动真暂停
    /// - advance 受控推进：可指定速度档位（默认第 4 档 Ultrafast），也支持 0.1/0.2/0.5x 慢速
    /// - 手动持续慢速模式：toggle_pause(speed="0.1x"|"0.2x"|"0.5x"|"half") 开启的观察用慢速
    /// </summary>
    public static class GamePaceEnforcer
    {
        /// <summary>当前 Advance 推进的目标 tick，0 表示不在 Advance 阶段</summary>
        public static volatile int AdvanceTargetTick;

        /// <summary>当前 Advance 推进的原始速度（完成后恢复用）</summary>
        public static TimeSpeed AdvanceOriginalSpeed;

        /// <summary>当前 Advance 推进的速度档位；每次 StartAdvance 都由 advance_tick 传入的值覆盖</summary>
        public static TimeSpeed AdvanceSpeed = TimeSpeed.Superfast;

        /// <summary>Advance 慢速倍率（0 表示非慢速，>0 表示如 0.1/0.2/0.5x）</summary>
        public static float AdvanceSlowSpeed;

        /// <summary>手动持续慢速倍率（toggle_pause speed=0.1x/0.2x/0.5x/half 开启，0 表示未开启）</summary>
        public static volatile float ManualSlowSpeed;

        private static readonly object _lock = new();

        /// <summary>HalfSpeed 待机模式下因 Critical 高危事件触发的保护性真暂停</summary>
        private static volatile bool _criticalPauseHold;

        /// <summary>已触发过待机保护暂停的高危事件序号，防止同一条未消费事件在玩家解除暂停后反复重锁</summary>
        private static int _handledCriticalSeq;

        /// <summary>HalfSpeed 待机模式下玩家主动按暂停时的保持标记（尊重玩家手动暂停）</summary>
        private static volatile bool _userPausedInIdle;

        /// <summary>上一帧是否正处于慢速待机运行态（用于识别玩家手动按空格暂停）</summary>
        private static bool _wasRunningInIdleSlow;

        public static bool AdvanceActive => AdvanceTargetTick > 0;

        public static AgentIdlePaceMode CurrentIdleMode =>
            RimWorldMCPMod.Instance?.Settings?.IdlePaceMode ?? AgentIdlePaceMode.Off;

        /// <summary>设置的待机慢速倍率（默认 0.2x）</summary>
        public static float IdleSlowMultiplier =>
            RimWorldMCPMod.Instance?.Settings?.IdleSlowSpeed is > 0f and < 1f
                ? RimWorldMCPMod.Instance.Settings.IdleSlowSpeed
                : 0.2f;

        /// <summary>是否处于因 Critical 高危事件触发的保护性暂停</summary>
        public static bool IsCriticalPauseHold => _criticalPauseHold;

        /// <summary>是否配置了慢速（手动持续慢速，或 AI 等待期策略为慢速）</summary>
        public static bool IsSlowSpeedConfigured =>
            ManualSlowSpeed > 0f || CurrentIdleMode == AgentIdlePaceMode.HalfSpeed;

        /// <summary>当前生效的慢速配置倍率（用于暂停态说明展示）</summary>
        public static float ConfiguredSlowMultiplier =>
            ManualSlowSpeed > 0f ? ManualSlowSpeed : IdleSlowMultiplier;

        /// <summary>
        /// 当前应由 Hook_TickRate 接管的小数倍率（0 表示不接管）：
        /// - advance 期间：只看本次推进是否选了慢速；
        /// - 非 advance 期间：手动持续慢速，或等待期策略为慢速（且未处于高危暂停/玩家暂停）。
        /// </summary>
        public static float ActiveSlowMultiplier
        {
            get
            {
                if (AdvanceActive) return AdvanceSlowSpeed;
                if (ManualSlowSpeed > 0f) return ManualSlowSpeed;
                return CurrentIdleMode == AgentIdlePaceMode.HalfSpeed && !_criticalPauseHold && !_userPausedInIdle
                    ? IdleSlowMultiplier
                    : 0f;
            }
        }

        public static bool IsSlowSpeedActive => ActiveSlowMultiplier > 0f;

        /// <summary>慢速此刻是否真的在运行：慢速生效且游戏未暂停（含强制暂停）。必须在主线程调用。</summary>
        public static bool IsSlowSpeedRunning
        {
            get
            {
                if (!IsSlowSpeedActive) return false;
                var tm = Find.TickManager;
                return tm != null && !tm.Paused;
            }
        }

        /// <summary>开始 Advance 受控推进</summary>
        public static void StartAdvance(int targetTick, TimeSpeed originalSpeed, TimeSpeed speed, float slowMultiplier = 0f)
        {
            lock (_lock)
            {
                AdvanceTargetTick = targetTick;
                AdvanceOriginalSpeed = originalSpeed;
                AdvanceSpeed = speed;
                AdvanceSlowSpeed = slowMultiplier;
                _criticalPauseHold = false;
                _userPausedInIdle = false;
                _wasRunningInIdleSlow = false;
                _handledCriticalSeq = NotificationBus.CriticalSeq;
            }
            McpLog.Info($"[GamePaceEnforcer] Advance 开始: target={targetTick}, speed={(slowMultiplier > 0f ? $"{slowMultiplier:0.#}x 慢速" : speed.ToString())}");
        }

        /// <summary>
        /// Advance 推进完成或中断：按当前等待期策略恢复状态。
        /// forcePause=true 时（如 Critical 事件、殖民者逃跑/受击、手动中断）在慢速待机模式下也会真暂停；
        /// isUserPause=true 标记为手动暂停而非高危事件自动暂停。
        /// </summary>
        public static void CompleteAdvance(bool forcePause = false, bool isUserPause = false)
        {
            lock (_lock)
            {
                AdvanceTargetTick = 0;
                AdvanceSlowSpeed = 0f;
                _wasRunningInIdleSlow = false;
                _handledCriticalSeq = NotificationBus.CriticalSeq;
                var savedSpeed = AdvanceOriginalSpeed;
                var tm = Find.TickManager;
                if (tm == null) return;

                var mode = CurrentIdleMode;
                if (forcePause)
                {
                    if (mode == AgentIdlePaceMode.HalfSpeed)
                    {
                        if (isUserPause)
                            _userPausedInIdle = true;
                        else
                            _criticalPauseHold = true;
                    }
                    tm.CurTimeSpeed = TimeSpeed.Paused;
                    McpLog.Info(isUserPause
                        ? "[GamePaceEnforcer] Advance 结束（手动暂停）"
                        : "[GamePaceEnforcer] Advance 结束（高危强制暂停）");
                    return;
                }

                if (ManualSlowSpeed > 0f || mode == AgentIdlePaceMode.HalfSpeed)
                {
                    tm.CurTimeSpeed = TimeSpeed.Normal;
                    _wasRunningInIdleSlow = !tm.Paused;
                    McpLog.Info($"[GamePaceEnforcer] Advance 完成，恢复 {ConfiguredSlowMultiplier:0.#}x 慢速");
                }
                else if (mode == AgentIdlePaceMode.Pause)
                {
                    tm.CurTimeSpeed = savedSpeed;
                    if (!tm.Paused)
                        tm.TogglePaused();
                    McpLog.Info("[GamePaceEnforcer] Advance 完成，恢复暂停");
                }
                else
                {
                    tm.CurTimeSpeed = savedSpeed;
                    McpLog.Info($"[GamePaceEnforcer] Advance 完成，恢复原速度 {savedSpeed}");
                }
            }
        }

        /// <summary>每帧检查：Advance 推进是否已到达目标</summary>
        public static bool IsAdvanceComplete(int currentTick)
        {
            return AdvanceTargetTick > 0 && currentTick >= AdvanceTargetTick;
        }

        /// <summary>
        /// 每帧调用（GameComponentUpdate）：
        /// 1) Pause 模式：非 advance 且非手动慢速时自动暂停；
        /// 2) HalfSpeed 模式：非 advance 时保持慢速倍率（默认 0.2x），遇新增 Critical 高危事件真暂停，并尊重玩家手动暂停。
        /// </summary>
        public static void GameTick()
        {
            var tm = Find.TickManager;
            if (tm == null || Current.ProgramState != ProgramState.Playing) return;

            if (AdvanceActive) return;

            // 手动 toggle_pause 开启的持续慢速不受默认冻结覆盖
            if (ManualSlowSpeed > 0f)
            {
                _wasRunningInIdleSlow = false;
                return;
            }

            var mode = CurrentIdleMode;
            if (mode == AgentIdlePaceMode.Pause)
            {
                _wasRunningInIdleSlow = false;
                if (!tm.Paused)
                    tm.TogglePaused();
                return;
            }

            if (mode != AgentIdlePaceMode.HalfSpeed)
            {
                _wasRunningInIdleSlow = false;
                _criticalPauseHold = false;
                _userPausedInIdle = false;
                return;
            }

            // === 慢速待机模式 ===
            // 1) Critical 高危事件保护：仅对新增 CriticalSeq 触发一次真暂停，避免玩家手动解除暂停后被同一条未消费事件反复重锁
            int criticalSeq = NotificationBus.CriticalSeq;
            if (!_criticalPauseHold && criticalSeq != _handledCriticalSeq)
            {
                _handledCriticalSeq = criticalSeq;
                NotificationBus.HighDangerPending = false;
                NotificationBus.LastHighDangerReason = null;
                _criticalPauseHold = true;
                _wasRunningInIdleSlow = false;
                if (tm.CurTimeSpeed != TimeSpeed.Paused)
                    tm.CurTimeSpeed = TimeSpeed.Paused;
                McpLog.Info("[GamePaceEnforcer] 慢速待机期间检测到 Critical 高危事件，自动暂停");
                return;
            }

            // 2) 高危暂停保持中：玩家手动解除暂停时放行
            if (_criticalPauseHold)
            {
                if (!tm.Paused)
                    _criticalPauseHold = false;
                else
                    return;
            }

            // 3) 玩家手动暂停保持中：玩家手动恢复时放行
            if (_userPausedInIdle)
            {
                if (!tm.Paused)
                    _userPausedInIdle = false;
                else
                    return;
            }

            // 4) 游戏强制暂停（弹框/事件锁等）不干预
            if (tm.ForcePaused)
            {
                _wasRunningInIdleSlow = false;
                return;
            }

            // 5) 识别玩家手动按空格暂停
            if (tm.CurTimeSpeed == TimeSpeed.Paused)
            {
                if (_wasRunningInIdleSlow)
                {
                    _userPausedInIdle = true;
                    _wasRunningInIdleSlow = false;
                    return;
                }
                tm.CurTimeSpeed = TimeSpeed.Normal;
            }
            else if (tm.CurTimeSpeed != TimeSpeed.Normal)
            {
                tm.CurTimeSpeed = TimeSpeed.Normal;
            }

            _wasRunningInIdleSlow = !tm.Paused;
        }

        /// <summary>同步已处理的高危事件序号（读档重置或手动放行时调用）</summary>
        public static void SyncCriticalSeq()
        {
            _handledCriticalSeq = NotificationBus.CriticalSeq;
        }

        /// <summary>清除待机期的暂停保持标记（toggle_pause 恢复运行或切换模式时调用）</summary>
        public static void ClearIdlePauseHolds()
        {
            _criticalPauseHold = false;
            _userPausedInIdle = false;
            _handledCriticalSeq = NotificationBus.CriticalSeq;
        }

        /// <summary>标记玩家/工具主动暂停（防止慢速待机模式下一帧立刻拉回运行）</summary>
        public static void MarkUserPaused()
        {
            _userPausedInIdle = true;
            _wasRunningInIdleSlow = false;
        }

        /// <summary>开启手动持续慢速</summary>
        public static void SetManualSlowSpeed(float multiplier)
        {
            ClearIdlePauseHolds();
            ManualSlowSpeed = multiplier;
        }

        /// <summary>退出手动持续慢速模式（切换到其他速度/暂停时调用）</summary>
        public static void StopSlowSpeed()
        {
            ManualSlowSpeed = 0f;
        }
    }
}

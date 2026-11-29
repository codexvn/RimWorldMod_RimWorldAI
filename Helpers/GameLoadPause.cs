namespace RimWorldMCP.Helpers
{
    /// <summary>
    /// 「这一次加载完成后把游戏置为暂停」的一次性意图。load_game / restart_game 在发起加载前登记，
    /// GameComponent_McpServer 在加载完成回调（StartedNewGame / LoadedGame）里消费并执行。
    /// 不放在等待器返回后再写速度的原因：加载完成回调执行于读档长事件的收尾段、屏幕淡入开始之前，
    /// 此时 TickManager 的控制门（Game.PlayerHasControl → ScreenFader.IsFading）通过；而等待器观察到完成时
    /// 淡入往往正在进行（0.5 秒），此时写速度会被游戏静默拒绝，导致回报「已暂停」而游戏实际在跑。
    /// 这与游戏自己的「读档后暂停」是同一时点（Game.cs 中 PauseOnLoad 所在位置），只是不依赖用户偏好。
    /// </summary>
    internal static class GameLoadPause
    {
        private static volatile bool _requested;

        /// <summary>登记「下一次加载完成后置暂停」。只对紧接着的那一次加载有效。</summary>
        internal static void Request() => _requested = true;

        /// <summary>撤销登记（加载未完成时由工具调用），避免误伤之后玩家手动发起的读档。</summary>
        internal static void Cancel() => _requested = false;

        /// <summary>主线程：加载完成回调里调用。返回是否应置暂停，并清除登记（一次性）。</summary>
        internal static bool Consume()
        {
            bool requested = _requested;
            _requested = false;
            return requested;
        }
    }
}

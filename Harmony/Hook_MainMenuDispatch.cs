using System;
using RimWorldMCP.Tools;
using Verse;

namespace RimWorldMCP.Harmony
{
    /// <summary>
    /// Harmony Patch: 游戏不在游玩场景时，在 UIRoot.UIRootUpdate() 每帧消费主线程命令队列。
    /// 游玩场景的队列由 GameComponent_McpServer.GameComponentUpdate 消费，但 GameComponent 是存档级对象，
    /// 主菜单下不存在，标了 IAvailableInMainMenu 的工具（界面操作、加载存档）派发的命令就没有人执行。
    /// </summary>
    [StaticConstructorOnStartup]
    public static class Hook_MainMenuDispatch
    {
        private static readonly HarmonyLib.Harmony _harmony = new HarmonyLib.Harmony("RimWorldMCP.MainMenuDispatch");

        static Hook_MainMenuDispatch()
        {
            // UIRoot.UIRootUpdate() 是所有 UI Root (Entry/Menu/Play) 的基类方法，每帧调用
            var original = HarmonyLib.AccessTools.Method(typeof(UIRoot), "UIRootUpdate");
            if (original == null)
            {
                McpLog.Error("Hook_MainMenuDispatch: UIRoot.UIRootUpdate 方法不存在，主菜单下的工具将无法执行");
                return;
            }
            _harmony.Patch(original,
                postfix: new HarmonyLib.HarmonyMethod(typeof(Hook_MainMenuDispatch), nameof(Postfix_ProcessPending)));
            McpLog.Info("Hook_MainMenuDispatch: 主菜单命令队列消费已安装");
        }

        public static void Postfix_ProcessPending()
        {
            // 游玩场景已由 GameComponent 消费，这里只接管其余场景，避免同一帧重复消费、突破每帧命令数上限。
            // is Root_Play 判据没有覆盖 Root_Entry.Update 在 Current.Game 非空时也会经 Game.UpdateEntry
            // 调 GameComponentUpdate 的路径；但主菜单下 Current.Game 恒为 null，这个组合实际不会出现，
            // 不需要为它做防重入跟踪。
            if (Current.Root is Root_Play) return;
            try
            {
                // 主菜单消费者：只执行入队时放行过的命令。游玩期间入队的普通工具命令若残留到场景切换之后，
                // 会被当场以异常结算，不在主菜单环境里执行
                McpCommandQueue.ProcessPending(mainMenuConsumer: true);
                McpCommandQueue.ProcessDeferredCleanup();
            }
            catch (Exception ex)
            {
                McpLog.Error($"主菜单命令队列消费异常: {ToolRegistry.FormatExceptionChain(ex)}");
            }
        }
    }
}

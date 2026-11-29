using System;
using System.Text.Json;
using System.Threading.Tasks;
using Verse;

namespace RimWorldMCP.Tools
{
    /// <summary>
    /// restart_process 工具：重启整个游戏进程，让重新编译部署的 mod 程序集生效。
    /// 走游戏自带的 RestartManager（与主菜单上「Reload mods」类按钮同一条路径）：置重启标志后正常关闭，
    /// 主循环退出时用同一可执行文件和参数拉起新进程。旧进程连同全部程序集、Harmony 补丁、静态状态一起结束，
    /// 所以不存在进程内重载时程序集卸不掉、补丁重复安装的问题。
    /// 与 restart_game 不同：那个是在同一进程内开新局，不会重新加载程序集。
    /// </summary>
    public class Tool_RestartProcess : ITool, INoMapRequired, IAvailableInMainMenu
    {
        public string Name => "restart_process";

        public string Description =>
            "重启整个游戏进程，用于让重新编译部署的 Mod 生效。游戏会正常关闭并自动重新启动，回到主菜单。"
            + "本工具立即返回，不等重启完成。重启后 MCP 连接会断开，需要重新连接；"
            + "启动完成以 MCP 服务重新可连为准。在存档中调用会丢失未保存的进度，因此必须传 i_know_danger=true；"
            + "只想让新代码生效而不想丢进度时，先保存再调用。";

        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                i_know_danger = new
                {
                    type = "boolean",
                    description = "当前在存档中时必须设为 true，表示已知悉未保存的进度会丢失。在主菜单调用时不需要。"
                }
            }
        });

        /// <summary>
        /// 返回结果与触发重启之间的等待时间。结果先回到 HTTP 线程再写给客户端，本机回环上只需几毫秒，
        /// 留 1 秒是宽裕的余量；这段时间里游戏照常运行，对玩家没有可见影响。
        /// 不能改用 ScheduleDeferred 排到下一帧：它和 ProcessPending 在同一帧内紧挨着执行，
        /// 那时 HTTP 线程刚被唤醒、响应多半还没写出去，重启会抢先释放端口。
        /// </summary>
        private const int RestartDelayMs = 1000;

        public async Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            var guard = await McpCommandQueue.DispatchAsync(() => DangerGuard.RejectIfUnconfirmedInSave(args, "重启游戏进程"));
            if (guard != null)
                return ToolResult.Error(guard);

            _ = RestartAfterResponseAsync();
            return ToolResult.Success(
                "已安排重启。游戏即将关闭并自动重新启动并回到主菜单；MCP 连接会随之断开，"
                + "等游戏重新启动后重新连接即可。");
        }

        /// <summary>
        /// 响应发出后再触发重启。这里的调度依赖主菜单放行作用域随执行上下文流动：
        /// 任务在 ExecuteAsync 内启动，AsyncLocal 放行标记随之流入本方法的各次 await 延续，
        /// 所以延迟 1 秒后的 DispatchAsync 在主菜单下也照常入队（由 Hook_MainMenuDispatch 消费）。
        /// 若改用不继承调用方上下文的调度方式（如独立线程），主菜单下会立即被拒。
        /// </summary>
        private static async Task RestartAfterResponseAsync()
        {
            try
            {
                await Task.Delay(RestartDelayMs);
                await McpCommandQueue.DispatchAsync(() =>
                {
                    McpLog.Info("restart_process: 按请求重启游戏进程");
                    GenCommandLine.Restart();
                    return true;
                });
            }
            catch (Exception ex)
            {
                // 这个任务在工具返回之后才跑，结果已经发给客户端，失败只能记日志。
                // 注意 GenCommandLine.Restart 内部自带 try/catch（GenCommandLine.cs），重启失败时只写 Player.log
                // 并弹出 FailedToRestart 对话框，本处的 catch 观察不到那次失败。
                McpLog.Error($"[restart_process] 重启未能触发: {ToolRegistry.FormatExceptionChain(ex)}");
            }
        }

        public (int minX, int minZ, int maxX, int maxZ)? GetTargetRange(JsonElement? args) => null;
    }
}

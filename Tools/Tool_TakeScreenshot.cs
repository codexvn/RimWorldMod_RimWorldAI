using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RimWorldMCP.Tools
{
    /// <summary>
    /// 截图工具：截取游戏原生画面，默认叠加与地图坐标边界精确对齐的网格。
    /// 不传坐标时截取当前视野；传坐标范围时把镜头移到该范围，截完复原。
    /// 结果图像保存到 %TEMP%\RimWorldMCP\，并内联在工具结果里返回。
    /// </summary>
    public class Tool_TakeScreenshot : ITool
    {
        /// <summary>
        /// 同一时刻只允许一个截图流程。相机和「自动跟踪暂停」标志都是全局的，两个流程交叠时会互相复原对方的镜头、
        /// 提前解除对方的暂停。注册表虽然也串行执行工具，但那是它的内部实现，这里不依赖它。
        /// </summary>
        private static readonly SemaphoreSlim CaptureGate = new(1, 1);
        /// <summary>
        /// 等待前一个截图结束的上限。主线程正常时，一次截图最慢约 18 秒（等震动 1 秒、等相机 2 秒、等文件 15 秒），这里约为其 1.6 倍。
        /// 主线程卡住时，前一个截图要等到它的调度超时才会结束；等满这个上限就报忙碌，由调用方稍后重试
        /// </summary>
        private const int BusyWaitTimeoutMs = 30000;

        public string Name => "take_screenshot";
        public string Description => "截取游戏原生画面，窗口、选中框等界面元素照常入图。结果内联缩放后的 JPEG 图像（长边不超过 1568px），文本同时返回 JPEG 文件的绝对路径，文件 48 小时后自动清理。不传坐标：截取当前视野，镜头不动。传 pos_x/end_x（可选 pos_y/end_y）：镜头移到该范围取景，截完复原。默认叠加坐标网格：线精确压在地图坐标边界上，chunk 边界为粗线并标注坐标与 chunk 编号，放大到足够清晰时每格画细线，线和标签避开窗口。传 grid=false 关闭网格。坐标范围为闭区间。";

        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                pos_x = new { type = "integer", description = "取景范围最小 X 坐标（可选）。不传任何坐标时截取当前视野，镜头不动" },
                end_x = new { type = "integer", description = "取景范围最大 X 坐标（含）。必须与 pos_x 同时提供" },
                pos_y = new { type = "integer", description = "取景范围最小 Y 坐标（可选，需与 end_y 同时提供，并且必须同时提供 pos_x/end_x；不传则沿用当前视野的纵向位置）" },
                end_y = new { type = "integer", description = "取景范围最大 Y 坐标（含，可选）" },
                file_name = new { type = "string", description = "输出文件名，不含扩展名（可选）" },
                grid = new { type = "boolean", description = "叠加坐标网格（默认 true）。传 false 关闭" }
            }
        });

        public async Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            var request = ScreenshotRequest.Parse(args, out var error);
            if (request == null) return ToolResult.Error(error!);
            return await CaptureAsync(request).ConfigureAwait(false);
        }

        internal static async Task<ToolResult> CaptureAsync(ScreenshotRequest request)
        {
            if (!await CaptureGate.WaitAsync(BusyWaitTimeoutMs).ConfigureAwait(false))
                return ToolResult.Error("另一个截图还没有结束，请稍后重试。");
            try
            {
                return await new CaptureJob(request).RunAsync().ConfigureAwait(false);
            }
            finally
            {
                CaptureGate.Release();
            }
        }

        public (int, int, int, int)? GetTargetRange(JsonElement? args) => null;
    }
}

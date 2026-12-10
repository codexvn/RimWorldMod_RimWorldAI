using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using RimWorldMCP.MapRendering;
using Bitmap = System.Drawing.Bitmap;

namespace RimWorldMCP.Tools
{
    /// <summary>
    /// 把搬进临时目录的截图加工成工具结果：缩小、按需叠加坐标网格、编码为 JPEG 存盘，
    /// 文本写出文件的绝对路径、可见范围与注意事项。在线程池上执行。
    /// </summary>
    internal static class ScreenshotResult
    {
        /// <summary>旧文件清理放在结果生成之后，清理失败不影响已生成的截图</summary>
        public static ToolResult Build(string path, CapturedView view, bool gridDrawn, IReadOnlyList<string> notes)
        {
            // 游戏写出的 png 只作搬移中转，成品落盘为同名的 jpg。放在 try 外，失败时判断残留文件位置要用它
            var resultPath = Path.ChangeExtension(path, ".jpg");
            try
            {
                using var image = ScreenshotImage.LoadScaled(path);
                if (gridDrawn)
                    ScreenshotGrid.Draw(image, view);

                // 成品文件与内联图共用同一份 JPEG 字节
                var jpeg = ScreenshotImage.EncodeJpeg(image);
                File.WriteAllBytes(resultPath, jpeg);
                DeleteTransit(path);
                var text = BuildText(resultPath, image, view, gridDrawn, notes);
                var result = ToolResult.SuccessWithImage(text, jpeg, "image/jpeg");
                ScreenshotFiles.DeleteExpiredFiles();
                return result;
            }
            catch (Exception ex)
            {
                McpLog.Error($"[take_screenshot] 生成结果图像失败: {ex}");
                string? remaining = File.Exists(path) ? path : File.Exists(resultPath) ? resultPath : null;
                return ToolResult.Error($"生成结果图像失败: {ex.Message}"
                    + (remaining == null ? "" : $"（截图文件位置：{remaining}）"));
            }
        }

        /// <summary>中转 png 在成品落盘后就没有用了；删不掉只记日志，过期的 png 会在清理时一并删除</summary>
        private static void DeleteTransit(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[take_screenshot] 删除中转 png 失败，留待过期清理: {ex}");
            }
        }

        private static string BuildText(string path, Bitmap image, CapturedView view, bool gridDrawn,
            IReadOnlyList<string> notes)
        {
            var mapping = view.Mapping;
            // 可见范围取落在地图内的整格，两端各向内取整
            int Low(float value, int limit) => Math.Clamp((int)Math.Ceiling(value), 0, limit - 1);
            int High(float value, int limit) => Math.Clamp((int)Math.Floor(value), 0, limit - 1);

            var sb = new StringBuilder();
            sb.Append("已生成").Append(gridDrawn ? "带坐标网格的截图" : "截图").Append("：").AppendLine(path);
            sb.Append($"可见范围: x {Low(mapping.MinX, view.MapWidth)}~{High(mapping.MaxX, view.MapWidth)}")
              .Append($", z {Low(mapping.MinZ, view.MapHeight)}~{High(mapping.MaxZ, view.MapHeight)}")
              .Append($"；图像 {image.Width}x{image.Height}");
            foreach (var note in notes)
                sb.AppendLine().Append("注意：").Append(note);
            return sb.ToString();
        }
    }
}

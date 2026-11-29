using System;
using System.Collections.Generic;
using System.Drawing.Imaging;
using System.Text;
using RimWorldMCP.MapRendering;
using Bitmap = System.Drawing.Bitmap;

namespace RimWorldMCP.Tools
{
    /// <summary>
    /// 把搬进临时目录的截图加工成工具结果：缩小、按需叠加坐标网格、存盘并编码，
    /// 文本写出文件的绝对路径、可见范围与注意事项。在线程池上执行。
    /// </summary>
    internal static class ScreenshotResult
    {
        /// <summary>旧文件清理放在结果生成之后，清理失败不影响已生成的截图</summary>
        public static ToolResult Build(string path, CapturedView view, bool gridDrawn, IReadOnlyList<string> notes)
        {
            try
            {
                using var image = ScreenshotImage.LoadScaled(path);
                if (gridDrawn)
                    ScreenshotGrid.Draw(image, view);
                image.Save(path, ImageFormat.Png);

                var text = BuildText(path, image, view, gridDrawn, notes);
                var result = ToolResult.SuccessWithImage(text, ScreenshotImage.EncodeJpeg(image), "image/jpeg");
                ScreenshotFiles.DeleteExpiredFiles();
                return result;
            }
            catch (Exception ex)
            {
                McpLog.Error($"[take_screenshot] 生成结果图像失败: {ex}");
                return ToolResult.Error($"生成结果图像失败: {ex.Message}（截图文件位置：{path}）");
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

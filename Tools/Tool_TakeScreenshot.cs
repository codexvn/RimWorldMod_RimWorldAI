using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using Bitmap = System.Drawing.Bitmap;
using Graphics = System.Drawing.Graphics;
using Pen = System.Drawing.Pen;
using SolidBrush = System.Drawing.SolidBrush;
using Font = System.Drawing.Font;
using FontStyle = System.Drawing.FontStyle;
using SdColor = System.Drawing.Color;
using RectangleF = System.Drawing.RectangleF;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using Verse;
using RimWorld;
using RimWorldMCP;

namespace RimWorldMCP.Tools
{
    /// <summary>
    /// 截图工具：截取地图指定区域，可选叠加坐标网格与标注线段。
    /// PNG 保存到 %TEMP%\RimWorldMCP\，返回绝对路径供 Agent 直接读取。
    /// </summary>
    public class Tool_TakeScreenshot : ITool
    {
        public static readonly string ScreenshotDir =
            Path.Combine(Path.GetTempPath(), "RimWorldMCP");

        public string Name => "take_screenshot";
        public string Description => "截取地图指定区域的画面为 PNG，保存到本机临时目录并返回绝对路径。可选 grid=true 叠加坐标网格（每 5 格一条线+轴标），可选 lines 数组画标注线段（如标记建造计划/防御线）。文件在调用后数秒内后台生成，48 小时自动清理。坐标范围为闭区间。";

        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                pos_x = new { type = "integer", description = "截图范围最小 X 坐标" },
                end_x = new { type = "integer", description = "截图范围最大 X 坐标（含）" },
                pos_y = new { type = "integer", description = "截图范围最小 Y 坐标（可选）" },
                end_y = new { type = "integer", description = "截图范围最大 Y 坐标（可选）" },
                file_name = new { type = "string", description = "输出文件名，不含扩展名（可选）" },
                grid = new { type = "boolean", description = "叠加坐标网格（默认 true）。每 5 格一条细线，每 10 格一条粗线+数字标注。传 false 关闭" },
                lines = new
                {
                    type = "array",
                    description = "标注线段数组（可选）。每条: {from_x, from_y, to_x, to_y, color?}",
                    items = new
                    {
                        type = "object",
                        properties = new
                        {
                            from_x = new { type = "integer" },
                            from_y = new { type = "integer" },
                            to_x = new { type = "integer" },
                            to_y = new { type = "integer" },
                            color = new { type = "string", description = "颜色名（可选）: red, green, blue, yellow, cyan, magenta, white, orange。默认 red" }
                        },
                        required = new[] { "from_x", "from_y", "to_x", "to_y" }
                    }
                }
            },
            required = new[] { "pos_x", "end_x" }
        });

        public async Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            if (args == null) return ToolResult.Error("缺少参数");
            if (!args.Value.TryGetProperty("pos_x", out var jMinX) || !jMinX.TryGetInt32(out var minX))
                return ToolResult.Error("缺少必填参数: pos_x");
            if (!args.Value.TryGetProperty("end_x", out var jMaxX) || !jMaxX.TryGetInt32(out var maxX))
                return ToolResult.Error("缺少必填参数: end_x");

            int? minZ = null, maxZ = null;
            if (args.Value.TryGetProperty("pos_y", out var jMinZ) && jMinZ.TryGetInt32(out var mz)) minZ = mz;
            if (args.Value.TryGetProperty("end_y", out var jMaxZ) && jMaxZ.TryGetInt32(out var mz2)) maxZ = mz2;

            string fileName = "";
            if (args.Value.TryGetProperty("file_name", out var jFileName))
                fileName = jFileName.GetString() ?? "";

            bool grid = true;
            if (args.Value.TryGetProperty("grid", out var jGrid) && jGrid.ValueKind == JsonValueKind.False)
                grid = false;

            var lines = new List<(int fx, int fz, int tx, int tz, string color)>();
            if (args.Value.TryGetProperty("lines", out var jLines) && jLines.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in jLines.EnumerateArray())
                {
                    if (!el.TryGetProperty("from_x", out var fx) || !fx.TryGetInt32(out var fxi)) continue;
                    if (!el.TryGetProperty("from_y", out var fy) || !fy.TryGetInt32(out var fzi)) continue;
                    if (!el.TryGetProperty("to_x", out var tx) || !tx.TryGetInt32(out var txi)) continue;
                    if (!el.TryGetProperty("to_y", out var ty) || !ty.TryGetInt32(out var tzi)) continue;
                    var color = "red";
                    if (el.TryGetProperty("color", out var jc) && jc.ValueKind == JsonValueKind.String)
                        color = jc.GetString() ?? "red";
                    lines.Add((fxi, fzi, txi, tzi, color));
                }
            }

            if (minX > maxX) return ToolResult.Error($"min_x ({minX}) 不能大于 max_x ({maxX})");
            if (minZ.HasValue && maxZ.HasValue && minZ.Value > maxZ.Value)
                return ToolResult.Error($"min_z ({minZ}) 不能大于 max_z ({maxZ})");

            return await McpCommandQueue.DispatchAsync(() =>
            {
                try
                {
                    Map map = Find.CurrentMap;
                    if (map == null) return ToolResult.Error("没有当前地图，请先加载游戏存档。");

                    if (minX < 0 || maxX >= map.Size.x)
                        return ToolResult.Error($"X 范围 ({minX}~{maxX}) 超出地图边界");
                    if (minZ.HasValue && (minZ.Value < 0 || maxZ!.Value >= map.Size.z))
                        return ToolResult.Error($"Z 范围 ({minZ}~{maxZ}) 超出地图边界");

                    var driver = Find.CameraDriver;
                    CellRect oldView = driver.CurrentViewRect;
                    float oldRootSize = driver.RootSize;

                    int viewWidth = maxX - minX + 1;
                    float aspectRatio = (float)UI.screenWidth / (float)UI.screenHeight;
                    float rootSize = (viewWidth + 4) / (2f * aspectRatio);
                    float centerX = (minX + maxX) / 2f;
                    float centerZ;

                    if (minZ.HasValue && maxZ.HasValue)
                    {
                        int viewHeight = maxZ.Value - minZ.Value + 1;
                        rootSize = Math.Max(rootSize, (viewHeight + 4) / 2f);
                        centerZ = (minZ.Value + maxZ.Value) / 2f;
                    }
                    else
                    {
                        centerZ = (oldView.minZ + oldView.maxZ) / 2f;
                    }

                    driver.SetRootPosAndSize(new Vector3(centerX, 0f, centerZ), rootSize);
                    Find.UIRoot.screenshotMode.Active = true;

                    string localFile = $"mcp_{DateTime.Now:yyyyMMdd_HHmmss}";
                    if (!string.IsNullOrEmpty(fileName))
                    {
                        var safe = string.Join("_", fileName.Split(Path.GetInvalidFileNameChars()));
                        localFile = $"{localFile}_{safe}";
                    }

                    ScreenshotTaker.TakeNonSteamShot(localFile);
                    string gameShotPath = Path.GetFullPath(Path.Combine(GenFilePaths.ScreenshotFolderPath, localFile + ".png"));
                    string targetPath = Path.Combine(ScreenshotDir, localFile + ".png");

                    // 捕获截图参数供后处理使用
                    int capMinX = minX, capMaxX = maxX;
                    int capMinZ = minZ ?? (int)centerZ - (int)(rootSize), capMaxZ = maxZ ?? (int)centerZ + (int)(rootSize);
                    var linesCopy = lines.ToList();

                    McpCommandQueue.ScheduleDeferred(() =>
                    {
                        Find.UIRoot.screenshotMode.Active = false;
                        driver.SetRootPosAndSize(new Vector3(oldView.CenterCell.x, 0f, oldView.CenterCell.z),
                            oldRootSize);
                    });
                    _ = Task.Run(() => WaitForAndProcessScreenshot(gameShotPath, targetPath, grid, capMinX, capMaxX, capMinZ, capMaxZ, linesCopy));

                    return ToolResult.Success(
                        $"已截取地图区域 ({minX}~{maxX}, {minZ}~{maxZ})。\n" +
                        $"- 文件将在截图完成后生成: {targetPath}" +
                        (grid ? "\n- 将叠加坐标网格" : "") +
                        (lines.Count > 0 ? $"\n- 将画 {lines.Count} 条标注线" : ""));
                }
                catch (Exception ex) { return ToolResult.Error($"截图失败: {ex.Message}"); }
            });
        }

        private static void WaitForAndProcessScreenshot(string gameShotPath, string targetPath,
            bool grid, int minX, int maxX, int minZ, int maxZ,
            List<(int fx, int fz, int tx, int tz, string color)> lines)
        {
            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (!File.Exists(gameShotPath) && DateTime.UtcNow < deadline)
                    Thread.Sleep(250);

                Directory.CreateDirectory(ScreenshotDir);
                if (File.Exists(gameShotPath))
                {
                    for (int attempt = 0; ; attempt++)
                    {
                        try { File.Move(gameShotPath, targetPath, overwrite: true); break; }
                        catch (IOException) when (attempt < 8) { Thread.Sleep(300); }
                    }
                }
                else
                {
                    McpLog.Warn($"[take_screenshot] 等待 15 秒后仍未出现截图文件: {gameShotPath}");
                    return;
                }

                // 后处理：叠加网格与标注线
                if (grid || lines.Count > 0)
                    AnnotateImage(targetPath, grid, minX, maxX, minZ, maxZ, lines);

                var cutoff = DateTime.UtcNow.AddHours(-48);
                foreach (var file in Directory.GetFiles(ScreenshotDir, "mcp_*.png"))
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                        File.Delete(file);
                }
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[take_screenshot] 搬移/标注失败: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>
        /// 在截图 PNG 上叠加坐标网格与标注线段。
        /// 世界坐标→像素映射：截图区域 + 4 格 padding 均分屏幕宽高（近似值，足够 AI 理解空间布局）。
        /// </summary>
        private static void AnnotateImage(string path, bool grid, int minX, int maxX, int minZ, int maxZ,
            List<(int fx, int fz, int tx, int tz, string color)> lines)
        {
            try
            {
                using var bitmap = new Bitmap(path);
                using var g = Graphics.FromImage(bitmap);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

                int w = bitmap.Width, h = bitmap.Height;
                // 可见区域（含 padding）
                int padCells = 2;
                int visMinX = minX - padCells, visMaxX = maxX + padCells;
                int visMinZ = minZ - padCells, visMaxZ = maxZ + padCells;
                int cellsX = visMaxX - visMinX + 1;
                int cellsZ = visMaxZ - visMinZ + 1;
                if (cellsX <= 0 || cellsZ <= 0) return;

                float pxPerCellX = (float)w / cellsX;
                float pxPerCellZ = (float)h / cellsZ;

                // 世界→像素（z 轴翻转：屏幕 y 向下）
                float CellToPxX(int x) => (x - visMinX) * pxPerCellX;
                float CellToPxY(int z) => h - (z - visMinZ + 1) * pxPerCellZ; // 格子左上角

                if (grid)
                {
                    // 竖线（X 轴）
                    for (int x = minX; x <= maxX; x++)
                    {
                        bool major = x % 10 == 0;
                        var pen = new Pen(major ? SdColor.FromArgb(200, 255, 255, 0) : SdColor.FromArgb(100, 255, 255, 255), major ? 2f : 1f);
                        var px = CellToPxX(x);
                        g.DrawLine(pen, px, 0, px, h);
                        if (major && x > minX && x < maxX)
                        {
                            using var font = new Font("Consolas", 10, FontStyle.Bold);
                            using var brush = new SolidBrush(SdColor.FromArgb(255, 255, 255, 0));
                            g.DrawString(x.ToString(), font, brush, px + 2, 4);
                        }
                    }
                    // 横线（Z 轴）
                    for (int z = minZ; z <= maxZ; z++)
                    {
                        bool major = z % 10 == 0;
                        var pen = new Pen(major ? SdColor.FromArgb(200, 255, 255, 0) : SdColor.FromArgb(100, 255, 255, 255), major ? 2f : 1f);
                        var py = CellToPxY(z);
                        g.DrawLine(pen, 0, py, w, py);
                        if (major && z > minZ && z < maxZ)
                        {
                            using var font = new Font("Consolas", 10, FontStyle.Bold);
                            using var brush = new SolidBrush(SdColor.FromArgb(255, 255, 255, 0));
                            g.DrawString(z.ToString(), font, brush, 4, py - 16);
                        }
                    }
                    // 边界标注
                    using var edgeFont = new Font("Consolas", 12, FontStyle.Bold);
                    using var edgeBrush = new SolidBrush(SdColor.FromArgb(255, 0, 255, 255));
                    g.DrawString($"X: {minX}~{maxX}  Z: {minZ}~{maxZ}", edgeFont, edgeBrush, 8, h - 24);
                }

                // 标注线段
                foreach (var (fx, fz, tx, tz, colorName) in lines)
                {
                    var color = colorName.ToLowerInvariant() switch
                    {
                        "red" => SdColor.Red, "green" => SdColor.Lime, "blue" => SdColor.DeepSkyBlue,
                        "yellow" => SdColor.Yellow, "cyan" => SdColor.Cyan, "magenta" => SdColor.Magenta,
                        "white" => SdColor.White, "orange" => SdColor.Orange,
                        _ => SdColor.Red
                    };
                    using var pen = new Pen(color, 3f);
                    pen.StartCap = LineCap.Round;
                    pen.EndCap = LineCap.ArrowAnchor;

                    float x1 = CellToPxX(fx) + pxPerCellX / 2; // 格子中心
                    float y1 = CellToPxY(fz) + pxPerCellZ / 2;
                    float x2 = CellToPxX(tx) + pxPerCellX / 2;
                    float y2 = CellToPxY(tz) + pxPerCellZ / 2;
                    g.DrawLine(pen, x1, y1, x2, y2);
                }

                bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                McpLog.Info($"[take_screenshot] 标注完成: grid={grid}, lines={lines.Count}");
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[take_screenshot] 标注失败: {ex.GetType().Name}: {ex.Message}");
            }
        }

        public (int, int, int, int)? GetTargetRange(JsonElement? args) => null;
    }
}

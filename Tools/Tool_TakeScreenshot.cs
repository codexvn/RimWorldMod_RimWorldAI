using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using Verse;
using RimWorld;
using RimWorldMCP;

namespace RimWorldMCP.Tools
{
    public class Tool_TakeScreenshot : ITool
    {
        /// <summary>截图输出目录：本机临时目录下的 RimWorldMCP 子目录，Agent 可直接按返回的绝对路径读取文件</summary>
        public static readonly string ScreenshotDir =
            Path.Combine(Path.GetTempPath(), "RimWorldMCP");

        public string Name => "take_screenshot";
        public string Description => "截取地图指定区域的画面为 PNG，保存到本机临时目录 %TEMP%\\RimWorldMCP\\（实际路径以返回值为准，Windows 下通常为 C:\\Users\\<用户>\\AppData\\Local\\Temp\\RimWorldMCP），并返回该文件的绝对路径供直接读取。文件在调用后数秒内后台生成，48 小时自动清理。坐标范围为闭区间（两端坐标均包含）。";
        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                pos_x = new { type = "integer", description = "截图范围最小 X 坐标" },
                end_x = new { type = "integer", description = "截图范围最大 X 坐标（含）" },
                pos_y = new { type = "integer", description = "截图范围最小 Y 坐标（可选）" },
                end_y = new { type = "integer", description = "截图范围最大 Y 坐标（可选）" },
                file_name = new { type = "string", description = "输出文件名，不含扩展名（可选）" }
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

                    // 本地文件始终用 ASCII 安全名（Unity CaptureScreenshot 不支持 Unicode 文件名）
                    string localFile = $"mcp_{DateTime.Now:yyyyMMdd_HHmmss}";
                    if (!string.IsNullOrEmpty(fileName))
                    {
                        // 用户提供的文件名去掉非法字符后拼入，扩展名强制为 .png
                        var safe = string.Join("_", fileName.Split(Path.GetInvalidFileNameChars()));
                        localFile = $"{localFile}_{safe}";
                    }

                    ScreenshotTaker.TakeNonSteamShot(localFile);
                    // screenshotMode 和相机必须在帧末 Unity CaptureScreenshot 完成后再恢复；
                    // 1.7 引擎的截图文件写入晚于帧末回调，文件搬移由后台轮询等待完成
                    string gameShotPath = Path.GetFullPath(Path.Combine(GenFilePaths.ScreenshotFolderPath, localFile + ".png"));
                    string targetPath = Path.Combine(ScreenshotDir, localFile + ".png");
                    McpCommandQueue.ScheduleDeferred(() =>
                    {
                        Find.UIRoot.screenshotMode.Active = false;
                        driver.SetRootPosAndSize(new Vector3(oldView.CenterCell.x, 0f, oldView.CenterCell.z),
                            oldRootSize);
                    });
                    _ = Task.Run(() => WaitForAndMoveScreenshot(gameShotPath, targetPath));

                    return ToolResult.Success(
                        $"已截取地图区域 ({minX}~{maxX}, {minZ}~{maxZ})。\n" +
                        $"- 文件将在截图完成后生成: {targetPath}");
                }
                catch (Exception ex) { return ToolResult.Error($"截图失败: {ex.Message}"); }
            });
        }

        /// <summary>后台等待游戏截图文件落成后搬移到临时目录，并清理过期文件（保留 48 小时）</summary>
        private static void WaitForAndMoveScreenshot(string gameShotPath, string targetPath)
        {
            try
            {
                var deadline = DateTime.UtcNow.AddSeconds(15);
                while (!File.Exists(gameShotPath) && DateTime.UtcNow < deadline)
                    Thread.Sleep(250);

                Directory.CreateDirectory(ScreenshotDir);
                if (File.Exists(gameShotPath))
                {
                    // 引擎异步写 PNG：文件已创建但句柄未释放的窗口内 Move 会抛 IOException，短退避重试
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

                var cutoff = DateTime.UtcNow.AddHours(-48);
                foreach (var file in Directory.GetFiles(ScreenshotDir, "mcp_*.png"))
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff)
                        File.Delete(file);
                }
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[take_screenshot] 搬移截图失败: {ex.GetType().Name}: {ex.Message}");
            }
        }
        public (int minX, int minZ, int maxX, int maxZ)? GetTargetRange(JsonElement? args)
        {
            if (args == null) return null;
            if (!args.Value.TryGetProperty("pos_x", out var jX) || !jX.TryGetInt32(out var posX)) return null;
            if (!args.Value.TryGetProperty("pos_y", out var jY) || !jY.TryGetInt32(out var posY)) return null;
            if (args.Value.TryGetProperty("end_x", out var jEX) && jEX.TryGetInt32(out var endX)
                && args.Value.TryGetProperty("end_y", out var jEY) && jEY.TryGetInt32(out var endY))
                return (Math.Min(posX, endX), Math.Min(posY, endY), Math.Max(posX, endX), Math.Max(posY, endY));
            return (posX, posY, posX, posY);
        }
    }
}

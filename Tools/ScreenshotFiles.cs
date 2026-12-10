using System;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RimWorldMCP.Tools
{
    /// <summary>截图文件的命名、位置与搬移：等游戏落盘、搬进本机临时目录、清理过期文件与游戏截图目录里的遗留文件。清理用的规则类型是 FileCleanupRule，过期的界面快照也用它清理</summary>
    internal static class ScreenshotFiles
    {
        public static readonly string ScreenshotDir =
            Path.Combine(Path.GetTempPath(), "RimWorldMCP");

        /// <summary>
        /// 本工具截图的文件名（不含扩展名）：mcp_日期_时间_毫秒，调用方指定了文件名时在后面再接一段，文件名里不能用的字符换成下划线。
        /// 时间精确到毫秒：只到秒的话，同一秒内的下一次截图会覆盖上一次的文件，而上一次结果文本里返回的正是这个路径
        /// </summary>
        public static string CreateShotFileName(string? userPart)
        {
            var name = $"mcp_{DateTime.Now:yyyyMMdd_HHmmss_fff}";
            if (string.IsNullOrEmpty(userPart)) return name;
            return $"{name}_{string.Join("_", userPart.Split(Path.GetInvalidFileNameChars()))}";
        }

        /// <summary>
        /// 等游戏写出截图文件的上限（秒）。截图在帧末生成并写盘，游戏失焦时实测约 0.3 秒才落盘；
        /// 读档或卡顿时会更慢，所以留出几十倍的余量。
        /// </summary>
        public const int FileWaitTimeoutSec = 15;
        /// <summary>检查文件是否已写出的间隔（毫秒）。再密也只是空转</summary>
        private const int FilePollIntervalMs = 250;
        /// <summary>游戏写完文件后会短暂占用它，这是搬移的重试次数与每次等待的毫秒数</summary>
        private const int MoveRetries = 8;
        private const int MoveRetryDelayMs = 300;
        /// <summary>游戏截图目录里的文件模式：游戏的原生截帧固定写出 png</summary>
        private const string GameShotFilePattern = "mcp_*.png";
        /// <summary>临时目录里成品截图的文件模式</summary>
        private const string ResultFilePattern = "mcp_*.jpg";
        /// <summary>
        /// 本工具在游戏截图目录里留下的原图文件名（含扩展名），与 CreateShotFileName 起的名字一一对应。
        /// 游戏截图目录是玩家的目录，旧版本的工具和其他工具也往里写过 mcp_ 开头的文件，清理那里时只认这个格式
        /// </summary>
        private static readonly Regex OwnShotFileName = new(@"^mcp_[0-9]{8}_[0-9]{6}_[0-9]{3}(?:_.+)?\.png$", RegexOptions.Compiled);
        /// <summary>结果文件在临时目录里的保留时长（小时），过期后由下一次截图或快照落盘顺带清理</summary>
        internal const int FileRetentionHours = 48;
        /// <summary>日志前缀里用的工具名</summary>
        private const string ToolName = "take_screenshot";
        /// <summary>
        /// 游戏截图目录里的文件写出来多久算遗留（秒）。文件写出后不到一秒就会被搬走，搬移因为文件被占用而重试时也不超过三秒，
        /// 所以停留超过这个时间的，属于中途失败的截图
        /// </summary>
        private const int LeftoverMinAgeSec = 10;
        /// <summary>流程失败后隔多久在后台清理一次游戏截图目录（秒），给迟到的截帧留出落盘的时间</summary>
        private const int LeftoverSweepDelaySec = 30;
        /// <summary>
        /// 临时目录里的过期截图。成品是 jpg；png 是旧版本工具留下的成品和成品落盘后删除失败的中转文件，一并清理
        /// </summary>
        private static readonly FileCleanupRule[] ExpiredShotRules =
        {
            new(ScreenshotDir, ResultFilePattern, ToolName, "过期截图"),
            new(ScreenshotDir, GameShotFilePattern, ToolName, "过期截图"),
        };

        public static async Task<bool> WaitForFile(string path)
        {
            var deadline = DateTime.UtcNow.AddSeconds(FileWaitTimeoutSec);
            while (!File.Exists(path) && DateTime.UtcNow < deadline)
                await Task.Delay(FilePollIntervalMs).ConfigureAwait(false);

            if (File.Exists(path)) return true;
            McpLog.Warn($"[take_screenshot] 等待 {FileWaitTimeoutSec} 秒后仍未出现截图文件: {path}");
            return false;
        }

        /// <summary>游戏写完文件后会短暂占用它，占用期间重试</summary>
        public static void MoveIntoPlace(string source, string target)
        {
            Directory.CreateDirectory(ScreenshotDir);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(source, target, overwrite: true);
                    return;
                }
                catch (IOException ex) when (attempt < MoveRetries)
                {
                    McpLog.Warn($"[take_screenshot] 截图文件尚未释放，将重试移动（第 {attempt + 1} 次）: {ex}");
                    Thread.Sleep(MoveRetryDelayMs);
                }
            }
        }

        /// <summary>
        /// 截图流程失败时删掉游戏截图目录里的那一份，免得 mcp_ 开头的文件在玩家的截图目录里越积越多。
        /// 返回没删掉的原因，调用方把它写进报错；删掉了或本来就没有文件时返回 null。
        /// </summary>
        public static string? TryDiscard(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
                return null;
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[take_screenshot] 删除游戏截图目录里的残留文件失败（{path}）: {ex}");
                return $"截图文件未能清理，仍在 {path}";
            }
        }

        /// <summary>
        /// 删除临时目录里过了保留时长的截图。这里不按文件名格式再筛：临时目录是本工具自己的输出位置，
        /// 约定是结果文件只保留 FileRetentionHours 这么久，旧版本的工具留在那里的截图同样早该过期，筛掉就再没有机会清理
        /// </summary>
        public static void DeleteExpiredFiles()
        {
            foreach (var rule in ExpiredShotRules)
                rule.DeleteFilesOlderThan(DateTime.UtcNow.AddHours(-FileRetentionHours));
        }

        /// <summary>
        /// 后台线程：删除游戏截图目录里遗留的截图。游戏把截图先写在自己的目录里，正常情况下不到一秒就会被搬进临时目录，
        /// 留在那里的是中途失败的截图，例如等不到文件而放弃之后才写出来的那一张。
        /// 刚写出来的不动，它可能属于另一个正在进行的截图；只认本工具现在起的文件名，目录里别的文件不归这里管
        /// </summary>
        public static void DeleteLeftovers(string gameShotFolder)
        {
            new FileCleanupRule(gameShotFolder, GameShotFilePattern, ToolName, "游戏截图目录里的遗留文件", IsOwnShotFile)
                .DeleteFilesOlderThan(DateTime.UtcNow.AddSeconds(-LeftoverMinAgeSec));
        }

        private static bool IsOwnShotFile(string fileName)
        {
            return OwnShotFileName.IsMatch(fileName);
        }

        /// <summary>
        /// 后台线程：过一会儿再清理一次游戏截图目录。截帧命令如果恰好在流程放弃的那一刻才在主线程上执行，
        /// 文件要到那一帧结束才写出来，流程收尾的时候当场删不到
        /// </summary>
        public static void DeleteLeftoversLater(string gameShotFolder)
        {
            if (string.IsNullOrEmpty(gameShotFolder)) return;
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(LeftoverSweepDelaySec)).ConfigureAwait(false);
                DeleteLeftovers(gameShotFolder);
            });
        }
    }
}

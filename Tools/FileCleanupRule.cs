using System;
using System.IO;

namespace RimWorldMCP.Tools
{
    /// <summary>
    /// 一条清理规则：在一个目录里按文件名模式找出文件，删掉其中最后写入时间早于指定时间的。
    /// 截图的临时目录、游戏的截图目录和界面快照三处清理的做法相同，只是目录、文件名和日志标签不同，所以写成这一个类型。
    /// </summary>
    internal sealed class FileCleanupRule
    {
        private readonly string _folder;
        private readonly string _pattern;
        private readonly string _owner;
        private readonly string _description;
        private readonly Func<string, bool>? _isOwnFile;

        /// <summary>
        /// owner 是日志前缀里用的工具名，description 说明清理的是什么，两者拼进日志。
        /// isOwnFile 用来进一步限定哪些文件归这条规则管：传了它，文件名还要过得了它才算；不传时匹配 pattern 的文件都算
        /// </summary>
        public FileCleanupRule(string folder, string pattern, string owner, string description,
            Func<string, bool>? isOwnFile = null)
        {
            _folder = folder;
            _pattern = pattern;
            _owner = owner;
            _description = description;
            _isOwnFile = isOwnFile;
        }

        /// <summary>
        /// 删除最后写入时间早于 cutoff 的文件，不进子目录。
        /// 单个文件删不掉只记日志，不影响其余文件；枚举目录失败也只记日志
        /// </summary>
        public void DeleteFilesOlderThan(DateTime cutoff)
        {
            try
            {
                if (!Directory.Exists(_folder)) return;
                foreach (var file in Directory.GetFiles(_folder, _pattern))
                {
                    if (_isOwnFile != null && !_isOwnFile(Path.GetFileName(file))) continue;
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < cutoff)
                            File.Delete(file);
                    }
                    catch (Exception ex)
                    {
                        McpLog.Warn($"[{_owner}] 清理{_description}失败（{file}）: {ex}");
                    }
                }
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[{_owner}] 枚举{_description}失败（{_folder}）: {ex}");
            }
        }
    }
}

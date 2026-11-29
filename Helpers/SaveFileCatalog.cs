using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Verse;

namespace RimWorldMCP.Helpers
{
    /// <summary>一个存档文件的信息。</summary>
    internal readonly record struct SaveFileInfo(string Name, DateTime LastWriteTime, long SizeBytes);

    /// <summary>
    /// 存档文件的读取。目录位置与扩展名取自游戏自己的路径约定，不在本处写死。
    /// 注意 SavedGamesFolderPath 经游戏的 FolderUnderSaveData 取值，目录不存在时会被顺带创建，
    /// 因此这里并非纯只读；除这一次取路径外，其余只做文件系统读取，不依赖已加载的存档，主菜单下可用。
    /// </summary>
    internal static class SaveFileCatalog
    {
        private const string SaveFileSearchPattern = "*.rws";

        /// <summary>列出全部存档，最近保存的排在前面。</summary>
        internal static IReadOnlyList<SaveFileInfo> ListSaves()
        {
            var directory = GenFilePaths.SavedGamesFolderPath;
            return new DirectoryInfo(directory)
                .EnumerateFiles(SaveFileSearchPattern)
                .Select(file => new SaveFileInfo(
                    Path.GetFileNameWithoutExtension(file.Name),
                    file.LastWriteTime,
                    file.Length))
                .OrderByDescending(save => save.LastWriteTime)
                .ToList();
        }

        /// <summary>按存档名（不含扩展名）查找存档，区分大小写；找不到返回 null。</summary>
        internal static SaveFileInfo? FindByName(string saveName) =>
            ListSaves().FirstOrDefault(save => save.Name == saveName);
    }
}

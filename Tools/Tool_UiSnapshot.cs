using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using SimpleMspServer.Mcp;

namespace RimWorldMCP.Tools
{
    /// <summary>ui_snapshot 工具：按需捕获一帧 UI 并返回快照；输出过长时落盘并指引检索。捕获由 UiCaptureEngine 提供，文本格式由 UiSnapshotFormatter 提供。</summary>
    public class Tool_UiSnapshot : ITool, INoMapRequired, IReadOnlyTool, IAvailableInMainMenu
    {
        /// <summary>快照文件的存放目录，与截图共用。</summary>
        private static readonly string SnapshotDir = ScreenshotFiles.ScreenshotDir;
        /// <summary>历史快照的文件名模式。ui_snapshot_latest.txt 不在其中，清理时永远不会被删。</summary>
        private const string SnapshotFilePattern = "ui_snapshot_c*.txt";
        /// <summary>过期历史快照的清理规则：与截图在同一个目录、按同样的保留时长清理。</summary>
        private static readonly FileCleanupRule ExpiredSnapshots =
            new(SnapshotDir, SnapshotFilePattern, "ui_snapshot", "过期快照");

        public string Name => "ui_snapshot";

        public string Description =>
            "获取游戏内 UI 的无障碍树快照（对齐 browser_snapshot）：按需捕获一帧，枚举当前窗口的控件与文本，每行「[ref] 角色 文字 [状态]」，缩进表达层级。" +
            "角色：B=按钮 T=勾选框 S=滑动条 F=文本框 V=滚动区域 L=文本内容（消息框正文、列表行、描述）。图标按钮的悬停说明以「提示:」行给出。" +
            "控件 ref（如 c64@7，序号@快照代次）供 ui_click / ui_set_value 使用，从快照原样复制；界面结构变化后台次加一，旧 ref 失效，需重新调用本工具。" +
            "默认不输出坐标，也不含窗口外的屏幕区域控件。window_index 只看指定窗口，可与 include_screen 同用（该窗口再加屏幕区域）。" +
            "屏幕区域控件（主菜单按钮、主标签栏、警报条）在主菜单下可用 ui_click 操作，存档中仅枚举。" +
            "超大界面超出内联上限时，完整快照写入本地文件并返回路径，可直接检索。";

        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                window_index = new { type = "integer", description = "只看指定窗口（编号来自本工具输出的 窗口 [i] 行），默认全部窗口" },
                include_screen = new { type = "boolean", description = "是否连同窗口外的屏幕区域控件（主菜单按钮、主标签栏、警报等）一起输出，默认 false；与 window_index 可同用" },
                include_rects = new { type = "boolean", description = "是否输出每个控件的屏幕矩形坐标，默认 false（点击与设值靠 ref，不需要坐标）" }
            }
        });

        public async Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            var (options, windowIndex, optionsError) = ParseOptions(args);
            if (optionsError != null)
                return ToolResult.Error(optionsError);

            var (session, error) = await UiCaptureEngine.CaptureAsync();
            if (session == null)
                return ToolResult.Error(error);

            // 编号越界单独说明：直接输出「没有匹配的控件」会让人以为窗口里是空的
            if (windowIndex.HasValue && windowIndex.Value >= session.Windows.Count)
                return ToolResult.Error(DescribeMissingWindow(session, windowIndex.Value));

            var full = UiSnapshotFormatter.FormatSnapshot(session, options);
            if (full.Length <= UiSnapshotFormatter.InlineCharLimit)
                return ToolResult.Success(full);

            return SuccessWithSnapshotFile(session, full, options);
        }

        /// <summary>读取输出选项。参数存在但类型不对时直接报错，不按默认值全量输出——那会把一次小查询变成几千行。</summary>
        private static (UiSnapshotFormatter.SnapshotOptions Options, int? WindowIndex, string? Error) ParseOptions(JsonElement? args)
        {
            var options = new UiSnapshotFormatter.SnapshotOptions();
            if (!args.HasValue) return (options, null, null);

            var a = args.Value;
            int? windowIndex = null;
            if (a.TryGetProperty("window_index", out var jWin))
            {
                if (jWin.ValueKind != JsonValueKind.Number || !jWin.TryGetInt32(out var wi) || wi < 0)
                    return (options, null, $"参数 window_index 需要非负整数（窗口编号，来自本工具输出的「窗口 [i]」行），收到: {jWin.ToString()}");
                windowIndex = wi;
                options.Windows = new SortedSet<int> { wi };
            }
            if (a.TryGetProperty("include_screen", out var jScreen))
            {
                if (jScreen.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return (options, null, $"参数 include_screen 需要布尔值（true/false），收到: {jScreen.ToString()}");
                options.IncludeScreen = jScreen.ValueKind == JsonValueKind.True;
            }
            if (a.TryGetProperty("include_rects", out var jRects))
            {
                if (jRects.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return (options, null, $"参数 include_rects 需要布尔值（true/false），收到: {jRects.ToString()}");
                options.IncludeRects = jRects.ValueKind == JsonValueKind.True;
            }
            return (options, windowIndex, null);
        }

        private static string DescribeMissingWindow(UiCaptureSession session, int windowIndex)
        {
            if (session.Windows.Count == 0)
                return $"窗口 [{windowIndex}] 不存在，当前没有打开的窗口。";
            var existing = string.Join("、", session.Windows.Select(w => $"[{w.Index}] {w.TypeName}"));
            return $"窗口 [{windowIndex}] 不存在，当前共 {session.Windows.Count} 个窗口：{existing}。";
        }

        /// <summary>输出过长时：完整快照落盘，内联返回按行截断的头部、逐窗口统计与检索指引。</summary>
        private static ToolResult SuccessWithSnapshotFile(UiCaptureSession session, string full, UiSnapshotFormatter.SnapshotOptions options)
        {
            Directory.CreateDirectory(SnapshotDir);
            // 落盘时顺带清理过期的历史快照：与截图在同一个目录、按同样的保留时长清理，清理的方法也共用
            ExpiredSnapshots.DeleteFilesOlderThan(DateTime.UtcNow.AddHours(-ScreenshotFiles.FileRetentionHours));
            var path = Path.Combine(SnapshotDir, $"ui_snapshot_c{session.CaptureId}.txt");
            File.WriteAllText(path, full);
            File.WriteAllText(Path.Combine(SnapshotDir, "ui_snapshot_latest.txt"), full);

            var tail = new StringBuilder(UiSnapshotFormatter.CutAtLineBoundary(full, UiSnapshotFormatter.InlineCharLimit));
            tail.AppendLine("…已截断（完整快照已写入文件，可直接检索，无需重新快照）");
            AppendWindowStats(tail, session, options);
            tail.AppendLine($"完整快照已写入: {path}");
            tail.AppendLine($"检索示例: Select-String \"要找的文字\" \"{path}\"");
            return ToolResult.Success(tail.ToString());
        }

        /// <summary>逐窗口统计控件数量与类型分布，作为截断后的「剩余地图」。</summary>
        private static void AppendWindowStats(StringBuilder sb, UiCaptureSession session, UiSnapshotFormatter.SnapshotOptions options)
        {
            var stats = new SortedDictionary<int, Dictionary<UiControlKind, int>>();
            foreach (var c in session.Controls)
            {
                if (!UiSnapshotFormatter.ShouldInclude(c, options)) continue;
                if (!stats.TryGetValue(c.WindowIndex, out var byKind))
                    stats[c.WindowIndex] = byKind = new Dictionary<UiControlKind, int>();
                byKind[c.Kind] = byKind.GetValueOrDefault(c.Kind) + 1;
            }

            foreach (var kv in stats)
            {
                var detail = string.Join(" / ", kv.Value.OrderBy(p => p.Key).Select(p => $"{UiSnapshotFormatter.Mark(p.Key)} {p.Value}"));
                var count = kv.Value.Values.Sum();
                if (kv.Key >= 0 && kv.Key < session.Windows.Count)
                {
                    var w = session.Windows[kv.Key];
                    sb.AppendLine($"窗口 [{w.Index}] {w.TypeName}：{count} 个控件（{detail}）| 过滤单窗口: window_index={w.Index}");
                }
                else
                {
                    sb.AppendLine($"屏幕区域：{count} 个控件（{detail}）");
                }
            }
        }

        public (int minX, int minZ, int maxX, int maxZ)? GetTargetRange(JsonElement? args) => null;
    }
}

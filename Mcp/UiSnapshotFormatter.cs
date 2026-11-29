using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace SimpleMspServer.Mcp
{
    /// <summary>
    /// 快照文本的输出口径。筛选、格式化、截断与结构签名都是只读的纯函数，不访问游戏状态；
    /// ui_snapshot、操作后回读与失败时附带的清单共用这一份格式。
    /// </summary>
    internal static class UiSnapshotFormatter
    {
        /// <summary>内联返回的字符上限，与 Claude Code 单次工具输出的上限同量级；超出的部分由调用方落盘或截断。</summary>
        internal const int InlineCharLimit = 28000;
        /// <summary>控件标题（按钮、勾选框、滑动条自身的文字）的截断长度。标题只用来辨认控件，同屏控件靠 40 字以内的文字加位置就能区分；更长的说明另有文本内容行与悬停说明。</summary>
        internal const int MaxTitleLength = 40;
        /// <summary>文本内容行的截断长度。消息框正文、描述要读得通顺，所以放宽到 400 字。</summary>
        internal const int MaxContentTextLength = 400;
        /// <summary>滚动偏移离顶端或底端不超过这个值（像素）就算已到端，避免把浮点尾差显示成「中部」。</summary>
        private const float ScrollEdgeEpsilon = 0.01f;
        /// <summary>每级嵌套缩进的空格数，与 Playwright browser_snapshot 的缩进口径一致。</summary>
        private const int IndentSpacesPerLevel = 2;
        /// <summary>回读里「新增悬停说明」一行最多列出的条数。这一行只为让模型知道有哪些新说明，再多就该调用 ui_snapshot 去看。</summary>
        private const int MaxNewTooltipEntries = 5;
        /// <summary>回读里每条悬停说明预览的截断长度。预览只需让模型认出控件，认不出再去看完整说明。</summary>
        private const int MaxTooltipPreviewLength = 20;

        /// <summary>快照的输出范围与格式选项；各字段都只影响输出什么，不影响捕获什么。</summary>
        internal sealed class SnapshotOptions
        {
            /// <summary>只输出这些窗口序号里的控件；为 null 表示全部窗口。</summary>
            public IReadOnlySet<int>? Windows;
            /// <summary>是否连同窗口外的屏幕区域控件（主标签栏、警报条、主菜单按钮）一起输出。</summary>
            public bool IncludeScreen;
            /// <summary>是否输出每个控件的屏幕矩形坐标。</summary>
            public bool IncludeRects;
            /// <summary>是否输出悬停说明行。操作后回读关掉它：说明原文往往很长，随每次操作重复输出是纯开销。</summary>
            public bool IncludeTooltips = true;
        }

        /// <summary>
        /// 控件是否纳入输出：屏幕区域控件只看 IncludeScreen（指定了窗口时它表示「该窗口再加屏幕区域」）；
        /// 其余控件在没有指定窗口时全部输出，指定了就只输出列出的窗口。
        /// </summary>
        internal static bool ShouldInclude(UiControlInfo c, SnapshotOptions options)
        {
            if (c.WindowIndex < 0) return options.IncludeScreen;
            return options.Windows == null || options.Windows.Contains(c.WindowIndex);
        }

        /// <summary>
        /// 渲染一份快照文本（ui_snapshot 与操作后回读共用的唯一格式）。对齐 Chrome DevTools 与 Playwright 的快照约定：
        /// 每个控件一行「ref 角色 文字 状态」，用缩进表达层级，默认不输出矩形坐标（点击与设值靠 ref，不靠坐标）。
        /// </summary>
        internal static string FormatSnapshot(UiCaptureSession session, SnapshotOptions options)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"UI 快照 capture={session.CaptureId}");
            if (session.Truncated)
                sb.AppendLine("注意：这份快照可能缺了一部分。界面绘制进行到一半时有代码调用了 Event.current.Use()，排在它后面的控件没有录入（通常是某个窗口或 Mod 的绘制写法所致）。");
            if (session.HookWarning != null)
                sb.AppendLine(session.HookWarning);

            int lastWindowIndex = int.MinValue;
            bool any = false;
            foreach (var c in session.Controls)
            {
                if (!ShouldInclude(c, options)) continue;
                any = true;
                if (c.WindowIndex != lastWindowIndex)
                {
                    AppendWindowHeader(sb, session, c.WindowIndex, options.IncludeRects);
                    lastWindowIndex = c.WindowIndex;
                }
                AppendControlLine(sb, session, c, options);
            }
            if (!any) sb.Append("(没有匹配的控件。当前无打开窗口或窗口内无标准控件)");

            return sb.ToString().TrimEnd();
        }

        /// <summary>输出窗口标题行；序号越界或为 -1（窗口外的屏幕区域）时输出屏幕区域标题。</summary>
        private static void AppendWindowHeader(StringBuilder sb, UiCaptureSession session, int windowIndex, bool includeRects)
        {
            if (windowIndex < 0 || windowIndex >= session.Windows.Count)
            {
                sb.AppendLine("屏幕区域（窗口外控件）");
                return;
            }
            var w = session.Windows[windowIndex];
            var rectPart = includeRects ? $" ({F(w.Rect.x)},{F(w.Rect.y)},{F(w.Rect.width)},{F(w.Rect.height)})" : "";
            sb.AppendLine($"窗口 [{w.Index}] {w.TypeName}{rectPart} layer={w.Layer}");
        }

        /// <summary>输出一个控件的行；输出悬停说明时，在其下再缩进一级输出说明行。</summary>
        private static void AppendControlLine(StringBuilder sb, UiCaptureSession session, UiControlInfo c, SnapshotOptions options)
        {
            int depth = IndentDepth(c);
            sb.AppendLine(new string(' ', depth * IndentSpacesPerLevel) + FormatControl(session, c, options.IncludeRects));
            if (options.IncludeTooltips && c.Tooltip.Length > 0)
                sb.AppendLine(new string(' ', (depth + 1) * IndentSpacesPerLevel) + "提示: " + c.Tooltip);
        }

        /// <summary>控件的缩进级数：窗口下为 1，每嵌套一层滚动区加 1。</summary>
        private static int IndentDepth(UiControlInfo c) => 1 + c.Depth;

        /// <summary>控件类型在快照里用的单字母角色标记，是全项目唯一的角色字母来源。</summary>
        internal static char Mark(UiControlKind kind) => kind switch
        {
            UiControlKind.Button => 'B',
            UiControlKind.Toggle => 'T',
            UiControlKind.Slider => 'S',
            UiControlKind.TextField => 'F',
            UiControlKind.ScrollView => 'V',
            UiControlKind.Label => 'L',
            _ => '?'
        };

        private static string FormatControl(UiCaptureSession session, UiControlInfo c, bool includeRects)
        {
            var sb = new StringBuilder();
            sb.Append($"[c{c.Index}@{session.Epoch}] {Mark(c.Kind)}");
            if (c.Text.Length > 0) sb.Append(' ').Append(c.Text);
            switch (c.Kind)
            {
                case UiControlKind.Toggle:
                    sb.Append($" [当前:{(c.BoolValue ? "是" : "否")}]");
                    break;
                case UiControlKind.Slider:
                    sb.Append($" [当前:{F(c.FloatValue)} 范围:{F(c.Range.TrueMin)}~{F(c.Range.TrueMax)}]");
                    break;
                case UiControlKind.TextField:
                    sb.Append($" [当前:\"{c.StringValue}\"]");
                    break;
                case UiControlKind.ScrollView:
                {
                    float maxY = Math.Max(0f, c.ViewRect.height - c.Rect.height);
                    // 只给状态词不给原始偏移：模型需要知道「还能不能往下滚」，不需要像素数
                    string pos = maxY <= ScrollEdgeEpsilon ? "无滚动"
                        : c.VecValue.y <= ScrollEdgeEpsilon ? "位于顶部"
                        : c.VecValue.y >= maxY - ScrollEdgeEpsilon ? "位于底部"
                        : "中部";
                    sb.Append($" [{pos}]");
                    break;
                }
            }
            if (includeRects) sb.Append($" ({F(c.Rect.x)},{F(c.Rect.y)},{F(c.Rect.width)},{F(c.Rect.height)})");
            if (c.Obscured) sb.Append(" (不可操作)");
            return sb.ToString();
        }

        /// <summary>
        /// 快照的结构签名：窗口清单，加上每个控件按顺序的所属窗口、角色、矩形与标题文字。
        /// 当前值、取值范围和文本内容行的文字不计入——它们变了，控件还是原来那些，ref 不必作废。
        /// 两次成稿的签名相同，就说明同一个序号指的是同一个控件。
        /// </summary>
        internal static string StructureSignature(UiCaptureSession session)
        {
            var sb = new StringBuilder();
            foreach (var w in session.Windows)
                sb.Append(w.Layer).Append(' ').Append(w.TypeName).Append('\n');
            foreach (var c in session.Controls)
            {
                sb.Append(c.WindowIndex).Append(' ').Append((int)c.Kind).Append(' ')
                  .Append(c.Rect.x.ToString("R", CultureInfo.InvariantCulture)).Append(' ')
                  .Append(c.Rect.y.ToString("R", CultureInfo.InvariantCulture)).Append(' ')
                  .Append(c.Rect.width.ToString("R", CultureInfo.InvariantCulture)).Append(' ')
                  .Append(c.Rect.height.ToString("R", CultureInfo.InvariantCulture));
                if (c.Kind != UiControlKind.Label) sb.Append(' ').Append(c.Text);
                sb.Append('\n');
            }
            return sb.ToString();
        }

        /// <summary>
        /// 回读里新出现的悬停说明：after 里有、before 里没有的说明文字，只列 ref 与说明的首行。
        /// 目的是让模型认出新出现的图标按钮；完整原文留给 ui_snapshot，所以条数与每条长度都设上限。
        /// </summary>
        internal static string FormatNewTooltipLine(UiCaptureSession before, UiCaptureSession after, SnapshotOptions scope)
        {
            var known = new HashSet<string>();
            foreach (var c in before.Controls)
            {
                if (c.Tooltip.Length > 0) known.Add(c.Tooltip);
            }

            var fresh = new List<UiControlInfo>();
            foreach (var c in after.Controls)
            {
                if (c.Tooltip.Length > 0 && !known.Contains(c.Tooltip) && ShouldInclude(c, scope)) fresh.Add(c);
            }
            if (fresh.Count == 0) return "";

            var shown = fresh.Take(MaxNewTooltipEntries)
                .Select(c => $"[c{c.Index}@{after.Epoch}] {FirstLine(c.Tooltip, MaxTooltipPreviewLength)}");
            string rest = fresh.Count > MaxNewTooltipEntries ? $"；等共 {fresh.Count} 条" : "";
            return $"新增悬停说明：{string.Join("；", shown)}{rest}（完整内容用 ui_snapshot 查看）";
        }

        /// <summary>取文本的第一行并截断，用于悬停说明的预览。</summary>
        private static string FirstLine(string text, int max)
        {
            int end = text.IndexOf('\n');
            return Truncate((end < 0 ? text : text.Substring(0, end)).Trim(), max);
        }

        /// <summary>超出 max 的文本截到 max 并加省略号；空文本归一成空串。</summary>
        internal static string Truncate(string text, int max)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Length <= max ? text : text.Substring(0, max) + "…";
        }

        /// <summary>截取到指定长度，并在最后一个换行处收尾，保证不把一行切成两半。</summary>
        internal static string CutAtLineBoundary(string text, int max)
        {
            if (text.Length <= max) return text;
            var cut = text.Substring(0, max);
            int lastNl = cut.LastIndexOf('\n');
            return lastNl > 0 ? cut.Substring(0, lastNl + 1) : cut;
        }

        private static string F(float v) => v.ToString("0.##", CultureInfo.InvariantCulture);
    }
}

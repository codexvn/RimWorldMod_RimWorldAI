using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using RimWorldMCP;
using SimpleMspServer.Mcp;
using Verse;

namespace RimWorldMCP.Tools
{
    /// <summary>ui_click 与 ui_set_value 共用的操作流程：解析 ref、定位控件、自动暂停、武装覆盖、回读结果；捕获、核对与触发本身由 UiCaptureEngine 提供。</summary>
    internal static class UiInteraction
    {
        /// <summary>
        /// 一次操作在主线程上准备好的内容：目标清单、解析 ref 时所依据的快照，以及是否由本工具执行了自动暂停。Error 非空表示准备失败。
        /// 目标与快照里带着窗口实例，只在主线程上访问（准备目标、引擎的核对与触发、回读范围的确定）；
        /// await 之后的代码在 HTTP 线程上，只用其中的序号、角色、结果与类型名。
        /// </summary>
        internal sealed class Preparation
        {
            public List<UiOverrideTarget> Targets = new();
            public UiCaptureSession Basis = null!;
            /// <summary>本工具是否真的把游戏暂停了：这是暂停调用之后读回的实际状态，不是「尝试过」。</summary>
            public bool Paused;
            /// <summary>
            /// 本工具尝试过自动暂停。游戏可能拒绝这次调用（读档或开局后约 0.5 秒的淡入期间玩家还没有控制权，
            /// TickManager.Pause 被静默忽略），此时 Paused 为假，结果里必须写明真实状态。
            /// </summary>
            public bool PauseAttempted;
            public string? Error;
        }

        /// <summary>解析 ui_click 的 ref 参数（如 c64@7）为单个控件引用；点击没有批量语义，只认单个 ref。</summary>
        internal static (UiRef Ref, string? Error) ParseRef(JsonElement args)
        {
            if (!args.TryGetProperty("ref", out var jRef)) return (default, "缺少必填参数: ref");
            return ParseOneRef(jRef);
        }

        /// <summary>
        /// 解析 ui_set_value 的 ref 或 refs 参数为控件引用列表（refs 用于同值批量设置），ref 来自快照输出原样复制。
        /// 同一个引用重复出现只算一个：界面一遍只绘制一次控件，重复的目标没有第二份含义，留着只会让第二个永远等不到命中。
        /// </summary>
        internal static (List<UiRef> Refs, string? Error) ParseRefs(JsonElement args)
        {
            var refs = new List<UiRef>();
            if (args.TryGetProperty("ref", out var single))
            {
                var (r, error) = ParseOneRef(single);
                if (error != null) return (refs, error);
                refs.Add(r);
            }
            else if (args.TryGetProperty("refs", out var many))
            {
                if (many.ValueKind != JsonValueKind.Array)
                    return (refs, $"refs 需要是字符串数组，收到: {many.ToString()}");
                foreach (var item in many.EnumerateArray())
                {
                    var (r, error) = ParseOneRef(item);
                    if (error != null) return (refs, error);
                    if (!refs.Contains(r)) refs.Add(r);
                }
            }
            return (refs, refs.Count > 0 ? null : "缺少必填参数: ref 或 refs");
        }

        /// <summary>
        /// 解析单个 ref（如 c64@7）：@ 之前是快照内的控件序号，@ 之后是快照代次，外面带的方括号一并去掉。
        /// 缺少代次的 ref 无从判断它属于哪一份快照，所以报错，不按「最新快照」去猜——猜错的后果是静默点到别的控件。
        /// </summary>
        private static (UiRef Ref, string? Error) ParseOneRef(JsonElement item)
        {
            string raw = (item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString())?.Trim() ?? "";
            string shown = raw.Length > 0 ? raw : item.ToString();
            raw = raw.Trim('[', ']').Trim();
            if (raw.Length > 0 && char.ToLowerInvariant(raw[0]) == 'c') raw = raw.Substring(1);
            int at = raw.IndexOf('@');
            if (at <= 0 || !int.TryParse(raw.AsSpan(0, at), out var index) || index < 0
                || !int.TryParse(raw.AsSpan(at + 1), out var epoch) || epoch < 0)
            {
                string reason = at < 0 ? "缺少代次后缀" : "无法解析";
                return (default, $"ref \"{shown}\" {reason}，应为 ui_snapshot 输出里的完整控件标识（如 c64@7），请从最新快照原样复制。");
            }
            return (new UiRef(index, epoch), null);
        }

        /// <summary>
        /// 主线程调用：把 ref 解析成操作目标并解析 value。ref 的代次必须与最新快照一致，否则按过期处理。
        /// 游戏在存档中且未暂停时自动暂停：界面静止，快照与触发之间控件的位置才不变；主菜单下没有时钟，不存在暂停。
        /// </summary>
        internal static Preparation PrepareTargets(List<UiRef> refs, JsonElement? value)
        {
            var prep = new Preparation();
            var session = UiCaptureEngine.LatestSession;
            if (session == null || session.Controls.Count == 0)
            {
                prep.Error = "没有可用的控件清单，请先调用 ui_snapshot。";
                return prep;
            }
            prep.Basis = session;

            foreach (var r in refs)
            {
                if (r.Epoch != session.Epoch)
                {
                    prep.Error = $"ref [{r}] 已过期：界面自那份快照之后已经变化（当前快照代次为 {session.Epoch}），请重新调用 ui_snapshot。";
                    return prep;
                }
                var c = session.Controls.FirstOrDefault(x => x.Index == r.Index);
                if (c == null)
                {
                    prep.Error = $"ref [{r}] 不在最新控件清单（代次 {session.Epoch}）中，请重新调用 ui_snapshot 后从输出里复制 ref。";
                    return prep;
                }
                if (c.Obscured)
                {
                    prep.Error = $"控件 [{r}] 当前不可操作（被遮挡或已禁用）。";
                    return prep;
                }
                // 屏幕区域控件只在主菜单下可操作。存档里的主标签栏、检查面板会进入地图交互态（选中设计器后等待拖框），
                // 那不是一次点击能收尾的，交给对应的语义工具。
                if (c.Window == null && Current.Game != null)
                {
                    prep.Error = $"控件 [{r}] 是屏幕区域控件（主标签栏、警报条等），存档中仅枚举不操作，请改用对应的语义工具。";
                    return prep;
                }

                if (c.Kind == UiControlKind.Label)
                {
                    prep.Error = $"[{r}] 是文本内容，不可操作；请对按钮或设值类控件操作。";
                    return prep;
                }

                var target = new UiOverrideTarget
                {
                    Ref = r,
                    Kind = c.Kind,
                    Rect = c.Rect,
                    Window = c.Window,
                    Text = c.Text,
                    Ordinal = c.Ordinal
                };
                prep.Error = value.HasValue ? ParseValue(target, c, value.Value) : RequireButton(r, c);
                if (prep.Error != null) return prep;
                prep.Targets.Add(target);
            }

            var tickManager = Current.Game?.tickManager;
            if (tickManager != null && !tickManager.Paused)
            {
                // 自动暂停改变了游戏的运行状态，属于状态流转，留一条日志便于事后对照
                prep.PauseAttempted = true;
                tickManager.Pause();
                // 读回调用的实际结果再写回执。读档或开局后约 0.5 秒的淡入期间玩家还没有控制权，
                // TickManager.Pause 会被游戏静默忽略；此时无条件写「已自动暂停」就是失实的回执。
                prep.Paused = tickManager.Paused;
                if (prep.Paused)
                    McpLog.Info($"[UiCapture] 操作前游戏未暂停，已自动暂停 ids=[{string.Join(",", refs)}]");
                else
                    McpLog.Warn(
                        $"[UiCapture] 操作前游戏未暂停，尝试自动暂停未生效（游戏仍在运行，通常是读档或开局后的淡入期间）"
                        + $" ids=[{string.Join(",", refs)}]");
            }
            return prep;
        }

        /// <summary>ui_click 只对按钮生效：其他角色的控件点了只会把状态翻转或没有效果，各有专门的入口。</summary>
        private static string? RequireButton(UiRef r, UiControlInfo c) =>
            c.Kind == UiControlKind.Button ? null : $"控件 [{r}] 是{KindName(c.Kind)}，不是按钮；设值类控件请用 ui_set_value。";

        private static string? ParseValue(UiOverrideTarget target, UiControlInfo c, JsonElement v)
        {
            if (v.ValueKind == JsonValueKind.Null)
                return $"[{target.Ref}] 需要按控件类型给出 value（勾选框布尔值、滑动条数值、文本框字符串、滚动位置数值或 [x,y]），收到: null";
            switch (c.Kind)
            {
                case UiControlKind.Toggle:
                    if (v.ValueKind == JsonValueKind.True) target.NewBool = true;
                    else if (v.ValueKind == JsonValueKind.False) target.NewBool = false;
                    else if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var b)) target.NewBool = b != 0;
                    else return $"勾选框需要布尔值（true/false），收到: {v.ToString()}";
                    break;
                case UiControlKind.Slider:
                    if (!TryNumber(v, out var number)) return $"滑动条需要数值，收到: {v.ToString()}";
                    target.NewFloat = (float)Math.Clamp(number, c.Range.TrueMin, c.Range.TrueMax);
                    break;
                case UiControlKind.TextField:
                    target.NewString = v.ToString() ?? "";
                    break;
                case UiControlKind.ScrollView:
                    return ParseScrollValue(target, c, v);
                default:
                    return $"控件 [{target.Ref}] 是按钮，不支持设值；请用 ui_click。";
            }
            return null;
        }

        /// <summary>滚动位置接受三种写法：数值（只改纵向位置）、[x,y] 数组、{x,y} 对象。元素不是数值时给中文错误，不让 JSON 解析器抛英文异常。</summary>
        private static string? ParseScrollValue(UiOverrideTarget target, UiControlInfo c, JsonElement v)
        {
            switch (v.ValueKind)
            {
                case JsonValueKind.Number when TryNumber(v, out var y):
                    target.NewVector = new UnityEngine.Vector2(c.VecValue.x, (float)y);
                    return null;
                case JsonValueKind.Array when v.GetArrayLength() == 2 && TryNumber(v[0], out var x) && TryNumber(v[1], out var y2):
                    target.NewVector = new UnityEngine.Vector2((float)x, (float)y2);
                    return null;
                case JsonValueKind.Object when v.TryGetProperty("x", out var jx) && v.TryGetProperty("y", out var jy)
                        && TryNumber(jx, out var ox) && TryNumber(jy, out var oy):
                    target.NewVector = new UnityEngine.Vector2((float)ox, (float)oy);
                    return null;
                default:
                    return $"滚动位置需要数值（纵向位置）或 [x,y] 或 {{x,y}}，收到: {v.ToString()}";
            }
        }

        /// <summary>按原文解析 JSON 数值，溢出成无穷大的也算失败；走原文而不走 GetDouble，是为了任何输入都不抛异常。</summary>
        private static bool TryNumber(JsonElement e, out double value)
        {
            value = 0;
            return e.ValueKind == JsonValueKind.Number
                && double.TryParse(e.GetRawText(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                && double.IsFinite(value);
        }

        private static string KindName(UiControlKind kind)
        {
            return kind switch
            {
                UiControlKind.Toggle => "勾选框",
                UiControlKind.Slider => "滑动条",
                UiControlKind.TextField => "文本框",
                UiControlKind.ScrollView => "滚动区域",
                _ => "按钮"
            };
        }

        /// <summary>
        /// 武装覆盖并等待结果，随后回读受影响的界面。写操作留痕：成功 Info、失败 Warn，都带 paused 键。
        /// 回读只输出目标所在的窗口与操作后新出现的窗口，并且不重复输出悬停说明：常驻的后台窗口几乎不变，
        /// 说明原文又往往很长，每次操作都带上是纯开销。
        /// </summary>
        internal static async Task<ToolResult> ExecuteOverrideAsync(Preparation prep, string verb)
        {
            var targets = prep.Targets;
            var ids = string.Join(",", targets.Select(t => t.Ref));
            var kinds = string.Join("/", targets.Select(t => t.Kind));
            var result = await UiCaptureEngine.OverrideAsync(targets);
            bool completed = result.Status == UiOverrideStatus.Completed;
            var changed = targets.Where(t => t.Outcome == UiOverrideOutcome.Changed).ToList();
            if (completed)
                McpLog.Info($"[UiCapture] {verb} 成功: ids=[{ids}] kinds=[{kinds}] paused={prep.Paused} 已触发={changed.Count} 原值={targets.Count - changed.Count}");
            else
                McpLog.Warn($"[UiCapture] {verb} 失败: ids=[{ids}] kinds=[{kinds}] paused={prep.Paused} 已触发={changed.Count} 原因: {result.Message}");

            // 忙、超时、帧结算异常这三种结束方式没有统一的结算帧，但先触发的目标可能已经生效，
            // 自动暂停也已经发生。直接丢掉这两项，调用方会重做已经生效的操作，也看不到游戏状态被谁改过。
            if (result.Status is UiOverrideStatus.Busy or UiOverrideStatus.Timeout or UiOverrideStatus.Failed)
            {
                var early = new StringBuilder();
                if (changed.Count > 0) early.AppendLine($"已生效：{string.Join("、", changed.Select(t => t.Ref))}。");
                early.AppendLine(result.Message);
                var earlyPause = PauseNotice(prep);
                if (earlyPause != null) early.AppendLine(earlyPause);
                return ToolResult.Error(early.ToString().TrimEnd());
            }

            var text = new StringBuilder();
            if (completed)
            {
                text.AppendLine(DescribeCompletion(verb, targets, changed));
            }
            else
            {
                // 部分目标已经生效时必须点名，调用方才知道哪些不需要重做
                if (changed.Count > 0) text.AppendLine($"已生效：{string.Join("、", changed.Select(t => t.Ref))}。");
                text.AppendLine(result.Message);
            }
            var pauseNotice = PauseNotice(prep);
            if (pauseNotice != null) text.AppendLine(pauseNotice);
            text.AppendLine();
            text.AppendLine(completed ? "受影响窗口最新状态：" : "相关窗口当前状态：");
            text.Append(await ReadbackAsync(prep));
            return completed ? ToolResult.Success(text.ToString()) : ToolResult.Error(text.ToString());
        }

        /// <summary>
        /// 自动暂停的说明行：只有读回到游戏确实暂停时才声称已暂停；尝试过但被游戏拒绝时写明真实状态。
        /// 游戏在淡入期间拒绝暂停调用，这时声称已暂停与事实不符，调用方会误以为界面已经静止。
        /// </summary>
        private static string? PauseNotice(Preparation prep)
        {
            if (prep.Paused) return "（检测到游戏未暂停，已自动暂停）";
            if (prep.PauseAttempted) return "（检测到游戏未暂停，自动暂停未生效：游戏仍在运行，通常是读档或开局后的淡入期间）";
            return null;
        }

        /// <summary>按进展分述结果：「已触发」与「原本就是目标值、未做改动」分开说，调用方才知道哪些控件没有被碰过。</summary>
        private static string DescribeCompletion(string verb, List<UiOverrideTarget> targets, List<UiOverrideTarget> changed)
        {
            var unchanged = targets.Where(t => t.Outcome == UiOverrideOutcome.AlreadyAtValue).ToList();
            var parts = new List<string>(2);
            if (changed.Count > 0)
            {
                parts.Add(changed.Count == 1
                    ? $"{verb} [{changed[0].Ref}]"
                    : $"{verb}，共 {changed.Count} 个：{string.Join("、", changed.Select(t => t.Ref))}");
            }
            if (unchanged.Count > 0)
                parts.Add($"{unchanged.Count} 个控件原本就是目标值，未做改动：{string.Join("、", unchanged.Select(t => t.Ref))}");
            return string.Join("；", parts) + "。";
        }

        /// <summary>
        /// 回读的输出范围：要输出的窗口序号、是否连同屏幕区域、已关闭窗口的类型名。窗口实例只在主线程上比对一次（见 Resolve），
        /// 比对的结果都是序号与字符串；await 之后的格式化在 HTTP 线程上进行，不接触窗口实例。
        /// </summary>
        private sealed class ReadbackScope
        {
            private readonly Preparation _prep;
            internal readonly SortedSet<int> Windows = new();
            internal readonly List<string> ClosedWindows = new();
            internal bool IncludeScreen;

            internal ReadbackScope(Preparation prep) => _prep = prep;

            /// <summary>主线程调用：按操作之后的那份快照确定输出范围——目标所在的窗口、操作后新打开的窗口，以及已经关闭的窗口。</summary>
            internal void Resolve(UiCaptureSession session)
            {
                foreach (var t in _prep.Targets)
                {
                    if (t.Window == null) IncludeScreen = true;
                    else
                    {
                        int index = session.IndexOfWindow(t.Window);
                        if (index >= 0) Windows.Add(index);
                    }
                }
                foreach (var w in session.Windows)
                {
                    if (_prep.Basis.IndexOfWindow(w.Window) < 0) Windows.Add(w.Index);
                }
                foreach (var w in _prep.Basis.Windows)
                {
                    if (session.IndexOfWindow(w.Window) < 0) ClosedWindows.Add(w.TypeName);
                }
            }
        }

        /// <summary>
        /// 回读：再捕获一帧，只输出目标所在的窗口与操作后新出现的窗口（新窗口往往是这次操作最直接的结果，
        /// 例如点「选项」打开选项窗口），不输出悬停说明行，只把新出现的说明列成一行。
        /// 输出范围在捕获成稿之后的主线程回调里确定，之后的代码在 HTTP 线程上只用序号与字符串。
        /// </summary>
        private static async Task<string> ReadbackAsync(Preparation prep)
        {
            var scope = new ReadbackScope(prep);
            var (session, error) = await UiCaptureEngine.CaptureAsync(onCaptured: scope.Resolve);
            if (session == null) return "(操作后回读失败: " + error + ")";

            var options = new UiSnapshotFormatter.SnapshotOptions
            {
                Windows = scope.Windows,
                IncludeScreen = scope.IncludeScreen,
                IncludeTooltips = false
            };

            var sb = new StringBuilder();
            if (scope.Windows.Count == 0 && !scope.IncludeScreen)
            {
                sb.AppendLine("(操作对象所在的窗口已关闭，操作后没有新打开的窗口)");
            }
            else
            {
                string state = UiSnapshotFormatter.FormatSnapshot(session, options);
                if (state.Length > UiSnapshotFormatter.InlineCharLimit)
                    state = UiSnapshotFormatter.CutAtLineBoundary(state, UiSnapshotFormatter.InlineCharLimit)
                        + "…（状态过长已截断，完整内容用 ui_snapshot 查看）";
                sb.AppendLine(state);
            }

            if (scope.ClosedWindows.Count > 0) sb.AppendLine($"已关闭的窗口：{string.Join("、", scope.ClosedWindows)}");
            string tips = UiSnapshotFormatter.FormatNewTooltipLine(prep.Basis, session, options);
            if (tips.Length > 0) sb.AppendLine(tips);
            return sb.ToString().TrimEnd();
        }
    }
}

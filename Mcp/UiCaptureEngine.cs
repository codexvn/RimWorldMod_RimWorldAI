using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using RimWorldMCP;
using RimWorldMCP.Tools;
using UnityStubs.Rendering;
using UnityEngine;
using Verse;

namespace SimpleMspServer.Mcp
{
    /// <summary>
    /// UI 控件帧捕获/覆盖的会话状态机：武装、按遍结算、超时与完成通知。会话指一次捕获或一次操作从武装到结束的过程。
    /// 可变状态只在主线程读写：工具经 McpCommandQueue.DispatchAsync 武装，界面钩子在主线程的界面遍里录制与触发；
    /// 跨线程只经 TaskCompletionSource 传递结果。空闲时各收口点的开销是一次布尔判断。
    /// 录制现场在 UiCaptureFrame，覆盖匹配在 UiOverrideMatcher，快照文本在 UiSnapshotFormatter。
    /// </summary>
    internal static class UiCaptureEngine
    {
        /// <summary>
        /// 收口点的登记结果里对引擎自洽必需的两个信号：缺了任何一个，捕获与覆盖都等不到结算，只能等到超时，
        /// 所以由 Hook_UiCapture 登记后回报，引擎据此拒绝请求，而不是带着矛盾继续工作。
        /// 其余的收口点缺了只会少录或降级某一类控件：勾选框设定点缺失时设值报明确错误（见 ToggleApply），
        /// 其余缺失的情况随快照标题行向客户端披露（见 ReportHookRegistration），捕获照常进行。
        /// </summary>
        [Flags]
        internal enum HookPoint
        {
            None = 0,
            /// <summary>界面遍开始的信号（Root.OnGUI 前缀）。没有它，引擎认不出哪一遍是重绘遍，捕获与覆盖都永远等不到结算，只能等到超时。</summary>
            PassStart = 1,
            /// <summary>帧完成信号（GUI.ProcessPendingWindows 后缀）。没有它，捕获与覆盖都永远等不到结算，只能等到超时。</summary>
            PassEnd = 2,
            /// <summary>
            /// 可拖拽勾选框的设定点（Widgets.ToggleInvisibleDraggable 后缀）。没有它，可拖拽勾选框的设值会在触发时明确报不可用——
            /// 按下只会把状态翻转却无人认领，所以宁可不按，也不把翻转的结果当成未命中或已生效。
            /// </summary>
            ToggleApply = 4
        }

        private enum EngineState
        {
            Idle,
            /// <summary>已武装捕获：等一个画出了控件的 Repaint 遍。</summary>
            Capturing,
            /// <summary>已武装覆盖：先录一遍界面，核对目标控件与快照一致。</summary>
            Verifying,
            /// <summary>核对通过：在接下来的 Repaint 遍里触发目标。</summary>
            Firing
        }

        /// <summary>
        /// 武装后的最长等待（秒）。后台全速运行时一帧约 3 到 9 毫秒，500 毫秒足够等上百个界面遍；
        /// 超过它仍没有结果，说明游戏没有在绘制界面（加载中、卡住），继续等没有意义。
        /// </summary>
        private const float ArmTimeoutSeconds = 0.5f;
        /// <summary>
        /// 触发遍连续未命中的上限。界面一遍只绘制一次控件，目标在两个完整的 Repaint 遍里都没有经过收口点，
        /// 就不是「再等一帧」能命中的。
        /// </summary>
        private const int MaxMissedPasses = 2;
        /// <summary>
        /// 调用方等待结果的上限（毫秒）。它是武装超时（500 毫秒）之外的兜底，要给主线程命令排队留出余量：
        /// 游戏卡顿时命令要排队，过短会把本来能完成的请求误判成超时。
        /// </summary>
        private const int WaitTimeoutMs = 1500;

        private static EngineState _state = EngineState.Idle;
        private static float _armedAtRealtime;
        private static TaskCompletionSource<UiCaptureResult>? _captureTcs;
        private static TaskCompletionSource<UiOverrideResult>? _overrideTcs;
        /// <summary>本次捕获是否登记悬停说明。覆盖前的核对遍用不到说明，钩子据此连说明文字都不取。</summary>
        private static bool _captureTooltips;
        /// <summary>当前会话的录制现场：捕获与核对遍有，触发遍为 null。每个界面遍换一个新的，见 OnPassBoundary。</summary>
        private static UiCaptureFrame? _frame;
        /// <summary>本次捕获成稿之后、完成通知之前在主线程上执行的回调，见 CaptureAsync 的 onCaptured。</summary>
        private static Action<UiCaptureSession>? _onCaptured;
        /// <summary>当前覆盖操作的匹配现场：武装覆盖时创建，会话结束即丢弃。</summary>
        private static UiOverrideMatcher? _matcher;
        /// <summary>本遍是否是 Repaint 遍。触发遍的未命中计数只认重绘过的遍。</summary>
        private static bool _sawRepaintThisPass;
        /// <summary>
        /// 本遍开始时记下的「是否是重绘遍」，由 Root.OnGUI 的前缀写入，帧完成信号处只读它。不在结算时再读事件类型：
        /// 界面代码在遍中途调用 Event.current.Use() 会把事件的 type 与 rawType 一并改成 used，窗口只要这样写，每一遍重绘
        /// 都会被当成非重绘遍，捕获与核对永远等不到结算。默认不是重绘遍，遍的边界清零。
        /// </summary>
        private static bool _passIsRepaint;
        /// <summary>本遍开始时是重绘遍、结束时已经不是：遍里有界面代码调用了 Event.current.Use()，它之后的控件没有被登记。</summary>
        private static bool _passTruncated;
        /// <summary>
        /// 上一个界面遍的 Root.OnGUI 后缀之后，是否还没有等到帧完成信号。两个信号在正常情况下严格交替
        /// （Root.OnGUI 后缀在前，帧完成信号在后）；Root.OnGUI 后缀到来时它仍为 true，说明上一遍在窗口体绘制阶段中断了。
        /// </summary>
        private static bool _awaitingPassEnd;
        /// <summary>本遍的屏幕控件是否已经丢失（见 OnRootGuiReturned）。丢失了的遍不结算：缺了屏幕控件的半份记录交出去是静默的遗漏。</summary>
        private static bool _passIncomplete;
        /// <summary>本次会话里是否出现过帧完成信号没有来的遍。超时的文案据此区分「界面没有重绘」与「窗口绘制中断」。</summary>
        private static bool _passEndInterrupted;
        /// <summary>
        /// 本次捕获或操作里取值失败过的悬停说明（矩形与所属窗口）。捕获迟迟不能成稿时（例如界面还没画出任何控件），每个界面遍都会
        /// 重新登记一遍悬停说明，同一个出错的取值委托就会被逐遍调用、逐遍报告，一次超时能刷出上百行；记下失败过的，本次后面不再调用也不再报告。
        /// 只管到本次结束为止：失败可能是瞬时的，下一次捕获或操作会重新调用那个委托。
        /// </summary>
        private static readonly List<(Rect Rect, Window? Window)> _failedTips = new();
        /// <summary>成稿次数，给每份快照一个递增的编号。</summary>
        private static int _captureCounter;
        /// <summary>上一份成稿快照的结构签名；新快照与它相同就沿用原代次。</summary>
        private static string? _lastStructure;
        private static int _epoch;

        /// <summary>Hook 登记完成后回报的收口点。默认一项都没有：Hook 没有装上或没有回报时，引擎按不可用处理。</summary>
        internal static HookPoint HookPoints { get; set; }

        /// <summary>收口点登记结果的目标总数、成功数与失败的目标名，由 Hook_UiCapture 在登记结束后写入一次。</summary>
        private static int _hookTargetsTotal;
        private static int _hookTargetsInstalled;
        private static IReadOnlyList<string> _hookTargetsMissing = Array.Empty<string>();

        /// <summary>
        /// 收口点登记结果的回报，只应在 Hook_UiCapture 的静态构造函数里调用一次。缺失的目标名不为空时，
        /// 每份快照的标题行之后多一条披露行：除必需信号以外的收口点缺了不会让捕获失败，
        /// 只是某类控件少录或降级，客户端只能从这一行知道快照可能不完整。
        /// </summary>
        internal static void ReportHookRegistration(int total, int installed, IReadOnlyList<string> missingTargets)
        {
            _hookTargetsTotal = total;
            _hookTargetsInstalled = installed;
            _hookTargetsMissing = missingTargets;
        }

        /// <summary>最近一份成稿快照，是 ref 解析与过期判断的唯一依据。只在主线程读写。</summary>
        internal static UiCaptureSession? LatestSession { get; private set; }

        /// <summary>引擎是否正处于某个会话之中；界面钩子空闲时只做这一次判断。</summary>
        internal static bool Active => _state != EngineState.Idle;

        /// <summary>当前录制现场是否登记悬停说明；不在录制时为 false。悬停说明的取值委托是游戏本来不会在此刻调用的，用不到就不取。</summary>
        internal static bool WantsTooltips => _frame is { CapturesTooltips: true };

        // ============ 工具入口（HTTP 线程） ============

        /// <summary>武装一次捕获并等待成稿。captureTooltips 为 false 时不登记悬停说明。</summary>
        /// <remarks>
        /// onCaptured 在主线程上、成稿之后执行。需要拿窗口实例做比对的调用方（例如判断目标窗口实例是否还在窗口栈里、
        /// 在新快照里的序号是多少）在这个回调里把结果换算成序号一类的纯数据：await 之后的代码在 HTTP 线程上，
        /// 只使用这些纯数据，不接触窗口实例。
        /// </remarks>
        internal static async Task<(UiCaptureSession? Session, string Error)> CaptureAsync(bool captureTooltips = true,
            Action<UiCaptureSession>? onCaptured = null)
        {
            var pending = await McpCommandQueue.DispatchAsync(() => ArmCapture(captureTooltips, onCaptured));
            var result = await WaitAsync(pending, message => new UiCaptureResult { Error = message });
            return result.Session != null ? (result.Session, "") : (null, result.Error);
        }

        /// <summary>武装一次覆盖：先核对目标控件仍在界面上且与快照一致，核对通过才触发。</summary>
        internal static async Task<UiOverrideResult> OverrideAsync(IReadOnlyList<UiOverrideTarget> targets)
        {
            var pending = await McpCommandQueue.DispatchAsync(() => ArmOverride(targets));
            return await WaitAsync(pending, message => new UiOverrideResult
            {
                Status = UiOverrideStatus.Timeout,
                Message = message,
                Targets = targets
            });
        }

        /// <summary>
        /// 等待挂起的结果。超过 WaitTimeoutMs 仍未结算时按超时返回：正常情况下引擎的武装超时会先一步给出明确原因，
        /// 这里兜的是连 Root.OnGUI 都不再被调用、武装超时没有机会执行的情况。
        /// </summary>
        private static async Task<T> WaitAsync<T>(Task<T> pending, Func<string, T> onTimeout)
        {
            var done = await Task.WhenAny(pending, Task.Delay(WaitTimeoutMs));
            return done == pending ? await pending : onTimeout("等待 UI 帧超时（游戏可能正在加载或未渲染 UI）。");
        }

        private static Task<UiCaptureResult> ArmCapture(bool captureTooltips, Action<UiCaptureSession>? onCaptured)
        {
            if (_state != EngineState.Idle) ExpireIfStale();
            if (_state != EngineState.Idle)
                return Task.FromResult(new UiCaptureResult { Error = "UI 捕获引擎忙，请稍后重试。" });
            var missing = MissingHookPointMessage();
            if (missing != null)
                return Task.FromResult(new UiCaptureResult { Error = missing });
            BeginArm(EngineState.Capturing, captureTooltips);
            _onCaptured = onCaptured;
            _captureTcs = NewTcs<UiCaptureResult>();
            return _captureTcs.Task;
        }

        private static Task<UiOverrideResult> ArmOverride(IReadOnlyList<UiOverrideTarget> targets)
        {
            if (_state != EngineState.Idle) ExpireIfStale();
            if (_state != EngineState.Idle)
                return Task.FromResult(new UiOverrideResult
                {
                    Status = UiOverrideStatus.Busy,
                    Message = "UI 捕获引擎忙，请稍后重试。",
                    Targets = targets
                });
            var missing = MissingHookPointMessage();
            if (missing != null)
                return Task.FromResult(new UiOverrideResult
                {
                    Status = UiOverrideStatus.Unavailable,
                    Message = missing,
                    Targets = targets
                });
            BeginArm(EngineState.Verifying, captureTooltips: false);
            _overrideTcs = NewTcs<UiOverrideResult>();
            _matcher = new UiOverrideMatcher(targets, HookPoints.HasFlag(HookPoint.ToggleApply), CompleteOverride);
            return _overrideTcs.Task;
        }

        /// <summary>引擎自洽所依赖的收口点里缺了哪一个：返回它的后果说明；都在时返回 null。</summary>
        private static string? MissingHookPointMessage()
        {
            if (!HookPoints.HasFlag(HookPoint.PassStart)) return PassStartMissingMessage;
            if (!HookPoints.HasFlag(HookPoint.PassEnd)) return PassEndMissingMessage;
            return null;
        }

        private const string PassStartMissingMessage =
            "UI 捕获不可用：界面遍开始的信号补丁（Root.OnGUI 前缀）未能安装，认不出哪一遍是重绘遍，捕获与操作都无法结算。"
            + "缺失清单见启动日志里 Hook_UiCapture 的汇总。";

        private const string PassEndMissingMessage =
            "UI 捕获不可用：帧完成信号补丁（GUI.ProcessPendingWindows 后缀）未能安装，捕获与操作都无法结算。"
            + "缺失清单见启动日志里 Hook_UiCapture 的汇总。";

        private const string ToggleApplyMissingMessage =
            "勾选框的设定点补丁（Widgets.ToggleInvisibleDraggable 后缀）未能安装：按下去只会把状态翻转，无法设定为目标值，所以没有触发它。"
            + "缺失清单见启动日志里 Hook_UiCapture 的汇总";

        /// <summary>
        /// 引擎的结果一律在主线程的界面遍里交出。TaskCompletionSource 必须带 RunContinuationsAsynchronously：
        /// 默认选项下，等待方的续体会内联进游戏主线程的 OnGUI 调用栈，快照格式化与落盘就跑在游戏帧里。
        /// </summary>
        private static TaskCompletionSource<T> NewTcs<T>() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        // ============ 录制入口（主线程 OnGUI，只在 Repaint 遍被调用） ============
        // 每个入口只做两件事：记下本遍重绘了界面，把调用转给当前录制现场（UiCaptureFrame，那里有各收口点的来龙去脉）。
        // 触发遍没有录制现场，转交为空操作。

        /// <summary>当前正在绘制的窗口；窗口外（主标签栏、主菜单按钮等）为 null。</summary>
        private static Window? CurrentWindow() => Find.WindowStack?.currentlyDrawnWindow;

        /// <summary>
        /// 记下本遍重绘了界面。录制与触发入口只在 Repaint 遍被钩子调用，所以被调到一次就说明本遍确实重绘了。
        /// 触发遍里先做武装超时检查：帧信号里 Root.OnGUI 的后缀晚于屏幕控件的绘制，游戏卡顿之后恢复的第一遍，
        /// 会在任何帧信号之前就走到触发入口。不在这里拦，调用方已经收到「超时」，点击却照样发生。
        /// </summary>
        private static void MarkRepaint()
        {
            _sawRepaintThisPass = true;
            if (_state == EngineState.Firing) ExpireIfStale();
        }

        internal static void NoteLabel(Rect rect, string text)
        {
            MarkRepaint();
            _frame?.NoteLabel(rect, text);
        }

        /// <summary>Widgets.ButtonTextWorker 前缀：按钮文字直接来自参数，精确度高于 GUI.Label 矩形配对。</summary>
        internal static void NoteWidgetButtonLabel(Rect rect, string text)
        {
            MarkRepaint();
            _frame?.NoteWidgetButtonLabel(rect, text);
        }

        internal static void NoteInvisibleButton()
        {
            MarkRepaint();
            _frame?.NoteInvisibleButton();
        }

        internal static void MarkInvisibleButtonDrawn()
        {
            MarkRepaint();
            _frame?.MarkInvisibleButtonDrawn();
        }

        /// <summary>TooltipHandler.TipRegion 前缀登记的悬停提示（文字由 Hook 取好）。</summary>
        internal static void NoteTip(Rect rect, string text)
        {
            MarkRepaint();
            _frame?.NoteTip(rect, text);
        }

        /// <summary>这处悬停说明在本次捕获或操作里是否取值失败过。失败过的本次不再调用它的取值委托：委托是游戏本来不会在此刻调用的代码，能少调就少调。</summary>
        internal static bool IsFailedTip(Rect rect) => KnowsFailedTip(rect, CurrentWindow());

        /// <summary>
        /// 悬停说明取值失败（由 Hook 在捕获到异常后调用，details 是完整的异常链）。同一处提示在每次捕获或操作里只报告一次。
        /// </summary>
        internal static void ReportTipFailure(Rect rect, string details)
        {
            var window = CurrentWindow();
            if (KnowsFailedTip(rect, window)) return;
            _failedTips.Add((rect, window));
            McpLog.Warn(
                $"[UiCapture] 读取悬停提示失败，已跳过该条: rect=({rect.x},{rect.y},{rect.width},{rect.height}) "
                + $"window={(window != null ? window.GetType().Name : "屏幕区域")} {details}");
        }

        private static bool KnowsFailedTip(Rect rect, Window? window)
        {
            foreach (var (failedRect, failedWindow) in _failedTips)
            {
                if (ReferenceEquals(failedWindow, window) && failedRect == rect) return true;
            }
            return false;
        }

        internal static void NoteSliderLabel(string text)
        {
            MarkRepaint();
            _frame?.NoteSliderLabel(text);
        }

        internal static void RecordDraggableButton(Rect rect)
        {
            MarkRepaint();
            _frame?.RecordDraggableButton(rect);
        }

        internal static void NoteCheckboxLabel(string text)
        {
            MarkRepaint();
            _frame?.NoteCheckboxLabel(text);
        }

        internal static void ApplyCheckboxLabel(bool checkOn)
        {
            MarkRepaint();
            _frame?.ApplyCheckboxLabel(checkOn);
        }

        /// <summary>取用暂存的滑动条标签；不在录制时返回空串。</summary>
        internal static string TakeSliderLabel()
        {
            MarkRepaint();
            return _frame?.TakeSliderLabel() ?? "";
        }

        internal static void RecordButton(Rect position, string text, bool obscured)
        {
            MarkRepaint();
            _frame?.RecordButton(position, text, obscured);
        }

        internal static void UpgradeToToggle(Rect position, string text, bool value)
        {
            MarkRepaint();
            if (_state == EngineState.Firing)
            {
                // 触发遍没有录制现场，但这是一次真实的 Toggle 绘制收口（GUI.Toggle 的后缀）：
                // 这次调用在成稿里是 Toggle 记录而非 Button，把触发遍的绘制计数从 Button 组挪到 Toggle 组，
                // 让两组的计数都与快照里的同组序次同序（可拖拽设定点经 OnToggleDrawn 走同一个入口）。
                _matcher!.RetargetOccurrence(CurrentWindow(), position);
                return;
            }
            _frame?.UpgradeToToggle(position, text, value);
        }

        internal static void RecordSlider(Rect position, float value, FloatRange range, bool obscured, string text = "")
        {
            MarkRepaint();
            _frame?.RecordSlider(position, value, range, obscured, text);
        }

        internal static void RecordCheckbox(Rect rect, bool checkOn, bool inoperable)
        {
            MarkRepaint();
            _frame?.RecordCheckbox(rect, checkOn, inoperable);
        }

        internal static void RecordTextField(Rect position, string text, bool obscured)
        {
            MarkRepaint();
            _frame?.RecordTextField(position, text, obscured);
        }

        internal static void RecordScrollView(Rect position, Vector2 scrollPosition, Rect viewRect)
        {
            MarkRepaint();
            _frame?.RecordScrollView(position, scrollPosition, viewRect);
        }

        /// <summary>GUI.EndScrollView 后缀。本入口不限于 Repaint 遍，所以不记重绘。</summary>
        internal static void OnScrollViewEnd() => _frame?.PopScrollView();

        // ============ 触发入口（主线程 OnGUI） ============
        // 每个入口记下本遍重绘了界面，再把决定交给当前匹配现场（UiOverrideMatcher，核对与认领的逻辑都在那里）。
        // 不在触发遍时匹配现场为空，转交为空操作。

        /// <summary>
        /// GUI.ButtonImpl 后缀：按钮目标命中即返回「已点击」。GUI.Toggle 直通 ButtonImpl，勾选框目标也在这里触发——
        /// 原方法拿到「已点击」后把值翻转，正好是目标值；所以 GUI.Toggle 后缀只负责捕获，不再设值。
        /// </summary>
        internal static void ConsumeButton(ref bool __result, Rect position)
        {
            MarkRepaint();
            if (_state != EngineState.Firing) return;
            if (_matcher!.PressButton(position, CurrentWindow())) __result = true;
        }

        /// <summary>Widgets.ButtonInvisibleDraggable 后缀：若它是本次点击或设值的目标，返回「已按下」。</summary>
        internal static void ConsumeDraggableButton(ref Widgets.DraggableResult __result, Rect rect)
        {
            MarkRepaint();
            if (_state != EngineState.Firing) return;
            switch (_matcher!.PressDraggable(rect, CurrentWindow()))
            {
                case UiOverrideMatcher.DraggablePress.Pressed:
                    __result = Widgets.DraggableResult.Pressed;
                    break;
                case UiOverrideMatcher.DraggablePress.ToggleApplyUnavailable:
                    FailOverride(UiOverrideStatus.Unavailable,
                        $"{ToggleApplyMissingMessage}；未触发：{JoinRefs(_matcher.Pending)}。");
                    break;
            }
        }

        /// <summary>
        /// Widgets.ToggleInvisibleDraggable 后缀：勾选框的设定点，Widgets.Checkbox 与 Widgets.CheckboxLabeled 绘制的勾选框都经过它。
        /// 录制时（捕获与核对遍），它之前的 ButtonInvisibleDraggable 前缀已经把可拖拽按钮登记进了缓冲，这里把那个按钮升级为勾选框并记下当前值，
        /// 勾选框在快照里因此只有这一行。触发时（触发遍没有录制现场），升级入口先把这次绘制的计数挪进 Toggle 组，
        /// 再按本遍按下的目标把翻转的结果纠正为目标值。
        /// </summary>
        internal static void OnToggleDrawn(Rect rect, ref bool checkOn)
        {
            UpgradeToToggle(rect, "", checkOn);
            if (_state == EngineState.Firing) _matcher!.ApplyPressedToggle(rect, ref checkOn, CurrentWindow());
        }

        internal static void ConsumeSlider(ref float __result, Rect position) =>
            SetValue(UiControlKind.Slider, position, t => t.NewFloat, c => c.FloatValue, ref __result);

        internal static void ConsumeTextField(ref string __result, Rect position) =>
            SetValue(UiControlKind.TextField, position, t => t.NewString, c => c.StringValue, ref __result);

        internal static void ConsumeScrollView(ref Vector2 __result, Rect position) =>
            SetValue(UiControlKind.ScrollView, position, t => t.NewVector, c => c.VecValue, ref __result);

        private static void SetValue<T>(UiControlKind kind, Rect rect, Func<UiOverrideTarget, T> newValue,
            Func<UiControlInfo, T> currentValue, ref T result)
        {
            MarkRepaint();
            if (_state != EngineState.Firing) return;
            _matcher!.SetValue(kind, rect, CurrentWindow(), newValue, currentValue, ref result);
        }

        // ============ 帧信号 ============
        // 一个界面遍由两段组成：Root.OnGUI 里画屏幕区域控件并登记窗口，窗口体在之后的 GUI.ProcessPendingWindows 里才绘制。
        // 所以三个信号一前一后：Root.OnGUI 前缀在遍的开始（记下本遍的类型），它的后缀在遍的中段（屏幕部分画完），
        // GUI.ProcessPendingWindows 后缀在遍的终点。

        /// <summary>
        /// 界面遍开始（挂在 Root.OnGUI 前缀上）：记下本遍是否是重绘遍。必须在遍开始时读，见 _passIsRepaint。
        /// </summary>
        internal static void OnPassBeginning(bool isRepaint) => _passIsRepaint = isRepaint;

        /// <summary>
        /// 一个完整界面遍（屏幕控件 + 延迟绘制的窗口体）结束时的结算，挂在 GUI.ProcessPendingWindows 后缀上：
        /// 捕获成稿、核对定案、触发遍的未命中计数与超时检查都在这里。本遍不完整时（见 OnRootGuiReturned）只做收尾，顺延到下一遍。
        /// 捕获与核对只在本遍开始时是重绘遍、并且录到了控件时结算，不依赖各收口点各自把关：界面代码在布局、输入等非重绘的
        /// 事件遍里同样会执行，在那样的遍里结算，交出去的是只录到个别控件的半截快照，核对则会把仍然在界面上的目标误判成过期。
        /// repaintAtEnd 是遍结束时读到的事件类型：本遍开始时是重绘遍而它已经是 false，说明遍中途有代码调用了 Event.current.Use()。
        /// 这样的遍照样结算（不结算的话，只要开着一个这样写的窗口，捕获就永远超时），成稿的快照带上「可能缺了一部分」的标记。
        /// </summary>
        internal static void OnUiPassEnd(bool repaintAtEnd)
        {
            _passTruncated = _passIsRepaint && !repaintAtEnd;
            if (!_passIncomplete)
            {
                switch (_state)
                {
                    case EngineState.Capturing:
                        if (_passIsRepaint && _frame!.Count > 0) CompleteCapture();
                        break;
                    case EngineState.Verifying:
                        if (_passIsRepaint && _frame!.Count > 0) CompleteVerification();
                        break;
                    case EngineState.Firing:
                        CountMissedFiringPass();
                        break;
                }
            }
            OnPassBoundary();
            ExpireIfStale();
        }

        /// <summary>
        /// Root.OnGUI 返回（后缀）：屏幕区域控件已经画完，窗口体还没有开始画。这里不是遍的终点，遍内记录要原样留给帧完成信号。
        /// 只做两件事。其一，武装超时检查。其二，识别中断：窗口体绘制抛异常时帧完成信号不会被调用，下一遍的 Root.OnGUI 后缀
        /// 就成了两个信号里先到的那个。此时上一遍的半截记录已经混进了本遍的屏幕控件，分不开，只能整体丢弃；
        /// 本遍因此不完整，等到帧完成信号也不结算，顺延到下一遍——拿缺了屏幕控件的半份记录交差是静默的遗漏。
        /// </summary>
        internal static void OnRootGuiReturned()
        {
            if (_state == EngineState.Idle) return;
            if (_awaitingPassEnd)
            {
                _passEndInterrupted = true;
                OnPassBoundary();
                _passIncomplete = true;
            }
            _awaitingPassEnd = true;
            ExpireIfStale();
        }

        /// <summary>
        /// 遍的边界：没成稿的录制现场整体丢弃、换一个新的，本遍的重绘标记、本遍的类型、本遍的截断标记与本遍按下待认领的勾选框记录一并作废。
        /// 录制现场按遍整体更换，某一遍中途抛异常留下的半截缓冲、暂存槽与滚动栈就不会带进下一遍。
        /// </summary>
        private static void OnPassBoundary()
        {
            if (_frame != null) _frame = NewFrame();
            _matcher?.EndPass();
            _sawRepaintThisPass = false;
            _passIsRepaint = false;
            _passTruncated = false;
            _awaitingPassEnd = false;
            _passIncomplete = false;
        }

        /// <summary>触发遍结束时的未命中计数：目标还在，且这一遍确实重绘过界面，才算一次未命中。</summary>
        private static void CountMissedFiringPass()
        {
            var matcher = _matcher!;
            if (!matcher.HasPending || !_sawRepaintThisPass) return;
            matcher.CountMissedPass();
            if (matcher.MissedPasses >= MaxMissedPasses)
                FailOverride(UiOverrideStatus.Unhit,
                    $"目标控件未命中：{JoinRefs(matcher.Pending)}（已核对到它们仍在界面上，但触发时没有经过可覆盖的收口点）");
        }

        /// <summary>
        /// 帧结算抛出异常后的收尾（由 Hook 在捕获异常后调用）：记下带定位键的原因，让挂起的请求带着真实原因结束，并把引擎复位。
        /// 不复位的话，请求会在武装超时后才结束，收到的是「未见任何控件」，真实原因被盖掉。
        /// </summary>
        internal static void AbortPending(string reason)
        {
            var capturing = _state == EngineState.Capturing;
            var captureTcs = _captureTcs;
            var overrideTcs = _overrideTcs;
            var targets = _matcher?.Targets ?? Array.Empty<UiOverrideTarget>();
            McpLog.Error(
                $"[UiCapture] 帧结算异常，已放弃当前会话: state={_state} capture={_captureCounter + 1} controls={_frame?.Count ?? 0}"
                + $" targets=[{PendingTargetKeys()}] | {reason}");
            Reset();
            if (capturing)
                captureTcs?.TrySetResult(new UiCaptureResult { Error = $"UI 帧结算异常，本次捕获失败: {reason}" });
            else
                overrideTcs?.TrySetResult(new UiOverrideResult
                {
                    Status = UiOverrideStatus.Failed,
                    Message = $"UI 帧结算异常，无法确认操作结果: {reason}",
                    Targets = targets
                });
        }

        /// <summary>
        /// 武装超时检查，惰性复位。界面遍照常进行时，结算发生在帧完成信号里；帧完成信号的补丁缺失、
        /// 或界面不再重绘时，就由两个帧信号里的这一步兜底，不让会话一直占着引擎。
        /// 引擎停止呈现画面时连帧信号都不再来，这一步没有机会执行；所以武装入口也先调用一次，
        /// 把早已超时的会话复位，不让后续请求一直读到「忙」——调用方的等待早已超时返回，这次复位不再通知谁。
        /// </summary>
        private static void ExpireIfStale()
        {
            if (_state == EngineState.Idle) return;
            if (Time.realtimeSinceStartup - _armedAtRealtime <= ArmTimeoutSeconds) return;
            string within = $"武装后 {(int)(ArmTimeoutSeconds * 1000)}ms 内";
            string outcome = _passEndInterrupted
                ? PassEndInterruptedReason
                : (_state == EngineState.Capturing ? "未见任何控件，游戏可能不在渲染 UI" : "未出现目标帧");
            if (_state != EngineState.Capturing)
            {
                FailOverride(UiOverrideStatus.Timeout, $"UI 覆盖超时（{within}{outcome}）。");
                return;
            }
            var tcs = _captureTcs;
            Reset();
            tcs?.TrySetResult(new UiCaptureResult { Error = $"UI 捕获超时（{within}{outcome}）。" });
        }

        /// <summary>
        /// 窗口体绘制中断导致超时时的原因。见 OnRootGuiReturned：只有窗口体绘制抛异常，才会出现「Root.OnGUI 后缀来了两次、
        /// 帧完成信号一次都没来」，所以这句话陈述的原因与触发条件一一对应。
        /// </summary>
        private const string PassEndInterruptedReason =
            "窗口绘制阶段反复中断、没有等到完整的一遍界面绘制，通常是某个窗口绘制时抛出了异常，详见游戏日志";

        // ============ 内部实现 ============

        /// <summary>武装一个新会话：全部会话级状态先回到初始值，再从干净的录制现场开始。</summary>
        private static void BeginArm(EngineState state, bool captureTooltips)
        {
            Reset();
            _state = state;
            _captureTooltips = captureTooltips;
            _armedAtRealtime = Time.realtimeSinceStartup;
            _frame = NewFrame();
            // 暂停且无人操作时引擎会停止呈现画面，界面遍随之停止，武装的捕获等不到任何一遍就超时。
            // 请求一次重绘让引擎渲染下一帧，挂起的捕获在这一帧里完成；窗口正常显示时这个请求不产生任何效果。
            // 离线验证这类没有截帧后端的环境拿不到引擎窗口，跳过请求：那里的界面遍由验证程序直接驱动，不需要引擎出帧。
            if (ScreenCaptureBackend.Current != null) EngineWindow.TryRequestRedraw(out _);
        }

        /// <summary>回到空闲并清空全部会话级状态。这是回到 Idle 的唯一出口。</summary>
        private static void Reset()
        {
            _state = EngineState.Idle;
            _captureTcs = null;
            _overrideTcs = null;
            _frame = null;
            _onCaptured = null;
            _matcher = null;
            _sawRepaintThisPass = false;
            _passIsRepaint = false;
            _passTruncated = false;
            _awaitingPassEnd = false;
            _passIncomplete = false;
            _passEndInterrupted = false;
            _failedTips.Clear();
        }

        private static UiCaptureFrame NewFrame() => new(_captureTooltips, CurrentWindow);

        /// <summary>
        /// 捕获成稿：发布快照，在主线程上执行调用方的成稿回调（窗口实例的比对在这里做完），然后才通知等待方。
        /// 回调抛异常时由钩子捕获并交给 AbortPending，这次捕获按帧结算异常结束。
        /// </summary>
        private static void CompleteCapture()
        {
            var session = PublishSession();
            _onCaptured?.Invoke(session);
            var tcs = _captureTcs;
            Reset();
            tcs?.TrySetResult(new UiCaptureResult { Session = session });
        }

        /// <summary>
        /// 核对遍结束：界面录完一遍，成稿后逐个核对目标。有任何一个目标对不上就整个操作作废——
        /// 批量操作里错一个也不该触发其余的。全部对上才进入触发遍。
        /// </summary>
        private static void CompleteVerification()
        {
            var live = PublishSession();
            var expired = _matcher!.FindExpired(live);
            if (expired.Count > 0)
            {
                FailOverride(UiOverrideStatus.Expired,
                    $"界面与快照已不一致，以下 ref 已过期，请重新调用 ui_snapshot：{JoinRefs(expired)}");
                return;
            }
            _frame = null;
            _state = EngineState.Firing;
        }

        /// <summary>
        /// 成稿并发布为最新快照。快照代次在这里推进：结构签名与上一份相同就沿用原代次，不同才加一。
        /// 代次只看结构，所以只是控件的值变了、文本内容变了的时候 ref 不作废；控件清单本身变了才作废。
        /// </summary>
        private static UiCaptureSession PublishSession()
        {
            var session = _frame!.Build(++_captureCounter, Find.WindowStack?.Windows ?? Array.Empty<Window>());
            var structure = UiSnapshotFormatter.StructureSignature(session);
            if (structure != _lastStructure)
            {
                _lastStructure = structure;
                _epoch++;
            }
            session.Epoch = _epoch;
            session.Truncated = _passTruncated;
            session.HookWarning = HookCoverageWarning();
            LatestSession = session;
            return session;
        }

        /// <summary>收口点缺失时的披露行；登记齐全时为 null。只列缺失的目标名，失败原因已在启动日志的汇总里。</summary>
        private static string? HookCoverageWarning()
        {
            if (_hookTargetsMissing.Count == 0) return null;
            return $"注意：本次捕获缺少 {_hookTargetsMissing.Count} 处收口点（已登记 {_hookTargetsInstalled}/{_hookTargetsTotal}："
                + string.Join("、", _hookTargetsMissing) + "），快照可能少了一部分控件。";
        }

        /// <summary>全部目标了结：由匹配现场在最后一个目标了结时回调。</summary>
        private static void CompleteOverride()
        {
            var tcs = _overrideTcs;
            var targets = _matcher!.Targets;
            Reset();
            tcs?.TrySetResult(new UiOverrideResult { Status = UiOverrideStatus.Completed, Targets = targets });
        }

        private static void FailOverride(UiOverrideStatus status, string message)
        {
            var tcs = _overrideTcs;
            var targets = _matcher?.Targets ?? Array.Empty<UiOverrideTarget>();
            Reset();
            tcs?.TrySetResult(new UiOverrideResult { Status = status, Message = message, Targets = targets });
        }

        private static string JoinRefs(IEnumerable<UiOverrideTarget> targets) => string.Join("、", targets.Select(t => t.Ref));

        /// <summary>日志用的定位键：每个目标的 ref、矩形与所属窗口。</summary>
        private static string PendingTargetKeys() => string.Join(" ", (_matcher?.Targets ?? Enumerable.Empty<UiOverrideTarget>())
            .Select(t => $"{t.Ref}@({t.Rect.x:0.##},{t.Rect.y:0.##}) window={(t.Window != null ? t.Window.GetType().Name : "屏幕区域")}"));
    }
}

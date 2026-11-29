using System;
using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace SimpleMspServer.Mcp
{
    /// <summary>
    /// 控件引用：快照里的序号加上快照代次，写成 c64@7。序号只在同一代次里有确定的含义，
    /// 代次随界面结构变化递增，所以一份快照给出的引用不会落到另一份快照里的别的控件上。
    /// </summary>
    internal readonly record struct UiRef(int Index, int Epoch)
    {
        public override string ToString() => $"c{Index}@{Epoch}";
    }

    /// <summary>控件类型，标记字符 B/T/S/F/V/L 随之固定。</summary>
    internal enum UiControlKind
    {
        Button,
        Toggle,
        Slider,
        TextField,
        ScrollView,
        Label
    }

    /// <summary>单个 UI 控件的捕获结果：几何、文字、当前值与归属窗口。</summary>
    internal sealed class UiControlInfo
    {
        public UiControlKind Kind;
        public Rect Rect;
        /// <summary>控件的标题文字；文本内容行的 Text 是内容本身。两者都在成稿时按各自的长度上限截断。</summary>
        public string Text = "";
        public bool Obscured;
        public Window? Window;
        public int WindowIndex = -1;
        public bool BoolValue;
        public float FloatValue;
        public string StringValue = "";
        public Vector2 VecValue;
        /// <summary>滑动条的取值范围。竖向滑动条的两端自上而下给出，可能是反序的，比大小要用 TrueMin 与 TrueMax。</summary>
        public FloatRange Range;
        public Rect ViewRect;
        public int Index;
        /// <summary>
        /// 同组序次：同窗口、同角色、同矩形的一组控件按绘制顺序的序次（1 起）。BeginGroup 按行布局的窗口里，
        /// 各行控件的矩形是组内局部坐标、彼此完全相同，快照只能靠这个序次区分第几行；ref 的核对与触发都数到同组第 N 个才算命中。
        /// </summary>
        public int Ordinal;
        /// <summary>控件缩进的额外级数，成稿时回填：嵌套在另一个滚动区里的滚动区每层加一，其余控件为 0。</summary>
        public int Depth;
        /// <summary>所属的外层滚动区；只有嵌套在另一个滚动区里的滚动区会记录它，其余控件为 null。</summary>
        public UiControlInfo? ParentScroll;
        /// <summary>本按钮自身没有文字，它的文字由调用方在按钮之后才绘制（ButtonInvisible 先于其标签），成稿时取紧随其后的文本行。</summary>
        public bool FollowedByInvisibleButton;
        /// <summary>悬停提示原文，来自 TooltipHandler.TipRegion；可能是一整段解释，与标题（Text）分开存放。</summary>
        public string Tooltip = "";
    }

    /// <summary>捕获时窗口栈内单个窗口的快照信息。</summary>
    internal sealed class UiWindowInfo
    {
        public int Index;
        public Window Window = null!;
        public string TypeName = "";
        public Rect Rect;
        public WindowLayer Layer;
    }

    /// <summary>
    /// 一次帧捕获的完整快照：窗口列表 + 控件列表。CaptureId 每成稿一次加一，用于落盘文件命名；
    /// Epoch 是快照代次，界面结构不变时先后几次成稿共用同一个代次。
    /// </summary>
    internal sealed class UiCaptureSession
    {
        public int CaptureId;
        public int Epoch;
        /// <summary>
        /// 这份快照可能缺了一部分：成稿的那一遍开始时是重绘遍，但界面绘制中途有代码调用了 Event.current.Use()，
        /// 它之后的控件没有被登记（各收口点按事件类型判断是否登记，Use() 会把类型改成 Used）。
        /// </summary>
        public bool Truncated;
        /// <summary>
        /// 收口点登记不全时写进快照的披露行（含缺失的目标名与已登记数量）；登记齐全时为 null。
        /// 除必需信号以外的收口点缺了不会让捕获失败，只是某类控件少录或降级，客户端只能从这一行知道快照可能不完整。
        /// </summary>
        public string? HookWarning;
        public List<UiWindowInfo> Windows = new();
        public List<UiControlInfo> Controls = new();

        /// <summary>窗口实例在本次快照里的序号；它已不在窗口栈里（或本来就是屏幕区域控件）时为 -1。</summary>
        public int IndexOfWindow(Window? window)
        {
            for (int i = 0; i < Windows.Count; i++)
            {
                if (ReferenceEquals(Windows[i].Window, window)) return i;
            }
            return -1;
        }
    }

    /// <summary>覆盖操作里一个目标的进展。</summary>
    internal enum UiOverrideOutcome
    {
        /// <summary>尚未处理。</summary>
        Pending,
        /// <summary>已触发点击，或已写入新值。</summary>
        Changed,
        /// <summary>控件原本就是目标值，没有触发点击也没有写入。</summary>
        AlreadyAtValue
    }

    /// <summary>一次覆盖操作的目标：快照里的控件身份、要写入的新值，以及核对与触发过程中的进展。</summary>
    internal sealed class UiOverrideTarget
    {
        public UiRef Ref;
        public UiControlKind Kind;
        public Rect Rect;
        public Window? Window;
        /// <summary>快照里的标题文字。触发前的核对遍拿它逐字比对界面上的控件：文字换了就算换了控件。</summary>
        public string Text = "";
        /// <summary>快照里的同组序次（同窗口、同角色、同矩形一组里的第几个，1 起）。核对与触发都数到同组第 N 个才算命中，
        /// 不能按矩形取第一个——按行 BeginGroup 布局的窗口里多行控件的矩形相同，按矩形取第一个会作用到别的行。</summary>
        public int Ordinal;
        public UiOverrideOutcome Outcome = UiOverrideOutcome.Pending;
        /// <summary>核对遍里与目标身份一致的那个控件，是判断「是否已经是目标值」时当前值的唯一来源。</summary>
        public UiControlInfo? Live;
        public bool NewBool;
        public float NewFloat;
        public string NewString = "";
        public Vector2 NewVector;
    }

    /// <summary>覆盖操作的结束方式。</summary>
    internal enum UiOverrideStatus
    {
        /// <summary>全部目标处理完毕。</summary>
        Completed,
        /// <summary>核对时发现目标控件与快照不一致，一个都没有触发。</summary>
        Expired,
        /// <summary>核对通过，但触发遍里目标没有经过可覆盖的收口点。</summary>
        Unhit,
        /// <summary>引擎正被另一个请求占用。</summary>
        Busy,
        /// <summary>等不到界面遍，或武装后超时。</summary>
        Timeout,
        /// <summary>引擎依赖的收口点没有装上。</summary>
        Unavailable,
        /// <summary>结算过程中出异常。</summary>
        Failed
    }

    /// <summary>覆盖操作的结果：结束方式、原因与各目标的进展。</summary>
    internal sealed class UiOverrideResult
    {
        public UiOverrideStatus Status;
        public string Message = "";
        public IReadOnlyList<UiOverrideTarget> Targets = Array.Empty<UiOverrideTarget>();
    }

    /// <summary>帧捕获的结果：快照或错误。</summary>
    internal sealed class UiCaptureResult
    {
        public UiCaptureSession? Session;
        public string Error = "";
    }
}

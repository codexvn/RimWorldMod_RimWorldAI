using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Verse;

namespace SimpleMspServer.Mcp
{
    /// <summary>
    /// 一次覆盖操作的匹配现场：目标清单、待命中目标、本遍的绘制计数，以及未命中计数。
    /// 核对（目标是否还是快照里的那个控件）与触发（在收口点认领目标、交出要覆盖的值）都在这里；
    /// 引擎只负责会话状态机与完成通知。
    /// 命中判定一律用「同组序次」：同窗口、同角色、同矩形的一组控件按绘制顺序数到第 N 个才算命中。
    /// 按行 BeginGroup 布局的窗口里多行控件的矩形相同，按矩形取第一个会作用到别的行——静默误导，宁可不命中。
    /// </summary>
    internal sealed class UiOverrideMatcher
    {
        /// <summary>矩形之间包含关系的容差之外，触发遍的计数键直接用矩形精确相等：同一控件的矩形每遍绘制结果一致。</summary>
        private readonly record struct OccurrenceKey(Window? Window, UiControlKind Kind, Rect Rect);

        /// <summary>可拖拽按钮后缀的按下决定。</summary>
        internal enum DraggablePress
        {
            /// <summary>不是目标，或目标已经是目标值而就地了结。</summary>
            None,
            /// <summary>是目标，返回「已按下」。</summary>
            Pressed,
            /// <summary>是需要翻转的勾选框，但设定点没有装上，不能按。</summary>
            ToggleApplyUnavailable
        }

        private readonly bool _toggleApplyAvailable;
        private readonly Action _onAllSettled;
        private readonly List<UiOverrideTarget> _targets;
        /// <summary>尚未了结的目标。</summary>
        private readonly List<UiOverrideTarget> _pending;
        /// <summary>触发遍里本遍各「窗口+角色+矩形」已出现的绘制次数，与成稿时的同组序次同序计数。</summary>
        private readonly Dictionary<OccurrenceKey, int> _passOccurrences = new();
        /// <summary>本遍已按下、等待设定点（ToggleInvisibleDraggable 后缀）纠正值的勾选框目标，以及它在 Toggle 组里的序次。</summary>
        private UiOverrideTarget? _pressedToggle;
        private int _pressedToggleOccurrence;

        internal UiOverrideMatcher(IEnumerable<UiOverrideTarget> targets, bool toggleApplyAvailable, Action onAllSettled)
        {
            _targets = targets.ToList();
            _pending = new List<UiOverrideTarget>(_targets);
            _toggleApplyAvailable = toggleApplyAvailable;
            _onAllSettled = onAllSettled;
        }

        internal IReadOnlyList<UiOverrideTarget> Targets => _targets;
        internal IReadOnlyList<UiOverrideTarget> Pending => _pending;
        internal bool HasPending => _pending.Count > 0;
        internal int MissedPasses { get; private set; }

        /// <summary>
        /// 核对遍结束时调用：逐个目标在刚录下的界面里找「同一个控件」——同窗口、同角色、同矩形，同组序次相同，文字未变且未被遮挡。
        /// 有任何一个目标对不上就整个操作作废——批量操作里错一个也不该触发其余的。
        /// 对上的目标在 Live 上留着控件，是之后判断「是否已经是目标值」时当前值的唯一来源。
        /// </summary>
        internal List<UiOverrideTarget> FindExpired(UiCaptureSession live)
        {
            // 同组序次按成稿顺序分组：一次扫描把每个「窗口+角色+矩形」组的控件按顺序归拢，目标的第 N 项就是它。
            var groups = new Dictionary<OccurrenceKey, List<UiControlInfo>>();
            foreach (var c in live.Controls)
            {
                var key = new OccurrenceKey(c.Window, c.Kind, c.Rect);
                if (!groups.TryGetValue(key, out var list)) groups[key] = list = new List<UiControlInfo>();
                list.Add(c);
            }
            var expired = new List<UiOverrideTarget>();
            foreach (var target in _targets)
            {
                UiControlInfo? found = null;
                if (groups.TryGetValue(new OccurrenceKey(target.Window, target.Kind, target.Rect), out var list)
                    && target.Ordinal >= 1 && target.Ordinal <= list.Count)
                {
                    var candidate = list[target.Ordinal - 1];
                    if (!candidate.Obscured && candidate.Text == target.Text) found = candidate;
                }
                target.Live = found;
                if (found == null) expired.Add(target);
            }
            return expired;
        }

        /// <summary>
        /// GUI.ButtonImpl 后缀：按钮目标按序次命中即按下。GUI.Toggle 直通 ButtonImpl，勾选框目标也在这里按下——
        /// 原方法拿到「已点击」后把值翻转，正好是目标值。
        /// </summary>
        internal bool PressButton(Rect position, Window? window)
        {
            int buttonOccurrence = NextOccurrence(window, UiControlKind.Button, position);
            var button = FindPending(UiControlKind.Button, window, position, buttonOccurrence);
            if (button != null)
            {
                Settle(button, UiOverrideOutcome.Changed);
                return true;
            }
            // 这次调用也可能是目标勾选框（GUI.Toggle 内部直通 ButtonImpl）：它在成稿里是 Toggle 记录，
            // 本次序次是 Toggle 组当前次数加一——Toggle 的后缀尚未计数，随后会把这个序次补上（见 RetargetOccurrence）。
            var toggle = FindPending(UiControlKind.Toggle, window, position, ToggleOccurrences(window, position) + 1);
            if (toggle == null || !NeedsChange(toggle)) return false;
            Settle(toggle, UiOverrideOutcome.Changed);
            return true;
        }

        /// <summary>
        /// Widgets.ButtonInvisibleDraggable 后缀：按钮目标与「点击即翻转」的勾选框目标都从这里按下，各自按同组序次命中。
        /// 勾选框只返回已按下并记下命中的目标：原方法随后会把状态翻转一次，目标值由紧随其后的 ApplyPressedToggle 落定。
        /// </summary>
        internal DraggablePress PressDraggable(Rect rect, Window? window)
        {
            int buttonOccurrence = NextOccurrence(window, UiControlKind.Button, rect);
            var button = FindPending(UiControlKind.Button, window, rect, buttonOccurrence);
            if (button != null)
            {
                Settle(button, UiOverrideOutcome.Changed);
                return DraggablePress.Pressed;
            }
            int toggleOccurrence = ToggleOccurrences(window, rect) + 1;
            var toggle = FindPending(UiControlKind.Toggle, window, rect, toggleOccurrence);
            if (toggle == null || !NeedsChange(toggle)) return DraggablePress.None;
            if (!_toggleApplyAvailable)
            {
                // 设定点没有装上：按下之后状态会被原方法翻转，却没有人把它纠正为目标值并认领，
                // 结果是「状态被翻了一下、却报未命中」。宁可不按下，让这次操作明确失败。
                return DraggablePress.ToggleApplyUnavailable;
            }
            _pressedToggle = toggle;
            _pressedToggleOccurrence = toggleOccurrence;
            return DraggablePress.Pressed;
        }

        /// <summary>
        /// Widgets.ToggleInvisibleDraggable 后缀：勾选框的设定点。本次绘制先在 Toggle 组里计一次数（引擎在触发遍经
        /// RetargetOccurrence 到这里），它若是本遍按下的那个目标（序次与窗口矩形都对上），就把翻转的结果纠正为目标值，
        /// 使设值具有设定语义而不是翻转语义。
        /// </summary>
        internal bool ApplyPressedToggle(Rect rect, ref bool checkOn, Window? window)
        {
            if (_pressedToggle == null) return false;
            int occurrence = ToggleOccurrences(window, rect);
            if (_pressedToggleOccurrence != occurrence
                || !ReferenceEquals(_pressedToggle.Window, window) || _pressedToggle.Rect != rect) return false;
            var toggle = _pressedToggle;
            _pressedToggle = null;
            checkOn = toggle.NewBool;
            Settle(toggle, UiOverrideOutcome.Changed);
            return true;
        }

        /// <summary>
        /// 触发遍里一次本应产生 Button 记录的调用实际产生的是 Toggle 记录（GUI.Toggle 的内部调用，或可拖拽设定点的升级）：
        /// 把这一次数从 Button 组挪回 Toggle 组，让两个组的计数都与成稿序次同序。
        /// </summary>
        internal void RetargetOccurrence(Window? window, Rect rect)
        {
            var buttonKey = new OccurrenceKey(window, UiControlKind.Button, rect);
            if (_passOccurrences.TryGetValue(buttonKey, out var buttonCount) && buttonCount > 0)
                _passOccurrences[buttonKey] = buttonCount - 1;
            NextOccurrence(window, UiControlKind.Toggle, rect);
        }

        /// <summary>
        /// 设值类收口点的通用处理（滑动条、文本框、滚动区域）：目标是它就把返回值换成新值。
        /// 新值与当前值相同时不写，了结为「原本就是目标值」，让调用方知道控件没有被改动。
        /// 文本框的当前值是快照里截断后的文字，所以只有新文本不超过截断长度时才比得出相等。
        /// </summary>
        internal void SetValue<T>(UiControlKind kind, Rect rect, Window? window, Func<UiOverrideTarget, T> newValue,
            Func<UiControlInfo, T> currentValue, ref T result)
        {
            int occurrence = NextOccurrence(window, kind, rect);
            var target = FindPending(kind, window, rect, occurrence);
            if (target == null) return;
            if (EqualityComparer<T>.Default.Equals(newValue(target), currentValue(target.Live!)))
            {
                Settle(target, UiOverrideOutcome.AlreadyAtValue);
                return;
            }
            result = newValue(target);
            Settle(target, UiOverrideOutcome.Changed);
        }

        internal void CountMissedPass() => MissedPasses++;

        /// <summary>一遍结束：本遍的绘制计数与本遍按下待认领的勾选框都不能留到下一遍。</summary>
        internal void EndPass()
        {
            _passOccurrences.Clear();
            _pressedToggle = null;
        }

        /// <summary>本遍这个「窗口+角色+矩形」组已出现的绘制次数，每调一次加一。</summary>
        private int NextOccurrence(Window? window, UiControlKind kind, Rect rect)
        {
            var key = new OccurrenceKey(window, kind, rect);
            int occurrence = (_passOccurrences.TryGetValue(key, out var count) ? count : 0) + 1;
            _passOccurrences[key] = occurrence;
            return occurrence;
        }

        /// <summary>本遍这个「窗口+角色+矩形」组已出现的 Toggle 绘制次数（不计数，只查询）。</summary>
        private int ToggleOccurrences(Window? window, Rect rect) =>
            _passOccurrences.TryGetValue(new OccurrenceKey(window, UiControlKind.Toggle, rect), out var count) ? count : 0;

        private UiOverrideTarget? FindPending(UiControlKind kind, Window? window, Rect rect, int ordinal)
        {
            foreach (var target in _pending)
            {
                if (target.Kind == kind && target.Ordinal == ordinal && target.Rect == rect
                    && ReferenceEquals(target.Window, window))
                    return target;
            }
            return null;
        }

        /// <summary>
        /// 按钮目标恒需要触发；勾选框目标与当前值不同才需要触发，相同时就地了结为「原本就是目标值」——
        /// 「点击即翻转」的勾选框再按一下，反而会把已经正确的状态翻掉。
        /// </summary>
        private bool NeedsChange(UiOverrideTarget target)
        {
            if (target.Kind != UiControlKind.Toggle || target.NewBool != target.Live!.BoolValue) return true;
            Settle(target, UiOverrideOutcome.AlreadyAtValue);
            return false;
        }

        private void Settle(UiOverrideTarget target, UiOverrideOutcome outcome)
        {
            target.Outcome = outcome;
            _pending.Remove(target);
            if (_pending.Count == 0) _onAllSettled();
        }
    }
}

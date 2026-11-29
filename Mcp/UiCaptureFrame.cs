using System;
using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace SimpleMspServer.Mcp
{
    /// <summary>
    /// 一个界面遍的录制现场：Repaint 遍里各收口点登记进来的控件、悬停说明，以及配对用的暂存槽与滚动栈。
    /// 每遍新建一个实例，成稿或丢弃后整体弃用，所以某一遍中途抛异常留下的半截数据不会带进下一遍。
    /// </summary>
    internal sealed class UiCaptureFrame
    {
        /// <summary>矩形之间包含关系的容差（像素）。界面缩放后控件坐标带小数，本应严丝合缝的两个矩形边界可能相差千分位，不能直接用等号。</summary>
        private const float GeometryTolerance = 0.01f;

        private readonly bool _captureTooltips;
        private readonly Func<Window?> _currentWindow;
        private readonly List<UiControlInfo> _controls = new();
        /// <summary>本遍登记的悬停提示（矩形、所属窗口与原文）。登记时控件可能尚未入缓冲，所以不能当场挂载，留到成稿时按矩形挂到控件上。</summary>
        private readonly List<(Rect Rect, Window? Window, string Text)> _tips = new();
        /// <summary>当前所在的滚动区栈：登记嵌套的滚动区时用它找到外层滚动区，滚动结束时出栈。</summary>
        private readonly List<UiControlInfo> _scrollStack = new();
        private (Rect Rect, string Text)? _pendingWidgetLabel;
        private string? _pendingSliderLabel;
        private string? _pendingCheckboxLabel;
        /// <summary>ButtonInvisible 前缀执行时的缓冲长度，-1 表示前缀尚未执行。</summary>
        private int _countBeforeInvisibleButton = -1;

        internal UiCaptureFrame(bool captureTooltips, Func<Window?> currentWindow)
        {
            _captureTooltips = captureTooltips;
            _currentWindow = currentWindow;
        }

        /// <summary>本次捕获是否登记悬停说明。覆盖前的核对遍用不到说明，钩子据此连说明文字都不去取。</summary>
        internal bool CapturesTooltips => _captureTooltips;

        /// <summary>本遍录到的控件数量。</summary>
        internal int Count => _controls.Count;

        /// <summary>登记一个控件，并记下它属于当前正在绘制的窗口（窗口外绘制的为 null）。</summary>
        private UiControlInfo Add(UiControlInfo control)
        {
            control.Window = _currentWindow();
            _controls.Add(control);
            return control;
        }

        internal void NoteLabel(Rect rect, string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            Add(new UiControlInfo
            {
                Kind = UiControlKind.Label,
                Rect = rect,
                Text = UiSnapshotFormatter.Truncate(text, UiSnapshotFormatter.MaxContentTextLength)
            });
        }

        /// <summary>Widgets.ButtonTextWorker 前缀：按钮文字直接来自参数，精确度高于 GUI.Label 矩形配对。</summary>
        internal void NoteWidgetButtonLabel(Rect rect, string text) => _pendingWidgetLabel = (rect, text);

        /// <summary>
        /// Widgets.ButtonInvisible 前缀：此类按钮的文字由调用方在按钮之后自行绘制（如 Dialog_Options.DoCategoryRow），
        /// 无法在调用点取词。记下调用前的缓冲长度，供后缀精确定位本次调用入缓冲的按钮——按矩形查找会在
        /// 同矩形按钮叠放或按钮已有文字时配错对象。
        /// </summary>
        internal void NoteInvisibleButton() => _countBeforeInvisibleButton = _controls.Count;

        /// <summary>
        /// Widgets.ButtonInvisible 后缀：按钮本体已入缓冲，按它与自身标签的相对时序配对。
        /// 先标签后按钮（RadioButtonLabeled：两者同矩形）时前一项即标签，就地取词；
        /// 先按钮后标签（DoCategoryRow）时只做标记，留给成稿时取紧随其后的标签。
        /// 前缀没有执行过时不做配对：无从确定本次调用入缓冲的是哪个按钮，按矩形去猜会配错。
        /// </summary>
        internal void MarkInvisibleButtonDrawn()
        {
            if (_countBeforeInvisibleButton < 0) return;
            // 前缀到后缀之间新入缓冲的按钮就是本次调用的按钮本体
            int buttonIndex = -1;
            for (int i = _controls.Count - 1; i >= _countBeforeInvisibleButton; i--)
            {
                if (_controls[i].Kind == UiControlKind.Button) { buttonIndex = i; break; }
            }
            _countBeforeInvisibleButton = -1;
            if (buttonIndex < 0) return;

            var button = _controls[buttonIndex];
            if (button.Text.Length > 0) return;

            // 窗口交界处，上一窗口的末项标签与下一窗口的首个按钮可能同矩形，所以还要同属一个窗口才算一对
            if (buttonIndex > 0)
            {
                var prev = _controls[buttonIndex - 1];
                if (prev.Kind == UiControlKind.Label && prev.Text.Length > 0 && prev.Rect == button.Rect
                    && ReferenceEquals(prev.Window, button.Window))
                {
                    button.Text = prev.Text;
                    prev.Text = "";
                    return;
                }
            }
            button.FollowedByInvisibleButton = true;
        }

        /// <summary>TooltipHandler.TipRegion 前缀登记的悬停提示。不取说明的捕获（覆盖前的核对遍）里，钩子不会调到这里。</summary>
        internal void NoteTip(Rect rect, string text)
        {
            if (_captureTooltips) _tips.Add((rect, _currentWindow(), text));
        }

        /// <summary>Listing_Standard.SliderLabeled 前缀：标签与滑动条左右并排、互不包含，几何配对无从下手，文字须在调用点直接取。</summary>
        internal void NoteSliderLabel(string text) => _pendingSliderLabel = text;

        /// <summary>
        /// Widgets.ButtonInvisibleDraggable 前缀：可拖拽控件的共同底座。它不调用 GUI.Button，而是直接读鼠标状态来判定点击，
        /// 所以此前所有挂在 GUI.Button 链上的收口点都对它不可见，这里单独登记。
        /// </summary>
        internal void RecordDraggableButton(Rect rect) => Add(new UiControlInfo { Kind = UiControlKind.Button, Rect = rect });

        /// <summary>
        /// Widgets.CheckboxLabeled 前缀：带标签的勾选框全部经此方法绘制（先画标签，再画覆盖整行的透明按钮），
        /// 不经过 Widgets.Checkbox。标签与按钮同矩形，按「前一项同矩形标签」配对，留给后缀处理。
        /// </summary>
        internal void NoteCheckboxLabel(string text) => _pendingCheckboxLabel = text;

        /// <summary>
        /// Widgets.CheckboxLabeled 后缀：把暂存的标签文字记到缓冲最后一行的勾选框上，并记下当前勾选状态。
        /// 标签在按钮之前已作为 L 入缓冲，内容与勾选框重复，一并移除。
        /// 勾选框本身已在设定点由按钮升级而来；设定点的补丁缺失时最后一项还是按钮，在这里补一次升级。
        /// </summary>
        internal void ApplyCheckboxLabel(bool checkOn)
        {
            var text = _pendingCheckboxLabel;
            _pendingCheckboxLabel = null;
            if (string.IsNullOrEmpty(text) || _controls.Count == 0) return;
            var last = _controls[_controls.Count - 1];
            if (last.Kind != UiControlKind.Toggle && last.Kind != UiControlKind.Button) return;

            RemoveTrailingLabel(UiSnapshotFormatter.Truncate(text, UiSnapshotFormatter.MaxContentTextLength), _controls.Count - 2);
            last.Kind = UiControlKind.Toggle;
            last.Text = text;
            last.BoolValue = checkOn;
        }

        /// <summary>
        /// 取用并清空暂存的滑动条标签。SliderLabeled 先把标签画成 Label 再画滑动条，
        /// 该 Label 已作为 L 元素入缓冲，取用时同步移除以免快照里同一文字出现两行。
        /// </summary>
        internal string TakeSliderLabel()
        {
            var text = _pendingSliderLabel;
            _pendingSliderLabel = null;
            if (string.IsNullOrEmpty(text)) return "";
            RemoveTrailingLabel(UiSnapshotFormatter.Truncate(text, UiSnapshotFormatter.MaxContentTextLength), _controls.Count - 1);
            return text;
        }

        /// <summary>
        /// 移除缓冲末尾与指定文字相同的标签，从 from 起向前只看连续的标签。
        /// 调用点直取文字的控件（按钮、滑动条、带标签勾选框）在取词前，已把同一段文字画成标签并作为 L 元素入缓冲，
        /// 不移除会让快照里同一文字出现两行；向前越过别的控件就可能删掉无关的文本行。
        /// </summary>
        private void RemoveTrailingLabel(string truncatedText, int from)
        {
            for (int i = from; i >= 0; i--)
            {
                var label = _controls[i];
                if (label.Kind != UiControlKind.Label) break;
                if (label.Text == truncatedText)
                {
                    _controls.RemoveAt(i);
                    break;
                }
            }
        }

        /// <summary>GUI.ButtonImpl 前缀。text 是控件的 GUIContent 文字；透明按钮（Widgets.ButtonText 等）没有文字，取 ButtonTextWorker 前缀暂存的标签。</summary>
        internal void RecordButton(Rect position, string text, bool obscured)
        {
            if (text.Length == 0 && _pendingWidgetLabel.HasValue && _pendingWidgetLabel.Value.Rect == position)
            {
                text = _pendingWidgetLabel.Value.Text;
                RemoveTrailingLabel(UiSnapshotFormatter.Truncate(text, UiSnapshotFormatter.MaxContentTextLength), _controls.Count - 1);
            }
            _pendingWidgetLabel = null;
            Add(new UiControlInfo { Kind = UiControlKind.Button, Rect = position, Obscured = obscured, Text = text });
        }

        /// <summary>
        /// 把缓冲里紧邻的那个同矩形按钮升级为勾选框。GUI.Toggle 后缀与勾选框的设定点共用：前者之前是 ButtonImpl 前缀登记的按钮，
        /// 后者之前是 ButtonInvisibleDraggable 前缀登记的按钮。最后一项不是同矩形的按钮时（相应的前缀补丁缺失）单独补记一条，
        /// 不去缓冲里找更早的同矩形按钮——那可能是别的控件。
        /// </summary>
        internal void UpgradeToToggle(Rect position, string text, bool value)
        {
            var last = _controls.Count > 0 ? _controls[_controls.Count - 1] : null;
            if (last != null && last.Kind == UiControlKind.Button && last.Rect == position)
            {
                last.Kind = UiControlKind.Toggle;
                last.BoolValue = value;
                if (text.Length > 0) last.Text = text;
                return;
            }
            Add(new UiControlInfo { Kind = UiControlKind.Toggle, Rect = position, Text = text, BoolValue = value });
        }

        internal void RecordSlider(Rect position, float value, FloatRange range, bool obscured, string text) =>
            Add(new UiControlInfo
            {
                Kind = UiControlKind.Slider,
                Rect = position,
                Obscured = obscured,
                Text = text,
                FloatValue = value,
                Range = range
            });

        /// <summary>
        /// Widgets.Checkbox 后缀。没有禁用的勾选框已经在设定点（ToggleInvisibleDraggable 后缀）登记成了缓冲里的最后一行，这里不再另记；
        /// 禁用的勾选框不经过设定点，在这里登记并标成不可操作。设定点的补丁缺失时最后一项还不是勾选框，也在这里补记。
        /// </summary>
        internal void RecordCheckbox(Rect rect, bool checkOn, bool inoperable)
        {
            var last = _controls.Count > 0 ? _controls[_controls.Count - 1] : null;
            if (last != null && last.Kind == UiControlKind.Toggle && last.Rect == rect) return;
            Add(new UiControlInfo { Kind = UiControlKind.Toggle, Rect = rect, Obscured = inoperable, BoolValue = checkOn });
        }

        internal void RecordTextField(Rect position, string text, bool obscured) =>
            Add(new UiControlInfo
            {
                Kind = UiControlKind.TextField,
                Rect = position,
                Obscured = obscured,
                StringValue = UiSnapshotFormatter.Truncate(text, UiSnapshotFormatter.MaxTitleLength)
            });

        /// <summary>
        /// GUI.BeginScrollViewImpl 后缀：登记滚动区域并入栈。只有嵌套在另一个滚动区里的滚动区记录它的外层滚动区，
        /// 滚动区里的普通控件不记录——快照里多缩进一级的只有嵌套的滚动区自身。
        /// </summary>
        internal void RecordScrollView(Rect position, Vector2 scrollPosition, Rect viewRect)
        {
            var scroll = Add(new UiControlInfo
            {
                Kind = UiControlKind.ScrollView,
                Rect = position,
                VecValue = scrollPosition,
                ViewRect = viewRect
            });
            if (_scrollStack.Count > 0)
                scroll.ParentScroll = _scrollStack[_scrollStack.Count - 1];
            _scrollStack.Add(scroll);
        }

        /// <summary>GUI.EndScrollView 后缀：与 RecordScrollView 的入栈配对，维护滚动嵌套层级。</summary>
        internal void PopScrollView()
        {
            if (_scrollStack.Count > 0)
                _scrollStack.RemoveAt(_scrollStack.Count - 1);
        }

        /// <summary>
        /// 成稿：登记窗口清单，富化控件文字，挂载悬停说明，最后编号。openWindows 是成稿时的窗口栈。
        /// </summary>
        internal UiCaptureSession Build(int captureId, IList<Window> openWindows)
        {
            var session = new UiCaptureSession { CaptureId = captureId };
            for (int i = 0; i < openWindows.Count; i++)
            {
                var w = openWindows[i];
                session.Windows.Add(new UiWindowInfo
                {
                    Index = i,
                    Window = w,
                    TypeName = w.GetType().Name,
                    Rect = w.windowRect,
                    Layer = w.layer
                });
            }
            foreach (var c in _controls)
            {
                c.WindowIndex = session.IndexOfWindow(c.Window);
                session.Controls.Add(c);
            }
            EnrichTextFromLabels(session.Controls);
            AttachTooltips(session.Controls);
            // 序号必须在富化之后计算：富化会删除被取走文字的标签，之前算出的序号会错位。缩进级数与同组序次在同一处一并回填。
            // 同组序次的分组只用窗口、角色与矩形，不带文字：同一组行（按行 BeginGroup 布局的窗口）的文字可能因配对结果不同而各异，
            // 按文字分组会把本该同组的行拆散；行与行的区分靠绘制顺序，这正是触发遍计数能对上的那份顺序。
            var occurrence = new Dictionary<(Window?, UiControlKind, Rect), int>();
            for (int i = 0; i < session.Controls.Count; i++)
            {
                var c = session.Controls[i];
                c.Index = i;
                c.Depth = ScrollNesting(c);
                var key = (c.Window, c.Kind, c.Rect);
                occurrence.TryGetValue(key, out var n);
                c.Ordinal = n + 1;
                occurrence[key] = n + 1;
                // 标题统一在这里截断：按钮的文字有的取自调用点、有的富化自文本行，带标签勾选框的文字直接取自参数，口径只在成稿处收拢一次
                if (c.Kind != UiControlKind.Label) c.Text = UiSnapshotFormatter.Truncate(c.Text, UiSnapshotFormatter.MaxTitleLength);
            }
            return session;
        }

        /// <summary>
        /// 成稿时的文字富化，按可靠性从高到低两级。其一，时序配对——ButtonInvisible 型按钮的文字由调用方紧随其后绘制，
        /// 取缓冲中紧邻该按钮的下一个标签；其二，几何兜底——仅无文字的按钮与勾选框参与，取中心点落在控件矩形内的标签；
        /// 滚动区域没有标题语义，不参与。取到词的标签被消费移除，其余标签作为内容文本保留。
        /// 两级配对都要求同属一个窗口：窗口交界处，上一窗口的末项与下一窗口的首项在缓冲里紧邻，矩形也可能重合，
        /// 不比对窗口就会把文字配给隔壁窗口的控件。
        /// </summary>
        private void EnrichTextFromLabels(List<UiControlInfo> controls)
        {
            // 第一级：时序配对。只认缓冲中紧邻的下一项——中间夹了别的元素说明归属不明，宁可不配也不错配。
            for (int i = 0; i < controls.Count; i++)
            {
                var c = controls[i];
                if (!c.FollowedByInvisibleButton || c.Text.Length > 0) continue;
                if (i + 1 >= controls.Count) continue;
                var next = controls[i + 1];
                if (next.Kind != UiControlKind.Label || next.Text.Length == 0) continue;
                if (!ReferenceEquals(next.Window, c.Window)) continue;
                c.Text = next.Text;
                next.Text = "";
            }

            // 第二级：几何兜底。时序型按钮不参与——其矩形横跨图标与标签两段，且可能与相邻栏位的文字相交，几何规则不可靠。
            foreach (var c in controls)
            {
                if (c.Text.Length > 0 || c.FollowedByInvisibleButton) continue;
                if (c.Kind != UiControlKind.Button && c.Kind != UiControlKind.Toggle) continue;
                UiControlInfo? best = null;
                float bestArea = 0f;
                foreach (var l in controls)
                {
                    if (l.Kind != UiControlKind.Label || l.Text.Length == 0) continue;
                    if (!ReferenceEquals(l.Window, c.Window)) continue;
                    if (!c.Rect.Contains(l.Rect.center)) continue;
                    float area = IntersectionArea(l.Rect, c.Rect);
                    if (area > bestArea)
                    {
                        bestArea = area;
                        best = l;
                    }
                }
                if (best != null)
                {
                    c.Text = best.Text;
                    best.Text = "";
                }
            }
            // 收尾：移除已被取走文字的标签（它们的内容已挂到控件上），其余标签全部保留为内容文本。
            // 这里不再按几何位置二次删除——按位置删会把「落在控件内但并未配对成功」的文字直接丢掉。
            for (int i = controls.Count - 1; i >= 0; i--)
            {
                if (controls[i].Kind == UiControlKind.Label && controls[i].Text.Length == 0)
                    controls.RemoveAt(i);
            }
        }

        /// <summary>
        /// 把登记的悬停提示挂到控件上：优先挂给矩形完全相同的控件；没有完全相同的，挂给包含该矩形的最小控件。
        /// 同一矩形登记了多条时取最长的一条——最长的通常是最具体的说明。
        /// </summary>
        private void AttachTooltips(List<UiControlInfo> controls)
        {
            foreach (var (rect, window, text) in _tips)
            {
                UiControlInfo? exact = null, container = null;
                foreach (var c in controls)
                {
                    if (c.Kind == UiControlKind.Label || c.Kind == UiControlKind.ScrollView) continue;
                    if (!ReferenceEquals(c.Window, window)) continue;
                    if (c.Rect == rect)
                    {
                        if (exact == null || text.Length > exact.Tooltip.Length) exact = c;
                    }
                    else if (Encloses(c.Rect, rect) && (container == null || Area(c.Rect) < Area(container.Rect)))
                    {
                        container = c;
                    }
                }
                var target = exact ?? container;
                if (target != null && text.Length > target.Tooltip.Length)
                    target.Tooltip = text;
            }
        }

        private static float Area(Rect r) => r.width * r.height;

        /// <summary>外层矩形是否完全包住内层矩形（允许极小误差）。</summary>
        private static bool Encloses(Rect outer, Rect inner)
        {
            return inner.xMin >= outer.xMin - GeometryTolerance && inner.xMax <= outer.xMax + GeometryTolerance
                && inner.yMin >= outer.yMin - GeometryTolerance && inner.yMax <= outer.yMax + GeometryTolerance;
        }

        private static float IntersectionArea(Rect a, Rect b)
        {
            float w = Mathf.Min(a.xMax, b.xMax) - Mathf.Max(a.x, b.x);
            float h = Mathf.Min(a.yMax, b.yMax) - Mathf.Max(a.y, b.y);
            return (w <= 0f || h <= 0f) ? 0f : w * h;
        }

        /// <summary>缩进的额外级数：沿外层滚动区链数层数。</summary>
        private static int ScrollNesting(UiControlInfo c)
        {
            int depth = 0;
            for (var p = c.ParentScroll; p != null; p = p.ParentScroll)
                depth++;
            return depth;
        }
    }
}

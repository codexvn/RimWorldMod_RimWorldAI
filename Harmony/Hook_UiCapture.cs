using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using RimWorldMCP.Tools;
using SimpleMspServer.Mcp;
using UnityStubs.Gui;
using UnityEngine;
using Verse;

namespace RimWorldMCP.Harmony
{
    /// <summary>
    /// UI 控件帧捕获/覆盖 Hook。收口点分三层：UnityStubs GUI 的底层控件方法（ButtonImpl、Toggle、Slider、
    /// TextFieldImpl、BeginScrollViewImpl、Label、EndScrollView、ProcessPendingWindows）；Verse.Widgets 与
    /// Listing_Standard 里自绘、不经 GUI 底层方法的控件（ButtonInvisible 系列、Checkbox 系列、HorizontalSlider、
    /// SliderLabeled）；以及 TooltipHandler.TipRegion、Root.OnGUI、PrefsData.Apply 三个帧与偏好信号。
    /// 手动 AccessTools.Patch（Hook_Notification 已对程序集 PatchAll，特性式会双重安装）。
    /// </summary>
    [StaticConstructorOnStartup]
    public static class Hook_UiCapture
    {
        private static readonly HarmonyLib.Harmony _harmony = new("RimWorldMCP.UiCapture");

        /// <summary>登记失败的收口点及其原因，静态构造函数结束时汇总成一条日志。</summary>
        private static readonly List<string> _failedRegistrations = new();

        /// <summary>登记的目标方法总数与失败的目标名（不含原因）。登记结束后随必需信号一起回报给引擎，
        /// 引擎把「缺了哪些收口点」写进每份快照的披露行，客户端才知道快照可能不完整。</summary>
        private static int _patchTargets;
        private static readonly List<string> _failedTargets = new();

        /// <summary>登记成功的收口点里，引擎自洽所依赖的那几个；全部登记完后回报给引擎。</summary>
        private static UiCaptureEngine.HookPoint _installedHookPoints;

        static Hook_UiCapture()
        {
            // 带引擎依赖标记的收口点，缺了会让引擎得出与事实矛盾的结果，登记结果必须让引擎知道
            Patch("GUI.ButtonImpl",
                AccessTools.Method(typeof(GUI), "ButtonImpl"),
                nameof(Prefix_ButtonImpl), nameof(Postfix_ButtonImpl));
            Patch("GUI.Toggle(Rect,bool,GUIContent,GUIStyle)",
                AccessTools.Method(typeof(GUI), "Toggle", new[] { typeof(Rect), typeof(bool), typeof(GUIContent), typeof(GUIStyle) }),
                null, nameof(Postfix_Toggle));
            Patch("GUI.HorizontalSlider(Rect,float,float,float)",
                AccessTools.Method(typeof(GUI), "HorizontalSlider", new[] { typeof(Rect), typeof(float), typeof(float), typeof(float) }),
                null, nameof(Postfix_HorizontalSlider));
            Patch("GUI.VerticalSlider(Rect,float,float,float)",
                AccessTools.Method(typeof(GUI), "VerticalSlider", new[] { typeof(Rect), typeof(float), typeof(float), typeof(float) }),
                null, nameof(Postfix_VerticalSlider));
            Patch("GUI.TextFieldImpl",
                AccessTools.Method(typeof(GUI), "TextFieldImpl"),
                nameof(Prefix_TextField), nameof(Postfix_TextField));
            Patch("GUI.BeginScrollViewImpl",
                AccessTools.Method(typeof(GUI), "BeginScrollViewImpl"),
                null, nameof(Postfix_BeginScrollView));
            Patch("GUI.Label(Rect,string,GUIStyle)",
                AccessTools.Method(typeof(GUI), "Label", new[] { typeof(Rect), typeof(string), typeof(GUIStyle) }),
                nameof(Prefix_Label), null);
            Patch("Widgets.ButtonTextWorker",
                AccessTools.Method(typeof(Widgets), "ButtonTextWorker"),
                nameof(Prefix_WidgetButtonLabel), null);
            Patch("Widgets.ButtonInvisible",
                AccessTools.Method(typeof(Widgets), "ButtonInvisible", new[] { typeof(Rect), typeof(bool) }),
                nameof(Prefix_ButtonInvisible), nameof(Postfix_ButtonInvisible));
            Patch("Widgets.HorizontalSlider",
                AccessTools.Method(typeof(Widgets), "HorizontalSlider", new[] { typeof(Rect), typeof(float), typeof(float), typeof(float), typeof(bool), typeof(string), typeof(string), typeof(string), typeof(float) }),
                null, nameof(Postfix_WidgetsHSlider));
            Patch("Widgets.Checkbox(Vector2,ref bool,...)",
                AccessTools.Method(typeof(Widgets), "Checkbox", new[] { typeof(Vector2), typeof(bool).MakeByRefType(), typeof(float), typeof(bool), typeof(bool), typeof(Texture2D), typeof(Texture2D) }),
                null, nameof(Postfix_WidgetsCheckbox));
            Patch("Widgets.CheckboxLabeled",
                AccessTools.Method(typeof(Widgets), "CheckboxLabeled", new[] { typeof(Rect), typeof(string), typeof(bool).MakeByRefType(), typeof(bool), typeof(Texture2D), typeof(Texture2D), typeof(bool), typeof(bool) }),
                nameof(Prefix_CheckboxLabeled), nameof(Postfix_CheckboxLabeled));
            Patch("Widgets.ButtonInvisibleDraggable",
                AccessTools.Method(typeof(Widgets), "ButtonInvisibleDraggable", new[] { typeof(Rect), typeof(bool) }),
                nameof(Prefix_DraggableButton), nameof(Postfix_DraggableButton));
            Patch("Widgets.ToggleInvisibleDraggable",
                AccessTools.Method(typeof(Widgets), "ToggleInvisibleDraggable", new[] { typeof(Rect), typeof(bool).MakeByRefType(), typeof(bool), typeof(bool) }),
                null, nameof(Postfix_ToggleInvisibleDraggable),
                UiCaptureEngine.HookPoint.ToggleApply);
            Patch("Listing_Standard.SliderLabeled",
                AccessTools.Method(typeof(Listing_Standard), "SliderLabeled", new[] { typeof(string), typeof(float), typeof(float), typeof(float), typeof(float), typeof(string) }),
                nameof(Prefix_SliderLabeled), null);
            Patch("TooltipHandler.TipRegion(Rect,TipSignal)",
                AccessTools.Method(typeof(TooltipHandler), "TipRegion", new[] { typeof(Rect), typeof(TipSignal) }),
                nameof(Prefix_TipRegion), null);
            Patch("GUI.EndScrollView(bool)",
                AccessTools.Method(typeof(GUI), "EndScrollView", new[] { typeof(bool) }),
                null, nameof(Postfix_EndScrollView));
            Patch("Verse.PrefsData.Apply",
                AccessTools.Method(typeof(PrefsData), "Apply"),
                null, nameof(Postfix_PrefsApply));
            Patch("GUI.ProcessPendingWindows",
                AccessTools.Method(typeof(GUI), "ProcessPendingWindows"),
                null, nameof(Postfix_ProcessPendingWindows),
                UiCaptureEngine.HookPoint.PassEnd);
            Patch("Verse.Root.OnGUI",
                AccessTools.Method(typeof(Root), "OnGUI"),
                nameof(Prefix_RootOnGUI), nameof(Postfix_RootOnGUI),
                UiCaptureEngine.HookPoint.PassStart);

            UiCaptureEngine.HookPoints = _installedHookPoints;
            UiCaptureEngine.ReportHookRegistration(_patchTargets, _patchTargets - _failedRegistrations.Count, _failedTargets);
            if (_failedRegistrations.Count > 0)
            {
                McpLog.Error(
                    $"[Hook_UiCapture] 有 {_failedRegistrations.Count} 处收口点未能登记，UI 检查与操作工具会不完整或不可用："
                    + string.Join("；", _failedRegistrations));
            }
        }

        /// <summary>
        /// 登记一处补丁，失败只影响这一处。本方法在静态构造函数里调用，异常绝不能冒出去：
        /// 静态构造函数一旦失败，本类型在该进程内永久无法初始化，此前已登记成功的补丁每次被调用都会抛
        /// TypeInitializationException，等于全部界面钩子一起失效。所以找不到目标方法、Harmony 绑定失败
        /// （参数名对不上、重载不唯一等）都只记下原因并返回，让其余补丁照常工作；原因由静态构造函数汇总上报。
        /// hookPoint 标出引擎自洽所依赖的收口点，登记成功才计入回报给引擎的清单。
        /// </summary>
        private static void Patch(string desc, MethodInfo? original, string? prefixName, string? postfixName,
            UiCaptureEngine.HookPoint hookPoint = UiCaptureEngine.HookPoint.None)
        {
            _patchTargets++;
            if (original == null)
            {
                _failedTargets.Add(desc);
                _failedRegistrations.Add($"{desc}（找不到目标方法，游戏版本可能不兼容）");
                return;
            }
            try
            {
                _harmony.Patch(original,
                    prefix: prefixName != null ? new HarmonyMethod(typeof(Hook_UiCapture), prefixName) : null,
                    postfix: postfixName != null ? new HarmonyMethod(typeof(Hook_UiCapture), postfixName) : null);
                _installedHookPoints |= hookPoint;
            }
            catch (Exception ex)
            {
                _failedTargets.Add(desc);
                _failedRegistrations.Add($"{desc}（{ToolRegistry.FormatExceptionChain(ex)}）");
            }
        }

        /// <summary>
        /// 引擎处于会话之中，且本遍是重绘遍。界面代码在布局、输入等非重绘的事件遍里同样会执行一遍，而引擎只结算重绘遍
        /// （见 UiCaptureEngine.OnUiPassEnd）：在非重绘遍里登记的控件不会进入任何快照，触发也只在重绘遍里进行。
        /// </summary>
        private static bool ActiveAndRepaint()
        {
            if (!UiCaptureEngine.Active) return false;
            var ev = Event.current;
            return ev != null && ev.type == EventType.Repaint;
        }

        private static bool ObscuredNow => GuiBackend.Current?.InlineControlsObscured ?? false;

        private static void Prefix_ButtonImpl(Rect position, GUIContent content)
        {
            if (!ActiveAndRepaint()) return;
            UiCaptureEngine.RecordButton(position, content?.text ?? "", ObscuredNow);
        }

        private static void Postfix_ButtonImpl(ref bool __result, Rect position)
        {
            if (!ActiveAndRepaint()) return;
            UiCaptureEngine.ConsumeButton(ref __result, position);
        }

        private static void Postfix_Toggle(ref bool __result, Rect position, bool value, GUIContent content)
        {
            if (!ActiveAndRepaint()) return;
            UiCaptureEngine.UpgradeToToggle(position, content?.text ?? "", value);
        }

        private static void Postfix_HorizontalSlider(ref float __result, Rect position, float value, float leftValue, float rightValue)
        {
            if (!ActiveAndRepaint()) return;
            UiCaptureEngine.RecordSlider(position, value, new FloatRange(leftValue, rightValue), ObscuredNow);
            UiCaptureEngine.ConsumeSlider(ref __result, position);
        }

        private static void Postfix_WidgetsHSlider(ref float __result, Rect rect, float value, float min, float max, string label)
        {
            if (!ActiveAndRepaint()) return;
            var text = label ?? UiCaptureEngine.TakeSliderLabel();
            UiCaptureEngine.RecordSlider(rect, value, new FloatRange(min, max), ObscuredNow, text);
            UiCaptureEngine.ConsumeSlider(ref __result, rect);
        }

        private static void Prefix_SliderLabeled(string label)
        {
            if (!ActiveAndRepaint()) return;
            UiCaptureEngine.NoteSliderLabel(label ?? "");
        }

        private static void Prefix_TipRegion(Rect rect, TipSignal tip)
        {
            // 原方法只在鼠标悬停时才处理，前缀先于它执行，所以不依赖鼠标位置，后台运行时同样能取到。
            // 用不到说明的捕获（覆盖前的核对遍）在这里就返回：取值委托是游戏本来不会在此刻调用的，能不调就不调。
            if (!ActiveAndRepaint() || !UiCaptureEngine.WantsTooltips) return;
            string? text = ResolveTipText(rect, tip);
            if (!string.IsNullOrEmpty(text)) UiCaptureEngine.NoteTip(rect, text);
        }

        /// <summary>
        /// 取悬停提示的文字：现成文本优先，text 为 null 或空白时才是取值委托给出的说明，调用委托取字符串。
        /// 取值委托是游戏本来只在鼠标悬停时才调用的，它抛异常时记下矩形与所属窗口并放弃这一条，不中断整遍捕获。
        /// </summary>
        private static string? ResolveTipText(Rect rect, TipSignal tip)
        {
            if (UiCaptureEngine.IsFailedTip(rect)) return null;
            try
            {
                return string.IsNullOrWhiteSpace(tip.text) ? tip.textGetter?.Invoke() : tip.text;
            }
            catch (Exception ex)
            {
                UiCaptureEngine.ReportTipFailure(rect, ToolRegistry.FormatExceptionChain(ex));
                return null;
            }
        }

        private static void Postfix_WidgetsCheckbox(Vector2 topLeft, ref bool checkOn, float size, bool disabled)
        {
            if (!ActiveAndRepaint()) return;
            UiCaptureEngine.RecordCheckbox(new Rect(topLeft.x, topLeft.y, size, size), checkOn, disabled);
        }

        private static void Prefix_CheckboxLabeled(string label, bool checkOn)
        {
            if (!ActiveAndRepaint()) return;
            UiCaptureEngine.NoteCheckboxLabel(label ?? "");
        }

        private static void Postfix_CheckboxLabeled(bool checkOn)
        {
            if (!ActiveAndRepaint()) return;
            UiCaptureEngine.ApplyCheckboxLabel(checkOn);
        }

        private static void Prefix_DraggableButton(Rect butRect)
        {
            if (!ActiveAndRepaint()) return;
            UiCaptureEngine.RecordDraggableButton(butRect);
        }

        private static void Postfix_DraggableButton(ref Widgets.DraggableResult __result, Rect butRect)
        {
            if (!ActiveAndRepaint()) return;
            UiCaptureEngine.ConsumeDraggableButton(ref __result, butRect);
        }

        private static void Postfix_ToggleInvisibleDraggable(Rect rect, ref bool checkOn)
        {
            if (!ActiveAndRepaint()) return;
            UiCaptureEngine.OnToggleDrawn(rect, ref checkOn);
        }

        private static void Postfix_VerticalSlider(ref float __result, Rect position, float value, float topValue, float bottomValue)
        {
            if (!ActiveAndRepaint()) return;
            UiCaptureEngine.RecordSlider(position, value, new FloatRange(topValue, bottomValue), ObscuredNow);
            UiCaptureEngine.ConsumeSlider(ref __result, position);
        }

        private static void Prefix_TextField(Rect rect, string text)
        {
            if (!ActiveAndRepaint()) return;
            UiCaptureEngine.RecordTextField(rect, text ?? "", ObscuredNow);
        }

        private static void Postfix_TextField(ref string __result, Rect rect)
        {
            if (!ActiveAndRepaint()) return;
            UiCaptureEngine.ConsumeTextField(ref __result, rect);
        }

        private static void Postfix_BeginScrollView(ref Vector2 __result, Rect position, Vector2 scrollPosition, Rect viewRect)
        {
            if (!ActiveAndRepaint()) return;
            UiCaptureEngine.RecordScrollView(position, scrollPosition, viewRect);
            UiCaptureEngine.ConsumeScrollView(ref __result, position);
        }

        private static void Prefix_Label(Rect position, string text)
        {
            if (!ActiveAndRepaint()) return;
            UiCaptureEngine.NoteLabel(position, text);
        }

        private static void Prefix_WidgetButtonLabel(Rect rect, string label)
        {
            if (!ActiveAndRepaint()) return;
            UiCaptureEngine.NoteWidgetButtonLabel(rect, label ?? "");
        }

        private static void Prefix_ButtonInvisible()
        {
            if (!ActiveAndRepaint()) return;
            UiCaptureEngine.NoteInvisibleButton();
        }

        private static void Postfix_ButtonInvisible()
        {
            if (!ActiveAndRepaint()) return;
            UiCaptureEngine.MarkInvisibleButtonDrawn();
        }

        private static void Postfix_EndScrollView()
        {
            if (!UiCaptureEngine.Active) return;
            UiCaptureEngine.OnScrollViewEnd();
        }

        private static void Postfix_PrefsApply()
        {
            // 游戏读档/偏好应用会把玩家偏好写回引擎设置；后台 AI 操作依赖 runInBackground，重置即静默失效
            if (!Application.runInBackground)
            {
                McpLog.Info("[UiCapture] 检测到 runInBackground 被偏好应用重置，已恢复为 true");
                Application.runInBackground = true;
            }
        }

        private static void Postfix_ProcessPendingWindows()
        {
            // 窗口体经 GUI.Window 登记后延迟到 ProcessPendingWindows 才真正绘制（晚于 Root.OnGUI），
            // 帧完成信号必须挂在本调用之后才能覆盖「屏幕控件 + 窗口体」完整一遍绘制
            try
            {
                // 传入的是遍结束时读到的事件类型，与本遍开始时记下的类型不一致就说明遍中途有代码调用了 Event.current.Use()
                UiCaptureEngine.OnUiPassEnd(IsRepaintPass());
            }
            catch (Exception ex)
            {
                // 结算中途抛异常时引擎还停在武装状态：交由引擎记下带定位键的原因、让请求带着真实原因结束并复位。
                // 这里不拦的话异常会穿进游戏的界面循环，而请求要等到超时才收到一句失实的「未见任何控件」。
                UiCaptureEngine.AbortPending(ToolRegistry.FormatExceptionChain(ex));
            }
        }

        /// <summary>
        /// 本遍是否是重绘遍，按事件的原始类型判断，与 GUI.RunPendingWindows 判断重绘遍的写法一致。
        /// 只在 Root.OnGUI 的前缀里读一次：此后界面代码可能调用 Event.current.Use()，兼容层的 Use() 会把 type 与 rawType 一并改成 used。
        /// </summary>
        private static bool IsRepaintPass()
        {
            var ev = Event.current;
            return ev != null && ev.rawType == EventType.Repaint;
        }

        private static void Prefix_RootOnGUI()
        {
            if (!UiCaptureEngine.Active) return;
            UiCaptureEngine.OnPassBeginning(IsRepaintPass());
        }

        private static void Postfix_RootOnGUI()
        {
            // Root.OnGUI 返回时屏幕区域控件已经画完，窗口体还没有开始画：窗口体是它登记下去、在之后的
            // GUI.ProcessPendingWindows 里才绘制的。这里不是遍的终点，遍内记录要原样留给帧完成信号；
            // 只做武装超时检查，并识别「上一遍没有等到帧完成信号」的情况。
            UiCaptureEngine.OnRootGuiReturned();
        }
    }
}

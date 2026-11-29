using System;
using System.Reflection;
using HarmonyLib;
using UnityStubs.Rendering;

namespace RimWorldMCP.Tools
{
    /// <summary>
    /// 经反射访问引擎的窗口：请求它重绘一次，读它当前是否呈现画面。只供主线程调用，引擎自己要求这两件事在应用线程上做。
    /// 截帧命令要等引擎渲染下一帧才完成，而引擎在窗口不呈现画面时不渲染（显示器关闭、会话被锁定、窗口最小化都是这样），
    /// 所以每次截帧都请求一次重绘。窗口对象没有公开的入口，只能从截帧后端一路找过去：
    /// 截帧后端的私有字段 _app 是引擎应用对象，它上面的公开属性 Window 是窗口。
    /// 引擎的类型不在 mod 引用的程序集里，只能按名字经反射访问；游戏更新后成员若改名，这里会失败并如实报告。
    /// 每个成员只查找一次。失败分两种。成员找不到在一个进程里不会恢复：原因记下来沿用，之后不再查找，也不再记日志。
    /// 其余的失败可能只是暂时的，例如截帧后端和窗口对象在引擎启动的过程中才建立起来，或者调用时抛出了异常：
    /// 这一种每次都记日志，下次调用照常重试。截图是显式的工具调用，不在每一帧的路径上，反复失败也不会刷屏。
    /// </summary>
    internal static class EngineWindow
    {
        private static FieldInfo? _appField;
        private static PropertyInfo? _windowProperty;
        private static MethodInfo? _requestRedrawMethod;
        private static PropertyInfo? _shouldPresentProperty;
        /// <summary>有成员在游戏程序集里找不到时记下的原因。为 null 表示还没有遇到过</summary>
        private static string? _missingMember;
        /// <summary>取不到窗口对象时写进日志的说明</summary>
        private const string FailureLog = "取不到引擎窗口，截帧时没法让引擎渲染下一帧，也没法判断它是否在渲染画面";

        /// <summary>
        /// 主线程：请求引擎窗口重绘一次。引擎收到请求后的下一帧照常渲染，挂着的截帧在这一帧里完成。
        /// 窗口正常显示时每一帧本来就渲染，这个请求不产生任何效果；窗口不呈现画面时，没有它截帧就一直挂着。
        /// 请求到了返回 true；没请求到返回 false，failure 给出原因
        /// </summary>
        public static bool TryRequestRedraw(out string? failure)
        {
            if (!TryGetWindow(out var window, out failure)) return false;
            try
            {
                _requestRedrawMethod!.Invoke(window, null);
                return true;
            }
            catch (Exception ex)
            {
                failure = Report(ex, "向引擎窗口请求重绘失败");
                return false;
            }
        }

        /// <summary>主线程：引擎窗口当前是否呈现画面。读到了返回 true；读不到返回 false，failure 给出原因</summary>
        public static bool TryGetPresenting(out bool presenting, out string? failure)
        {
            presenting = false;
            if (!TryGetWindow(out var window, out failure)) return false;
            try
            {
                presenting = (bool)(_shouldPresentProperty!.GetValue(window)
                           ?? throw new InvalidOperationException("引擎窗口的呈现状态读出来是空值。"));
                return true;
            }
            catch (Exception ex)
            {
                failure = Report(ex, "读不到引擎窗口的呈现状态");
                return false;
            }
        }

        /// <summary>主线程：从截帧后端找到引擎窗口，并把窗口上的两个成员查好。任何一步失败都带着原因返回，不抛异常</summary>
        private static bool TryGetWindow(out object? window, out string? failure)
        {
            window = null;
            failure = _missingMember;
            if (failure != null) return false;
            try
            {
                window = FindWindow();
                failure = null;
                return true;
            }
            catch (Exception ex)
            {
                failure = Report(ex, FailureLog);
                // 成员找不到在一个进程里不会恢复：原因记下来沿用，之后不再查找，也不再记日志。其余的失败不记，下次调用重新来
                if (ex is MemberMissingException) _missingMember = ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 主线程：从截帧后端找到引擎窗口，并把窗口上的两个成员查好，成员按对象的运行时类型各查一次，之后沿用。
        /// 截帧后端只在引擎启动时指定一次，所以按它第一次的类型查到的成员一直适用。
        /// 成员找不到时抛出 MemberMissingException，其余的失败抛出带说明的异常
        /// </summary>
        private static object FindWindow()
        {
            var backend = ScreenCaptureBackend.Current
                ?? throw new InvalidOperationException("游戏当前没有截帧后端（ScreenCaptureBackend.Current 为空）。");
            var backendType = backend.GetType();
            _appField ??= Require(AccessTools.Field(backendType, "_app"),
                $"{backendType.Name} 里找不到字段 _app，游戏更新后它可能改了名。");
            var app = _appField.GetValue(backend)
                ?? throw new InvalidOperationException("截帧后端还没有关联到引擎应用对象（字段 _app 为空）。");
            var appType = app.GetType();
            _windowProperty ??= Require(AccessTools.Property(appType, "Window"),
                $"{appType.Name} 里找不到属性 Window，游戏更新后它可能改了名。");
            var window = _windowProperty.GetValue(app)
                ?? throw new InvalidOperationException("引擎应用对象还没有窗口（属性 Window 为空）。");
            var windowType = window.GetType();
            _requestRedrawMethod ??= Require(AccessTools.Method(windowType, "RequestRedraw", Type.EmptyTypes),
                $"{windowType.Name} 里找不到方法 RequestRedraw，游戏更新后它可能改了名。");
            _shouldPresentProperty ??= Require(AccessTools.Property(windowType, "ShouldPresent"),
                $"{windowType.Name} 里找不到属性 ShouldPresent，游戏更新后它可能改了名。");
            return window;
        }

        /// <summary>成员找不到时抛出带说明的异常，上面按「成员找不到」这一种处理</summary>
        private static T Require<T>(T? member, string message) where T : MemberInfo
        {
            return member ?? throw new MemberMissingException(message);
        }

        /// <summary>记一条带完整异常链的警告，并给出写进失败原因的说明。what 说明做的是哪一步，拼进日志</summary>
        private static string Report(Exception ex, string what)
        {
            // 经反射调用时，目标抛出的异常外面裹着一层 TargetInvocationException，它自己的说明没有信息量，所以取最里面那一层的
            McpLog.Warn($"[take_screenshot] {what}: {ex}");
            return ex.GetBaseException().Message;
        }

        /// <summary>有成员在游戏程序集里找不到。单独成一个类型，好与可能只是暂时的其他失败分开处理</summary>
        private sealed class MemberMissingException : Exception
        {
            public MemberMissingException(string message) : base(message) { }
        }
    }
}

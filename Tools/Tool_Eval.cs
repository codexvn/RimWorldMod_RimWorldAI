using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using DynamicExpresso;
using Verse;

namespace RimWorldMCP.Tools
{
    /// <summary>
    /// 在游戏进程内求值 C# 表达式（DynamicExpresso 反射执行）。
    /// 用于 API 探查与调试：无需为每个接口写专用工具即可验证 1.7 的游戏 API 行为。
    /// </summary>
    public class Tool_Eval : ITool, INoMapRequired
    {
        public string Name => "eval";
        public string Description => "在游戏进程内求值 C# 表达式（DynamicExpresso）。可访问全部已加载程序集的类型与 Find/Current/Prefs 静态类；Defs.DefOf(\"Steel\") 按 defName 取任意 Def。返回结果及其实际类型（截断至 4000 字符）。用于探查与调试。";

        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                expression = new { type = "string", description = "C# 表达式。示例：Find.CurrentMap.Size.x；Defs.DefOf(\"Steel\").label；Find.TickManager.TicksGame" }
            },
            required = new[] { "expression" }
        });

        private static Interpreter? _interpreter;
        private static readonly object InitLock = new();

        /// <summary>首次调用时构建：全量注册游戏两个程序集的导出类型与 BCL 锚点，注入常用静态入口</summary>
        private static Interpreter GetInterpreter()
        {
            if (_interpreter != null) return _interpreter;
            lock (InitLock)
            {
                if (_interpreter != null) return _interpreter;
                var itp = new Interpreter(InterpreterOptions.Default | InterpreterOptions.LambdaExpressions)
                    .EnableReflection();
                // 游戏与 UnityEngine 兼容层的全部公开类型：eval 的主体可用面
                foreach (var anchor in new[] { typeof(Find), typeof(UnityEngine.Vector3) })
                {
                    Type[] types;
                    try { types = anchor.Assembly.GetExportedTypes(); }
                    catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray()!; }
                    foreach (var t in types)
                    {
                        try { itp.Reference(t); }
                        catch (Exception ex) { McpLog.Debug($"[eval] 跳过类型 {t.FullName}: {ex.Message}"); }
                    }
                }
                // BCL 锚点：表达式里常用的工具类型
                foreach (var t in new[]
                         {
                             typeof(Math), typeof(Enumerable), typeof(Convert), typeof(DateTime),
                             typeof(TimeSpan), typeof(Guid), typeof(Uri),
                             typeof(System.Text.RegularExpressions.Regex)
                         })
                    itp.Reference(t);
                // 静态类不能经 SetVariable 传入（会变成 System.Type 值导致成员查找落空），
                // 类型本身已通过 Reference 注册、可直接按名访问静态成员；EvalApi 用别名注册为 Defs
                itp.Reference(typeof(EvalApi), "Defs");
                _interpreter = itp;
                return _interpreter;
            }
        }

        public async Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            if (args == null || !args.Value.TryGetProperty("expression", out var jExpr))
                return ToolResult.Error("缺少必填参数: expression");
            var expression = jExpr.GetString() ?? "";
            if (string.IsNullOrWhiteSpace(expression))
                return ToolResult.Error("expression 不能为空");

            Interpreter itp;
            try { itp = GetInterpreter(); }
            catch (Exception ex) { return ToolResult.Error($"初始化表达式引擎失败: {FormatExceptionChain(ex)}"); }

            return await McpCommandQueue.DispatchAsync(() =>
            {
                try
                {
                    var result = itp.Eval(expression);
                    var text = result == null ? "null" : result.ToString() ?? "null";
                    const int max = 4000;
                    if (text.Length > max)
                        text = text.Substring(0, max) + $"\n…（已截断，完整长度 {text.Length} 字符，请缩小表达式范围）";
                    return ToolResult.Success($"{text}\n\n[{result?.GetType().FullName ?? "null"}]");
                }
                catch (Exception ex)
                {
                    return ToolResult.Error($"求值失败: {FormatExceptionChain(ex)}");
                }
            });
        }

        public (int, int, int, int)? GetTargetRange(JsonElement? args) => null;

        private static string FormatExceptionChain(Exception ex)
        {
            var message = $"{ex.GetType().Name}: {ex.Message}";
            for (var inner = ex.InnerException; inner != null; inner = inner.InnerException)
                message += $" ← {inner.GetType().Name}: {inner.Message}";
            return message;
        }
    }

    /// <summary>eval 工具的静态辅助入口：绕开泛型 DefDatabase&lt;T&gt; 的表达式书写困难</summary>
    public static class EvalApi
    {
        /// <summary>按 defName 在全部 Def 数据库中查找（大小写不敏感），返回第一个命中</summary>
        public static Def? DefOf(string defName)
        {
            foreach (var defType in GenDefDatabase.AllDefTypesWithDatabases())
            {
                foreach (var def in GenDefDatabase.GetAllDefsInDatabaseForDef(defType))
                {
                    if (string.Equals(def.defName, defName, StringComparison.OrdinalIgnoreCase))
                        return def;
                }
            }
            return null;
        }

        /// <summary>按 defName 在全部 Def 数据库中查找，返回所有命中（不同 Def 类型可能重名）</summary>
        public static List<Def> DefsOf(string defName) =>
            GenDefDatabase.AllDefTypesWithDatabases()
                .SelectMany(GenDefDatabase.GetAllDefsInDatabaseForDef)
                .Where(d => string.Equals(d.defName, defName, StringComparison.OrdinalIgnoreCase))
                .ToList();
    }
}

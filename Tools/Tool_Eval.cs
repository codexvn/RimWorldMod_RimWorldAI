using System;
using System.Collections.Concurrent;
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
    public class Tool_Eval : ITool, INoMapRequired, IRawTextTool
    {
        public string Name => "eval";
        public string Description => "在游戏进程内求值 C# 表达式（DynamicExpresso）。类型按简单名称引用，如 BindingFlags、List<int>：已注册游戏程序集的公开类型与常用 .NET 类型（System、System.Reflection、System.Collections、System.Linq），Find/Current/Prefs 静态类可直接访问；Defs.DefOf(\"Steel\") 按 defName 取任意 Def。反射助手用于表达式里写不出来的非公开成员：Defs.GetMember(target, \"name\") 读字段或属性，Defs.SetMember(target, \"name\", value) 写，Defs.Invoke(target, \"method\", args...) 调用；target 传 System.Type 时操作静态成员。返回结果及其实际类型（截断至 4000 字符）。用于探查与调试。";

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

        /// <summary>
        /// 表达式里按简单名称引用的常用 .NET 类型。
        /// 集合接口只收泛型版本：引擎按简单名称查找类型，同时存在非泛型的 IEnumerable 时，IEnumerable&lt;T&gt; 转换会因参数数量不符而失败
        /// </summary>
        private static readonly Type[] ClrTypes =
        {
            // System
            typeof(Type), typeof(Array), typeof(Enum), typeof(Activator),
            typeof(Exception), typeof(ArgumentException), typeof(ArgumentNullException),
            typeof(InvalidOperationException), typeof(NotSupportedException),
            typeof(StringComparison), typeof(StringComparer),
            typeof(Math), typeof(Convert), typeof(DateTime), typeof(TimeSpan), typeof(Guid), typeof(Uri),
            // System.Reflection
            typeof(BindingFlags), typeof(MemberInfo), typeof(FieldInfo), typeof(PropertyInfo), typeof(MethodBase),
            typeof(MethodInfo), typeof(ConstructorInfo), typeof(ParameterInfo),
            // System.Collections.Generic、System.Collections.Concurrent、System.Linq
            typeof(IEnumerable<>), typeof(ICollection<>), typeof(IList<>), typeof(IDictionary<,>), typeof(IReadOnlyList<>), typeof(IReadOnlyDictionary<,>),
            typeof(List<>), typeof(Dictionary<,>), typeof(HashSet<>), typeof(Queue<>), typeof(Stack<>), typeof(KeyValuePair<,>),
            typeof(ConcurrentQueue<>), typeof(ConcurrentDictionary<,>),
            typeof(Enumerable), typeof(IGrouping<,>), typeof(IOrderedEnumerable<>),
            // System.Text.RegularExpressions
            typeof(System.Text.RegularExpressions.Regex)
        };

        /// <summary>首次调用时构建：全量注册游戏两个程序集的导出类型与常用 .NET 类型，注入常用静态入口</summary>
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
                foreach (var t in ClrTypes)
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

    /// <summary>
    /// eval 工具的静态辅助入口：绕开泛型 DefDatabase&lt;T&gt; 的表达式书写困难；
    /// 反射助手负责表达式里写不出来的非公开成员访问
    /// </summary>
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

        /// <summary>读取字段或属性，公开与非公开、实例与静态均可。target 为 System.Type 时读取其静态成员</summary>
        public static object? GetMember(object target, string name)
        {
            var (owner, instance) = ResolveOwner(target);

            var field = HarmonyLib.AccessTools.Field(owner, name);
            if (field != null) return field.GetValue(instance);

            var property = HarmonyLib.AccessTools.Property(owner, name);
            if (property == null) throw new MissingMemberException(owner.FullName, name);

            var getter = property.GetGetMethod(nonPublic: true);
            if (getter == null) throw new MissingMethodException($"{owner.FullName} 的属性 {name} 没有可用的 getter");
            return getter.Invoke(instance, null);
        }

        /// <summary>写入字段或属性，公开与非公开、实例与静态均可。target 为 System.Type 时写入其静态成员</summary>
        public static void SetMember(object target, string name, object? value)
        {
            var (owner, instance) = ResolveOwner(target);

            var field = HarmonyLib.AccessTools.Field(owner, name);
            if (field != null)
            {
                field.SetValue(instance, value);
                return;
            }

            var property = HarmonyLib.AccessTools.Property(owner, name);
            if (property == null) throw new MissingMemberException(owner.FullName, name);

            var setter = property.GetSetMethod(nonPublic: true);
            if (setter == null) throw new MissingMethodException($"{owner.FullName} 的属性 {name} 没有可用的 setter");
            setter.Invoke(instance, new[] { value });
        }

        /// <summary>
        /// 按名称调用方法，公开与非公开、实例与静态均可，按实参的运行时类型匹配重载。
        /// 不支持泛型方法。target 为 System.Type 时调用其静态方法
        /// </summary>
        public static object? Invoke(object target, string method, params object?[]? arguments)
        {
            var (owner, instance) = ResolveOwner(target);
            var args = arguments ?? new object?[0];
            return ResolveMethod(owner, method, args).Invoke(instance, args);
        }

        private static (Type Type, object? Instance) ResolveOwner(object target)
        {
            if (target is Type type) return (type, null);
            return (target?.GetType() ?? throw new ArgumentNullException(nameof(target)), target);
        }

        /// <summary>在类型及其基类型的全部方法里，选出名称相同、形参与实参数量和类型都相容的非泛型那一个</summary>
        private static MethodInfo ResolveMethod(Type type, string method, object?[] arguments)
        {
            var candidates = new List<MethodInfo>();
            for (var current = type; current != null; current = current.BaseType)
            {
                var declared = current.GetMethods(HarmonyLib.AccessTools.all | BindingFlags.DeclaredOnly).Where(m => m.Name == method).ToList();
                // 派生类里已有同签名的方法时跳过基类的那个，重写和方法隐藏都解析到派生类的实现
                candidates.AddRange(declared.Where(m => !candidates.Any(found => SameSignature(found, m))));
            }

            if (candidates.Count == 0) throw new MissingMethodException($"{type.FullName} 中没有名为 {method} 的方法");

            var applicable = candidates.Where(IsApplicable).ToList();
            if (applicable.Count == 1) return applicable[0];

            var reason = applicable.Count == 0 ? "没有与实参相容的非泛型重载" : "有多个相容的重载";
            throw new MissingMethodException($"{type.FullName}.{method} {reason}: {string.Join("; ", candidates.Select(m => m.ToString()))}");

            bool IsApplicable(MethodInfo candidate)
            {
                if (candidate.ContainsGenericParameters) return false;
                var parameters = candidate.GetParameters();
                return parameters.Length == arguments.Length
                       && parameters.Select((parameter, i) => Accepts(parameter, arguments[i])).All(accepted => accepted);
            }
        }

        private static bool SameSignature(MethodInfo first, MethodInfo second) =>
            first.GetParameters().Select(p => p.ParameterType).SequenceEqual(second.GetParameters().Select(p => p.ParameterType));

        private static bool Accepts(ParameterInfo parameter, object? argument)
        {
            if (argument == null) return !parameter.ParameterType.IsValueType || Nullable.GetUnderlyingType(parameter.ParameterType) != null;
            return parameter.ParameterType.IsInstanceOfType(argument);
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RimWorldMCP.Harmony;
using RimWorldMCP.Helpers;
using RimWorldMCP.MapRendering;
using SimpleMspServer.Mcp;
using Verse;

namespace RimWorldMCP.Tools
{
    public class ToolRegistry : SimpleMspServer.Mcp.IToolProvider
    {
        string SimpleMspServer.Mcp.IToolProvider.ProviderName => "RimWorldMCP";
        private readonly Dictionary<string, ITool> _tools = new();
        public IReadOnlyDictionary<string, ITool> AllTools => _tools;

        /// <summary>并发控制：任何时候只允许一个工具在 MCP Server 侧执行</summary>
        private static readonly SemaphoreSlim _gate = new(1, 1);

        private readonly List<ResourceDefinition> _resources = new();
        private readonly Dictionary<string, string> _guideFiles = new();

        /// <summary>自动扫描：支持 GetTargetRange 返回非 null 坐标的工具名称集合</summary>
        private static readonly HashSet<string> s_cameraToolNames = new();

        static ToolRegistry()
        {
            try
            {
                foreach (var type in typeof(ToolRegistry).Assembly.GetTypes())
                {
                    if (!typeof(ITool).IsAssignableFrom(type) || type.IsInterface || type.IsAbstract)
                        continue;
                    try
                    {
                        var tool = (ITool)Activator.CreateInstance(type);
                        if (tool.Name == "move_camera") continue; // 跳过自身
                        using var doc = JsonDocument.Parse("{\"pos_x\":0,\"pos_y\":0}");
                        if (tool.GetTargetRange(doc.RootElement) != null)
                            s_cameraToolNames.Add(tool.Name);
                    }
                    catch (Exception ex) { McpLog.Warn($"[ToolRegistry] 测试工具 GetTargetRange 失败 ({type.Name}): {FormatExceptionChain(ex)}"); }
                }
            }
            catch (Exception ex) { McpLog.Warn($"[ToolRegistry] 反射扫描 Tool 失败: {FormatExceptionChain(ex)}"); }
        }

        /// <summary>获取所有支持自动移动视角的工具名称（已排序）</summary>
        public static IReadOnlyList<string> CameraToolNames => s_cameraToolNames.OrderBy(n => n).ToList();

        public void Register(ITool tool)
        {
            _tools[tool.Name] = tool;
        }

        public void RegisterResource(string uri, string name, string description)
        {
            _resources.Add(new ResourceDefinition
            {
                Uri = uri,
                Name = name,
                Description = description,
                MimeType = "text/plain"
            });
        }

        /// <summary>
        /// 扫描 mod 目录下的 Guides/（向导：领域知识 skills 与系统提示词），以 MCP resources 暴露。
        /// 客户端通过 resources/list 发现、resources/read 读取，URI 形如 guide://skills/base-building。
        /// </summary>
        public void LoadGuideResources()
        {
            try
            {
                var dir = Path.Combine(
                    Path.GetDirectoryName(typeof(ToolRegistry).Assembly.Location) ?? "", "Guides");
                if (!Directory.Exists(dir))
                {
                    McpLog.Warn($"[Guides] 向导目录不存在: {dir}");
                    return;
                }

                foreach (var file in Directory.GetFiles(dir, "*.md", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(dir, file).Replace('\\', '/');
                    var uri = "guide://" + rel;
                    _guideFiles[uri] = file;
                    _resources.Add(new ResourceDefinition
                    {
                        Uri = uri,
                        Name = Path.GetFileNameWithoutExtension(rel),
                        Description = rel.StartsWith("skills/") ? "领域知识向导" : "系统提示词模板",
                        MimeType = "text/markdown"
                    });
                }
                McpLog.Info($"[Guides] 已加载 {_guideFiles.Count} 个向导资源");
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[Guides] 加载向导失败: {ex.GetType().Name}: {ex.Message}");
            }
        }

        public List<ToolDefinition> GetDefinitions()
        {
            return _tools.Values.Select(t =>
            {
                var def = new ToolDefinition
                {
                    Name = t.Name,
                    Description = t.Description,
                    InputSchema = t.InputSchema,
                    Annotations = GetAnnotations(t)
                };
                return def;
            }).OrderBy(t => t.Name).ToList();
        }

        /// <summary>
        /// 只读标注以工具自己声明的 IReadOnlyTool 为准，不按名称前缀推断：名称像查询的工具也可能改动状态，例如 eval。
        /// 只读工具在 McpServiceHost.BuildToolList 里显式输出 destructiveHint=false：
        /// 协议默认值是 true，不显式声明会被严格客户端当成破坏性操作。
        /// </summary>
        private static ToolAnnotations? GetAnnotations(ITool tool)
        {
            return new ToolAnnotations
            {
                ReadOnlyHint = tool is IReadOnlyTool,
                RequiresAdvanceHint = tool is IRequiresAdvanceTick,
            };
        }

        public List<ResourceDefinition> GetResources()
        {
            return _resources;
        }

        public string? ReadResource(string uri)
        {
            return _guideFiles.TryGetValue(uri, out var path)
                ? File.ReadAllText(path)
                : null;
        }

        public async Task<ToolCallResult> ExecuteAsync(string name, JsonElement? args)
        {
            await _gate.WaitAsync();
            try
            {
            if (_tools.TryGetValue(name, out var tool))
            {
                try
                {
                    // 状态预检都在 DispatchAsync 之前拦截，防止主线程不可用时卡死。
                    // 判断必须先看游戏再看地图：Find.CurrentMap 在没有游戏时同样为空，顺序反了「游戏未启动」就永远走不到。
                    // INoMapRequired 的工具不在这里拦截，其中一部分不依赖主线程，在主菜单下也能工作。
                    if (!(tool is INoMapRequired) && Current.Game == null)
                    {
                        return new ToolCallResult
                        {
                            Content = new List<ContentItem>
                            {
                                new() { Type = "text", Text = McpCommandQueue.GameNotStartedMessage }
                            },
                            IsError = true
                        };
                    }

                    // 地图加载守卫（Find.CurrentMap 是简单字段读取，线程安全无需 DispatchAsync）
                    if (!(tool is INoMapRequired) && Find.CurrentMap == null)
                    {
                        return new ToolCallResult
                        {
                            Content = new List<ContentItem>
                            {
                                new() { Type = "text", Text = "当前不在地图内（世界地图界面或地图加载中），请先进入殖民地地图。" }
                            },
                            IsError = true
                        };
                    }
                    if (!(tool is INoMapRequired) && LongEventHandler.ForcePause)
                    {
                        return new ToolCallResult
                        {
                            Content = new List<ContentItem>
                            {
                                new() { Type = "text", Text = "游戏正在加载中，主线程暂时不可用，请稍后重试。" }
                            },
                            IsError = true
                        };
                    }

                    // 自动移动视角 + 观察覆盖层 — 必须 Dispatch 到主线程（GetTargetRange 访问游戏数据）
                    var targetRange = tool is INoMapRequired ? null
                        : await McpCommandQueue.DispatchAsync(() => tool.GetTargetRange(args));
                    if (targetRange != null)
                    {
                        var settings = RimWorldMCPMod.Instance?.Settings;
                        if (settings?.AutoMoveCamera == true)
                            await CameraHelper.MoveToRange(targetRange.Value.minX, targetRange.Value.minZ, targetRange.Value.maxX, targetRange.Value.maxZ);
                        if (settings?.AutoObserveOverlay == true)
                            await McpCommandQueue.DispatchAsync(() =>
                            {
                                AiObservationOverlay.Show(Find.CurrentMap, CellRect.FromLimits(targetRange.Value.minX, targetRange.Value.minZ, targetRange.Value.maxX, targetRange.Value.maxZ), tool.Name);
                                return true;
                            });
                    }

                    var result = await ExecuteToolAsync(tool, args);

                    var content = new List<ContentItem>();
                    if (result.ImageData is { Length: > 0 })
                    {
                        content.Add(new ContentItem
                        {
                            Type = "image",
                            Data = Convert.ToBase64String(result.ImageData),
                            MimeType = result.ImageMimeType ?? "image/png"
                        });
                    }
                    // 游戏文本带着给界面用的富文本标记（品质与人名的颜色、信件里的名字标签），对模型没有用处，只占 token。
                    // 在结果交给客户端的这最后一处统一去掉，各工具不必各自处理；输出本身就是代码或原值的工具声明 IRawTextTool 豁免
                    content.Add(new ContentItem { Type = "text", Text = tool is IRawTextTool ? result.Text : PlainTextHelper.Strip(result.Text) });

                    return new ToolCallResult
                    {
                        Content = content,
                        IsError = result.IsError
                    };
                }
                catch (MainThreadUnavailableException ex)
                {
                    // 停在主菜单是可预期的状态，直接把原因原样告知即可；仍记一条调试日志，意外触发时留得下痕迹
                    McpLog.Debug($"[ToolRegistry] 主菜单下调度被拒绝 ({name}): {FormatExceptionChain(ex)}");
                    return new ToolCallResult
                    {
                        Content = new List<ContentItem> { new() { Type = "text", Text = ex.Message } },
                        IsError = true
                    };
                }
                catch (Exception ex)
                {
                    McpLog.Warn($"[ToolRegistry] Tool 执行异常 ({name}): {FormatExceptionChain(ex)}");
                    return new ToolCallResult
                    {
                        Content = new List<ContentItem>
                        {
                            new() { Type = "text", Text = $"Tool 执行异常: {FormatExceptionChain(ex)}" }
                        },
                        IsError = true
                    };
                }
            }

            return new ToolCallResult
            {
                Content = new List<ContentItem>
                {
                    new()
                    {
                        Type = "text",
                        Text = $"未知工具: {name}。可用工具: {string.Join(", ", _tools.Keys)}"
                    }
                },
                IsError = true
            };
            }
            finally { _gate.Release(); }
        }

        /// <summary>
        /// 把异常及其内层异常格式化成一行，供日志与错误文本共用。
        /// AggregateException 的内层逐个展开（至少第一层，含各自的 InnerException 链）——
        /// 主线程调度等经 Task 的路径抛出的多是它，只看外层 Message（「One or more errors occurred.」）定位不到真实出错点。
        /// </summary>
        internal static string FormatExceptionChain(Exception ex)
        {
            var message = $"{ex.GetType().Name}: {ex.Message}";
            if (ex is AggregateException aggregate)
            {
                for (int i = 0; i < aggregate.InnerExceptions.Count; i++)
                    message += $" ║ 内层{i + 1}: {FormatExceptionChain(aggregate.InnerExceptions[i])}";
                return message;
            }
            for (var inner = ex.InnerException; inner != null; inner = inner.InnerException)
                message += $" ← {inner.GetType().Name}: {inner.Message}";
            return message;
        }

        /// <summary>
        /// 执行工具本体。标了 IAvailableInMainMenu 的工具在一个允许主菜单调度的作用域内执行：
        /// 它内部发起的 McpCommandQueue.DispatchAsync 在游戏停在主菜单时也照常入队，而不是立即失败。
        /// 其余工具不打开这个作用域，它们在主菜单下的调度会抛 MainThreadUnavailableException。
        /// </summary>
        private static async Task<ToolResult> ExecuteToolAsync(ITool tool, JsonElement? args)
        {
            if (tool is not IAvailableInMainMenu)
                return await tool.ExecuteAsync(args);

            using var _ = McpCommandQueue.AllowDispatchInMainMenu();
            return await tool.ExecuteAsync(args);
        }
    }
}

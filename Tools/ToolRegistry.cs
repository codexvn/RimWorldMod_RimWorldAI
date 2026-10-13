using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RimWorldMCP.Harmony;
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

        private static ToolAnnotations? GetAnnotations(ITool tool)
        {
            var readOnly = tool.Name.StartsWith("get_") || tool.Name.StartsWith("list_");
            var destructive = !readOnly;
            var requiresAdvance = tool is IRequiresAdvanceTick;
            return new ToolAnnotations
            {
                ReadOnlyHint = readOnly,
                DestructiveHint = destructive,
                RequiresAdvanceHint = requiresAdvance,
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
                    // 地图加载守卫（Find.CurrentMap 是简单字段读取，线程安全无需 DispatchAsync）
                    if (!(tool is INoMapRequired) && Find.CurrentMap == null)
                    {
                        return new ToolCallResult
                        {
                            Content = new List<ContentItem>
                            {
                                new() { Type = "text", Text = "当前没有已加载的地图，请先加载游戏存档或开始新游戏。" }
                            },
                            IsError = true
                        };
                    }

                    // 游戏状态预检：在所有 DispatchAsync 之前拦截，防止主线程不可用时卡死
                    if (!(tool is INoMapRequired) && Current.Game == null)
                    {
                        return new ToolCallResult
                        {
                            Content = new List<ContentItem>
                            {
                                new() { Type = "text", Text = "游戏未启动（当前在主菜单）。请先开始新游戏或加载存档。" }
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

                    var result = await tool.ExecuteAsync(args);

                    // 工具结束时补推剩余通知
                    try
                    {
                        await McpCommandQueue.DispatchAsync(() =>
                        {
                            NotificationBus.DrainFormatted();
                            return true;
                        });
                    }
                    catch (Exception ex) { McpLog.Warn($"[ToolRegistry] 自动追踪事件调度失败: {FormatExceptionChain(ex)}"); }

                    return new ToolCallResult
                    {
                        Content = new List<ContentItem>
                        {
                            new() { Type = "text", Text = result.Text }
                        },
                        IsError = result.IsError
                    };
                }
                catch (Exception ex)
                {
                    McpLog.Warn($"[ToolRegistry] Tool 执行异常 ({name}): {FormatExceptionChain(ex)}");
                    return new ToolCallResult
                    {
                        Content = new List<ContentItem>
                        {
                            new() { Type = "text", Text = $"Tool 执行异常: {ex.GetType().Name}: {ex.Message}" }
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

        private static string FormatExceptionChain(Exception ex)
        {
            var message = $"{ex.GetType().Name}: {ex.Message}";
            for (var inner = ex.InnerException; inner != null; inner = inner.InnerException)
                message += $" ← {inner.GetType().Name}: {inner.Message}";
            return message;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using RimWorldMCP.Helpers;

namespace RimWorldMCP.Tools
{
    /// <summary>list_saves 工具：列出本机可加载的存档，供 load_game 选取。只读文件系统，不依赖已加载的存档。</summary>
    public class Tool_ListSaves : ITool, INoMapRequired, IReadOnlyTool
    {
        private const int DefaultPageSize = 10;
        private const int MaxPageSize = 50;

        public string Name => "list_saves";

        public string Description =>
            "列出本机可加载的存档（名称、保存时间、大小），最近保存的排在前面，分页返回。" +
            "用 load_game 加载其中的一个，传入这里的名称。";

        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                page = new { type = "integer", description = "页码，默认 1" },
                page_size = new { type = "integer", description = $"每页存档数，默认 {DefaultPageSize}，最大 {MaxPageSize}" }
            }
        });

        public Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            var (page, pageSize, pagingError) = ParsePaging(args);
            if (pagingError != null)
                return Task.FromResult(ToolResult.Error(pagingError));
            IReadOnlyList<SaveFileInfo> saves;
            try
            {
                saves = SaveFileCatalog.ListSaves();
            }
            catch (Exception ex)
            {
                McpLog.Error($"[ListSaves] 读取存档目录失败: {ToolRegistry.FormatExceptionChain(ex)}");
                return Task.FromResult(ToolResult.Error($"读取存档目录失败: {ex.GetType().Name}: {ex.Message}"));
            }

            if (saves.Count == 0)
                return Task.FromResult(ToolResult.Success("没有找到任何存档。"));

            var totalPages = (saves.Count + pageSize - 1) / pageSize;
            if (page > totalPages)
                return Task.FromResult(ToolResult.Error($"第 {page} 页超出范围，共 {totalPages} 页（{saves.Count} 个存档）。"));

            var pageSaves = saves.Skip((page - 1) * pageSize).Take(pageSize).ToList();
            var sb = new StringBuilder();
            sb.AppendLine($"## 存档（共 {saves.Count} 个）");
            sb.AppendLine();
            sb.AppendLine("| 名称 | 保存时间 | 大小 |");
            sb.AppendLine("|------|---------|------|");
            foreach (var save in pageSaves)
                sb.AppendLine($"| {EscapeTableCell(save.Name)} | {FormatTime(save.LastWriteTime)} | {FormatSize(save.SizeBytes)} |");

            if (page < totalPages)
                sb.AppendLine($"第 {page}/{totalPages} 页 | page={page + 1} 下一页");

            return Task.FromResult(ToolResult.Success(sb.ToString().TrimEnd()));
        }

        private static (int Page, int PageSize, string? Error) ParsePaging(JsonElement? args)
        {
            int page = 1, pageSize = DefaultPageSize;
            if (args.HasValue)
            {
                if (args.Value.TryGetProperty("page", out var jPage))
                {
                    // TryGetInt32 在 ValueKind 不是 Number 时会抛 InvalidOperationException，必须先判类型
                    if (jPage.ValueKind != JsonValueKind.Number || !jPage.TryGetInt32(out var p))
                        return (page, pageSize, "page 需要整数（从 1 开始），收到的是其他类型的值。");
                    page = Math.Max(1, p);
                }
                if (args.Value.TryGetProperty("page_size", out var jSize))
                {
                    if (jSize.ValueKind != JsonValueKind.Number || !jSize.TryGetInt32(out var s))
                        return (page, pageSize, "page_size 需要整数，收到的是其他类型的值。");
                    pageSize = Math.Clamp(s, 1, MaxPageSize);
                }
            }
            return (page, pageSize, null);
        }

        /// <summary>表格单元格里的竖线会把列结构拆坏，按 Markdown 规则转义。</summary>
        private static string EscapeTableCell(string text) => text.Replace("|", "\\|");

        private static string FormatTime(DateTime time) =>
            time.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

        private static string FormatSize(long bytes) => $"{bytes / 1024f / 1024f:F1} MB";

        public (int minX, int minZ, int maxX, int maxZ)? GetTargetRange(JsonElement? args) => null;
    }
}

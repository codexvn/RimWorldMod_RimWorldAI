using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Verse;
using RimWorld;
using RimWorldMCP;
using RimWorldMCP.Helpers;

namespace RimWorldMCP.Tools
{
    public class Tool_GetColonistNeeds : ITool, IReadOnlyTool
    {
        public string Name => "get_colonist_needs";
        public string Description => "获取殖民者心情与需求诊断：当前→目标心情趋势、个人崩溃线、按组汇总的正负想法（含记忆剩余时间与全员共性负向）、期望等级、地图娱乐种类缺口及娱乐厌倦。";
        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                colonist_id = new { type = "integer", description = "殖民者 ID（来自 get_colonists），不传返回全部" },
                colonist_name = new { type = "string", description = "殖民者名称（模糊匹配），不传返回全部" }
            }
        });

        public async Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            int? colonistId = null;
            string nameFilter = "";
            if (args != null)
            {
                if (args.Value.TryGetProperty("colonist_id", out var jId) && jId.TryGetInt32(out var cid))
                    colonistId = cid;
                if (args.Value.TryGetProperty("colonist_name", out var n))
                    nameFilter = n.GetString() ?? "";
            }

            return await McpCommandQueue.DispatchAsync(() =>
            {
                var colonists = PawnsFinder.AllMaps_FreeColonistsSpawned;
                if (colonists == null || colonists.Count == 0)
                    return ToolResult.Success("## 殖民者心情与需求\n\n暂无自由殖民者。");

                bool isFiltered = colonistId.HasValue || !string.IsNullOrEmpty(nameFilter);
                IEnumerable<Pawn> filtered = colonists;
                if (colonistId.HasValue)
                    filtered = colonists.Where(c => c.thingIDNumber == colonistId.Value);
                else if (!string.IsNullOrEmpty(nameFilter))
                    filtered = colonists.Where(c =>
                        c.Name.ToStringShort.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        c.Name.ToStringFull.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) >= 0);

                var items = filtered.OrderBy(p => p.thingIDNumber).ToList();
                if (items.Count == 0)
                    return ToolResult.Success("没有匹配的殖民者。");

                var map = Find.CurrentMap ?? items[0].MapHeld;
                return ToolResult.Success(MoodDiagnosticsHelper.BuildNeedsReport(map, items, isFiltered));
            });
        }

        public (int minX, int minZ, int maxX, int maxZ)? GetTargetRange(JsonElement? args) => null;
    }
}

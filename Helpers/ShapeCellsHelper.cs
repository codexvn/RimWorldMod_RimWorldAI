using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Verse;

namespace RimWorldMCP.Helpers
{
    /// <summary>
    /// 官方 DrawStyle 形状体系的 MCP 入口：把 (shape, 起点, 终点) 解析为格子集。
    /// 全部复用游戏的 DrawStyleDef.DrawStyleWorker（与玩家拖拽绘制完全同口径：
    /// 直线/斜线/实心矩形/矩形边框/实心椭圆/椭圆边框六种官方形状）。
    /// </summary>
    public static class ShapeCellsHelper
    {
        public static readonly string[] StyleNames =
        {
            "FilledRectangle", "EmptyRectangle", "FilledOval", "EmptyOval", "Line", "AngledLine"
        };

        /// <summary>schema 里的 shape 参数定义（各区域类工具共用）。枚举运行时从 DefDatabase 生成，
        /// 自动包含 Designator Shapes 等扩展 mod 注册的额外形状（Circle/Hexagon/SunLamp 等）</summary>
        public static object ShapeProperty => new
        {
            type = "string",
            description = $"放置形状（可选，默认矩形范围）。官方 DrawStyle + 扩展 mod 共 {GetAvailableStyleNames().Count} 种: {string.Join(", ", GetAvailableStyleNames())}。形状由 pos~end 两点确定。"
        };

        /// <summary>运行时获取全部可用形状名（含 mod 扩展）</summary>
        public static List<string> GetAvailableStyleNames() =>
            DefDatabase<DrawStyleDef>.AllDefsListForReading
                .Select(d => d.defName)
                .Where(n => !string.IsNullOrEmpty(n))
                .ToList();

        /// <summary>
        /// 解析形状参数并产出格子集。shape 为空返回 null（调用方维持原矩形行为）；
        /// 未知形状抛 ArgumentException（调用方转 ToolResult.Error）。
        /// </summary>
        public static List<IntVec3>? Resolve(string? shape, IntVec3 start, IntVec3 end)
        {
            if (string.IsNullOrEmpty(shape)) return null;
            var def = DefDatabase<DrawStyleDef>.AllDefsListForReading.FirstOrDefault(d =>
                string.Equals(d.defName, shape, StringComparison.OrdinalIgnoreCase));
            if (def == null)
                throw new ArgumentException($"未知形状 \"{shape}\"，可用: {string.Join(", ", GetAvailableStyleNames().Take(12))}...");
            var cells = new List<IntVec3>();
            def.DrawStyleWorker.Update(start, end, cells);
            // 官方 Dragger 在 Update 后做去重（CanHaveDuplicates 默认 true），对齐口径
            if (def.DrawStyleWorker.CanHaveDuplicates)
                cells = cells.Distinct().ToList();
            return cells;
        }

        /// <summary>从工具参数读 shape 并解析；失败时给出可直接返回的错误文本</summary>
        public static bool TryResolve(JsonElement? args, IntVec3 start, IntVec3 end,
            out List<IntVec3>? cells, out string? error)
        {
            cells = null;
            error = null;
            string? shape = null;
            if (args?.TryGetProperty("shape", out var js) == true)
                shape = js.GetString();
            if (string.IsNullOrEmpty(shape)) return true;
            try
            {
                cells = Resolve(shape, start, end);
                return true;
            }
            catch (ArgumentException ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }
}

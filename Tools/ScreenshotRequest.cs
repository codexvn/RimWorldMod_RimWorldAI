using System.Text.Json;

namespace RimWorldMCP.Tools
{
    /// <summary>闭区间的取景范围。MinZ 为 null 表示纵向位置沿用当前视野</summary>
    internal readonly struct CellRange
    {
        /// <summary>按范围取景时，请求范围四周保留的格数</summary>
        private const float ViewMarginCells = 4f;

        public int MinX { get; }
        public int MaxX { get; }
        public int? MinZ { get; }
        public int? MaxZ { get; }

        public CellRange(int minX, int maxX, int? minZ, int? maxZ)
        {
            MinX = minX;
            MaxX = maxX;
            MinZ = minZ;
            MaxZ = maxZ;
        }

        /// <summary>取景需要覆盖的宽度（格），含四周留白</summary>
        public float FramedWidth => MaxX - MinX + 1 + ViewMarginCells * 2f;
        /// <summary>取景需要覆盖的高度（格），含四周留白；纵向沿用当前视野时为 0</summary>
        public float FramedHeight => MinZ.HasValue ? MaxZ!.Value - MinZ.Value + 1 + ViewMarginCells * 2f : 0f;
        public float CenterX => (MinX + MaxX + 1) / 2f;
        /// <summary>范围的纵向中心；纵向沿用当前视野时为 null</summary>
        public float? CenterZ => MinZ.HasValue ? (MinZ.Value + MaxZ!.Value + 1) / 2f : null;
    }

    /// <summary>一次截图请求的参数。Range 为 null 表示截取当前视野，镜头不动</summary>
    internal sealed class ScreenshotRequest
    {
        public CellRange? Range { get; }
        public string FileName { get; }
        public bool Grid { get; }

        private ScreenshotRequest(CellRange? range, string fileName, bool grid)
        {
            Range = range;
            FileName = fileName;
            Grid = grid;
        }

        /// <summary>
        /// 仅解析坐标范围参数（pos_x/end_x/pos_y/end_y），默认叠加坐标网格。供 advance_tick 自动截图复用。
        /// requireFullRange=true 时四个坐标全部必填。
        /// </summary>
        public static ScreenshotRequest? ParseRange(JsonElement? args, out string? error, bool requireFullRange = false)
        {
            if (!TryParseRange(args, out var range, out error))
                return null;
            if (requireFullRange && (range == null || !range.Value.MinZ.HasValue))
            {
                error = "已开启 advance_tick 自动截图，必须提供完整坐标范围（pos_x, end_x, pos_y, end_y）。";
                return null;
            }
            return new ScreenshotRequest(range, "", grid: true);
        }

        /// <summary>解析参数。返回 null 时 error 说明原因；参数存在但类型或取值不合法时同样报错，不当作没传</summary>
        public static ScreenshotRequest? Parse(JsonElement? args, out string? error)
        {
            if (!TryParseRange(args, out var range, out var failure))
            {
                error = failure;
                return null;
            }

            string fileName = "";
            bool grid = true;
            if (args != null)
            {
                if (args.Value.TryGetProperty("file_name", out var nameValue))
                {
                    if (nameValue.ValueKind != JsonValueKind.String) failure = "参数 file_name 必须是字符串。";
                    else fileName = nameValue.GetString() ?? "";
                }
                if (failure == null && args.Value.TryGetProperty("grid", out var gridValue))
                {
                    if (gridValue.ValueKind != JsonValueKind.True && gridValue.ValueKind != JsonValueKind.False)
                        failure = "参数 grid 必须是布尔值。";
                    else grid = gridValue.ValueKind == JsonValueKind.True;
                }
            }

            error = failure;
            if (failure != null) return null;
            return new ScreenshotRequest(range, fileName, grid);
        }

        private static bool TryParseRange(JsonElement? args, out CellRange? range, out string? error)
        {
            string? failure = null;

            int? ReadInt(string name)
            {
                if (args == null || !args.Value.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return null;
                if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var result)) return result;
                failure = $"参数 {name} 必须是整数。";
                return null;
            }

            int? minX = ReadInt("pos_x"), maxX = ReadInt("end_x"), minZ = ReadInt("pos_y"), maxZ = ReadInt("end_y");
            if (failure == null && minX.HasValue != maxX.HasValue) failure = "pos_x 与 end_x 必须同时提供。";
            if (failure == null && minZ.HasValue != maxZ.HasValue) failure = "pos_y 与 end_y 必须同时提供。";
            // 只有纵向范围时取景算不出横向中心，按当前视野截会悄悄丢掉纵向范围，所以直接拒绝
            if (failure == null && minZ.HasValue && !minX.HasValue) failure = "提供 pos_y/end_y 时必须同时提供 pos_x/end_x。";
            if (failure == null && minX > maxX) failure = $"pos_x ({minX}) 不能大于 end_x ({maxX})";
            if (failure == null && minZ > maxZ) failure = $"pos_y ({minZ}) 不能大于 end_y ({maxZ})";

            error = failure;
            if (failure != null)
            {
                range = null;
                return false;
            }
            range = minX.HasValue ? new CellRange(minX.Value, maxX!.Value, minZ, maxZ) : null;
            return true;
        }
    }
}

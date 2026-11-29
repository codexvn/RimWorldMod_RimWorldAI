using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace RimWorldMCP.Tools
{
    public class Tool_ListBaseTemplates : ITool, INoMapRequired, IReadOnlyTool
    {
        public string Name => "list_base_templates";
        public string Description => "列出所有可用的基地模板，供 AI 选择合适的模板来规划殖民地布局。返回每个模板的名称、描述、参数和适用场景。";

        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new object(),
            required = new string[] { }
        });

        public Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            var sb = new StringBuilder();
            sb.AppendLine("## 可用基地模板");
            sb.AppendLine();
            sb.AppendLine("使用 apply_base_template 工具传入模板名和中心点坐标来应用模板。");
            sb.AppendLine();

            // single_room
            sb.AppendLine("### single_room — 单房间");
            sb.AppendLine("标准矩形房间，四面墙体，可选门和地板。");
            sb.AppendLine("参数: external_size=13 (外径/墙体占地), door_sides=bottom");
            sb.AppendLine("占地: external_size×external_size — 如外径13则内部11x11");
            sb.AppendLine("适用: 独立建筑、工坊、厨房、研究台、初期避难所");
            sb.AppendLine();

            // nine_grid
            sb.AppendLine("### nine_grid — 九宫格（3×3 房间矩阵）");
            sb.AppendLine("3行×3列共9个房间，相邻房间共用墙壁。中心房间四通八达，角房间两面向外。");
            sb.AppendLine("参数: external_size=13 (每间外径/墙体占地)");
            sb.AppendLine("占地: 37×37（外径13时；相邻房间共用墙）");
            sb.AppendLine("建议: 中心作餐厅/娱乐室，外围作工坊/卧室/厨房/研究台/牢房/冷库/医院/仓库");
            sb.AppendLine("适用: 综合性基地核心区，紧凑高效");
            sb.AppendLine();

            // nine_grid_walled
            sb.AppendLine("### nine_grid_walled — 带围墙九宫格");
            sb.AppendLine("在 nine_grid 外加一圈外围防御墙（厚2格，默认花岗岩），墙与房间间留2格缓冲带。");
            sb.AppendLine("参数: external_size=13 (每间外径/墙体占地), wall_thickness=2 (围墙厚度)");
            sb.AppendLine("占地: 45×45（外径13时）");
            sb.AppendLine("适用: 有防御需求的综合基地，适合中期建设");
            sb.AppendLine();

            // bedroom_row
            sb.AppendLine("### bedroom_row — 卧室排");
            sb.AppendLine("一排紧邻的小卧室，共用墙壁。每间朝同一方向开门，前有走廊空间。");
            sb.AppendLine("参数: count=5 (房间数), internal_width=5, internal_height=5 (每间内径)");
            sb.AppendLine("占地: (count×(internal_width+1)+1) × (internal_height+2) — 如5间5x5则32x7");
            sb.AppendLine("适用: 殖民者居住区，可多排并列");
            sb.AppendLine();

            sb.AppendLine("---");
            sb.AppendLine("选定模板后调用 apply_base_template(template_name, center_x, center_y, ...) 获取所有房间的精确坐标。");

            return Task.FromResult(ToolResult.Success(sb.ToString().TrimEnd()));
        }

        public (int minX, int minZ, int maxX, int maxZ)? GetTargetRange(JsonElement? args) => null;
    }
}

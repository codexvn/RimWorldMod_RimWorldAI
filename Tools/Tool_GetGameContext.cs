using System.Text.Json;
using System.Threading.Tasks;
using RimWorldMCP;
using Verse;

namespace RimWorldMCP.Tools
{
    public class Tool_GetGameContext : ITool, INoMapRequired, IReadOnlyTool
    {
        public string Name => "get_game_context";
        public string Description => "获取当前游戏的完整状态上下文：游戏与地图的加载状态、殖民地概况、资源库存与食物储备、电力、研究进度、地图敌人、威胁与财富、天气、活跃警报、当前工作单。应在执行任何操作前先调用此工具了解局势。逐个殖民者的心情、健康和任务用 get_colonists；逐个敌人的坐标与攻击覆盖用 find_enemies。";
        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new { type = "object", properties = new { }, required = System.Array.Empty<string>() });

        public async Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            // 本工具的职责就是报告加载状态，所以没有 Game 实例时在派发前直接回答：
            // 主菜单下无人消费命令队列，派发只会抛出 MainThreadUnavailableException。Game 实例是否存在只是静态字段读取。
            if (Current.Game == null)
                return ToolResult.Success("游戏未启动（当前在主菜单）。请先开始新游戏或加载存档。");

            return await McpCommandQueue.DispatchAsync(() =>
                ToolResult.Success(GameContextProvider.BuildGameContext()));
        }
        public (int minX, int minZ, int maxX, int maxZ)? GetTargetRange(JsonElement? args) => null;
    }
}

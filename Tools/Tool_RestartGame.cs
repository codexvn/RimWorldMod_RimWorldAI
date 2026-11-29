using System;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Verse;
using Verse.Profile;
using RimWorld;
using RimWorldMCP.Helpers;

namespace RimWorldMCP.Tools
{
    public class Tool_RestartGame : ITool, INoMapRequired
    {
        public string Name => "restart_game";

        public string Description => "使用开发者快速测试功能重新开始游戏（全新 Crashlanded 开局，Cassandra Classic / Rough 难度，随机世界+地块）。"
            + "当前游戏的所有进度将丢失。需要 i_know_danger 确认。可选地图大小参数。"
            + "此工具会阻塞直到新游戏完全加载完毕；加载完成后工具会把游戏置为暂停（不改用户的「读档后暂停」偏好）。";

        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                i_know_danger = new
                {
                    type = "boolean",
                    description = "确认了解此操作会销毁当前游戏的所有殖民地、殖民者、建筑和物品，创建全新的 Crashlanded 开局。必须设为 true。"
                },
                map_size = new
                {
                    type = "integer",
                    description = "新地图边长（可选，50~400）。默认 250。"
                }
            },
            required = new[] { "i_know_danger" }
        });

        public async Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            var (mapSize, sizeError) = ReadMapSize(args);
            if (sizeError != null)
                return ToolResult.Error(sizeError);

            if (!DangerGuard.Confirmed(args))
                return ToolResult.Error("必须设置 i_know_danger = true 以确认了解风险。"
                    + "此操作将销毁当前游戏的所有殖民地、殖民者、建筑和物品，"
                    + "并使用 Dev Quick Test 创建全新的 Crashlanded 开局游戏！");

            int generationAtStart = 0;
            await McpCommandQueue.DispatchAsync<object?>(() =>
            {
                // 基线必须在发起重启之前取：InitNewGame 是同步方法（Game.cs:552 在其内部回调
                // StartedNewGame 并递增代次），放在其后取到的就是递增后的值，等待会永远超时
                generationAtStart = GameLoadWaiter.LoadGeneration;
                // 登记「本次开局完成后置暂停」，由 GameComponent 的 StartedNewGame 回调消费执行
                GameLoadPause.Request();
                try
                {
                    PerformGameRestart(mapSize);
                }
                catch
                {
                    // 发起阶段抛异常时开局不会发生，撤销登记，避免泄漏到之后玩家手动发起的读档
                    GameLoadPause.Cancel();
                    throw;
                }
                return null;
            });

            var outcome = await GameLoadWaiter.WaitUntilLoadedAsync(generationAtStart, loadAccepted: true);
            if (outcome.Kind != GameLoadOutcomeKind.Finished)
            {
                // 开局没有完成，撤销暂停登记
                GameLoadPause.Cancel();
                return ToolResult.Error(GameLoadWaiter.DescribeFailure(outcome));
            }

            // 回报前核对实际速度：置暂停的动作已在开局回调里执行过，这里只确认结果与回报一致
            bool paused = await McpCommandQueue.DispatchAsync(() => Find.TickManager?.CurTimeSpeed == TimeSpeed.Paused);
            return DescribeNewGame(mapSize, outcome.Summary!.Value, paused);
        }

        private const int DefaultMapSize = 250;
        private const int MinMapSize = 50;
        private const int MaxMapSize = 400;

        /// <summary>读取地图边长参数：真正缺省时用默认值；存在但不是整数时报参数错误。</summary>
        private static (int MapSize, string? Error) ReadMapSize(JsonElement? args)
        {
            if (!args.HasValue || !args.Value.TryGetProperty("map_size", out var value))
                return (DefaultMapSize, null);
            // TryGetInt32 在 ValueKind 不是 Number 时会抛 InvalidOperationException，必须先判类型
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var mapSize))
                return (DefaultMapSize, $"map_size 需要整数（{MinMapSize}~{MaxMapSize}），收到的是其他类型的值。");
            return mapSize < MinMapSize || mapSize > MaxMapSize
                ? (mapSize, $"map_size 必须在 {MinMapSize}~{MaxMapSize} 之间。")
                : (mapSize, null);
        }

        private static ToolResult DescribeNewGame(int mapSize, GameLoadSummary summary, bool paused)
        {
            var sb = new StringBuilder();
            sb.AppendLine(paused
                ? "游戏已重新开始，已暂停。"
                : "游戏已重新开始，但未能确认暂停状态：游戏可能仍在运行，可用 get_game_speed 检查。");
            sb.AppendLine();
            sb.AppendLine("【新游戏信息】");
            sb.AppendLine($"- 殖民者: {summary.ColonistCount} 人");
            sb.AppendLine($"- 地图大小: {summary.MapWidth}x{summary.MapHeight}");
            sb.AppendLine("- 剧本: Crashlanded（坠毁三人组）");
            sb.AppendLine("- AI 叙事者: Cassandra Classic / Rough");
            sb.AppendLine($"- 地图边长: {mapSize}");
            return ToolResult.Success(sb.ToString());
        }

        private static void PerformGameRestart(int mapSize)
        {
            McpLog.Info("开始重新开始游戏（Dev Quick Test）...");

            // 1. 清空待处理的长时间事件
            LongEventHandler.ClearQueuedEvents();

            // 2. 清理旧游戏缓存
            Game.ClearCaches();
            MemoryUtility.ClearAllMapsAndWorld();

            // 3. 创建新游戏（Dev Quick Test 配置）
            Root_Play.SetupForQuickTestPlay();

            // 4. 覆盖地图大小
            if (mapSize != DefaultMapSize)
                Find.GameInitData.mapSize = mapSize;

            // 5. 初始化新游戏
            Find.GameInitData.PrepForMapGen();
            Find.Scenario.PreMapGenerate();
            Current.Game.InitNewGame();
        }

        public (int minX, int minZ, int maxX, int maxZ)? GetTargetRange(JsonElement? args) => null;
    }
}

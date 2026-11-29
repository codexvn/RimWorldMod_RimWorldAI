using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using RimWorldMCP.Helpers;
using RimWorld;
using Verse;

namespace RimWorldMCP.Tools
{
    /// <summary>
    /// load_game 工具：加载指定的已有存档并等待加载完成。走游戏自己的读档入口（与玩家在「载入」界面点击存档同一条路径），
    /// 因此版本检查、mod 不匹配提示等游戏原有行为全部保留。
    /// </summary>
    public class Tool_LoadGame : ITool, INoMapRequired, IAvailableInMainMenu
    {
        public string Name => "load_game";

        public string Description =>
            "加载指定的已有存档，等到加载完成后返回地图大小与殖民者数；加载完成后工具会把游戏置为暂停（不改用户的「读档后暂停」偏好），"
            + "在主菜单或已有游戏时都可调用；已有游戏会被丢弃，"
            + "在存档中调用必须传 i_know_danger=true 确认放弃未保存的进度，想保留进度请先保存。" +
            "存档名用 list_saves 查询。如果存档与当前游戏版本或 mod 列表不匹配，游戏会弹出确认对话框并暂停加载，" +
            "此时本工具返回「加载被拦下」及对话框类型；可用 ui_snapshot 查看对话框、用 ui_click 选择继续或取消。";

        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                save_name = new { type = "string", description = "要加载的存档名（不含扩展名），来自 list_saves 的输出" },
                i_know_danger = new
                {
                    type = "boolean",
                    description = "当前在存档中时必须设为 true，表示已知悉未保存的进度会丢失。在主菜单调用时不需要。"
                }
            },
            required = new[] { "save_name" }
        });

        public async Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            var (saveName, paramError) = ReadSaveName(args);
            if (paramError != null)
                return ToolResult.Error(paramError);

            // 存档存在性检查是路径穿越的唯一防线：FindByName 只与目录内的真实文件名做序数比较，
            // 含分隔符或「..」的名字不可能相等；游戏侧 FilePathForSavedGame 只做 Path.Combine，不做任何校验。
            if (SaveFileCatalog.FindByName(saveName) == null)
                return ToolResult.Error(DescribeMissingSave(saveName));

            McpLog.Info($"load_game: 请求加载存档「{saveName}」");

            string? guardError = null;
            int generationAtStart = 0;
            bool loadAccepted = false;
            await McpCommandQueue.DispatchAsync<object?>(() =>
            {
                // 守卫放在最前面：拒绝时不能有任何副作用，尤其不能清空待处理长事件
                guardError = DangerGuard.RejectIfUnconfirmedInSave(args, "加载另一个存档");
                if (guardError != null)
                    return null;
                // 读档前清空此前遗留的待处理长事件，避免它们在本次读档期间交错执行、干扰加载结局判定
                LongEventHandler.ClearQueuedEvents();
                generationAtStart = GameLoadWaiter.LoadGeneration;
                // 登记「本次加载完成后置暂停」，由 GameComponent 的加载完成回调消费执行：
                // 那里在读档长事件收尾段、屏幕淡入开始之前，TickManager 的控制门通过
                GameLoadPause.Request();
                try
                {
                    GameDataSaveLoader.CheckVersionAndLoadGame(saveName);
                    // 检查与入队都在同一主线程帧内同步完成，此刻读长事件队列即可判明加载是否被接受
                    loadAccepted = LongEventHandler.AnyEventNowOrWaiting;
                }
                catch
                {
                    // 发起阶段抛异常时加载不会发生，撤销登记，避免泄漏到之后玩家手动发起的读档
                    GameLoadPause.Cancel();
                    throw;
                }
                return null;
            });

            if (guardError != null)
            {
                McpLog.Info($"load_game: 加载存档「{saveName}」被拒绝（未确认丢弃当前进度）");
                return ToolResult.Error(guardError);
            }

            var outcome = await GameLoadWaiter.WaitUntilLoadedAsync(generationAtStart, loadAccepted);
            McpLog.Info(outcome.Kind == GameLoadOutcomeKind.Finished
                ? $"load_game: 存档「{saveName}」加载完成"
                : $"load_game: 存档「{saveName}」加载未完成，结局 {outcome.Kind}");
            if (outcome.Kind != GameLoadOutcomeKind.Finished)
            {
                // 加载没有完成，撤销暂停登记，避免误伤之后玩家手动发起的读档
                GameLoadPause.Cancel();
                if (outcome.Kind == GameLoadOutcomeKind.BlockedByDialog)
                {
                    // 该对话框不带强制暂停，旧局在背后按原速度继续；玩家若在对话框里选择继续加载，
                    // 那条路径不经过本工具，无法安全地替它登记暂停（登记留着会被下一次玩家手动读档误用），
                    // 因此如实说明旧局状态与继续加载后的行为。
                    // Find.TickManager 是 Current.Game.tickManager 且没有空保护，主菜单下求值属性本身就会抛空引用
                    //（?. 只能保护属性访问，保护不了求值 Find.TickManager 这一步），所以先判 Current.Game 再读速度。
                    string situation;
                    if (Current.Game == null)
                    {
                        situation = "注意：当前没有进行中的游戏（停在主菜单）。";
                    }
                    else
                    {
                        bool oldPaused = await McpCommandQueue.DispatchAsync(() => Find.TickManager?.CurTimeSpeed == TimeSpeed.Paused);
                        situation = "注意：对话框关闭前当前这一局"
                            + (oldPaused ? "仍保持暂停。" : "仍在按原速度运行（该对话框不会暂停游戏）。");
                    }
                    return ToolResult.Error(GameLoadWaiter.DescribeFailure(outcome)
                        + "\n" + situation
                        + "若在对话框中选择继续加载，这次加载不经过本工具、不会再被跟踪，加载完成后游戏不会自动暂停；"
                        + "需要在加载完成后调用 toggle_pause 暂停。");
                }
                return ToolResult.Error(GameLoadWaiter.DescribeFailure(outcome));
            }

            // 回报前核对实际速度：置暂停的动作已在加载回调里执行过，这里只确认结果与回报一致
            bool paused = await McpCommandQueue.DispatchAsync(() => Find.TickManager?.CurTimeSpeed == TimeSpeed.Paused);
            McpLog.Info(paused
                ? $"load_game: 存档「{saveName}」已确认暂停"
                : $"load_game: 存档「{saveName}」加载完成但未能确认暂停状态");
            return DescribeLoaded(saveName, outcome.Summary!.Value, paused);
        }

        private static (string? Name, string? Error) ReadSaveName(JsonElement? args)
        {
            if (!args.HasValue || !args.Value.TryGetProperty("save_name", out var value))
                return (null, "缺少必填参数: save_name");
            if (value.ValueKind != JsonValueKind.String)
                return (null, "save_name 需要字符串（存档名），收到的是其他类型的值。");
            var name = value.GetString()?.Trim();
            if (string.IsNullOrEmpty(name))
                return (null, "save_name 不能为空。");
            return (name, null);
        }

        private static string DescribeMissingSave(string saveName)
        {
            var names = SaveFileCatalog.ListSaves();
            if (names.Count == 0)
                return $"存档「{saveName}」不存在，且本机没有任何存档。";
            // 错误文本里最多列 10 个，全量清单让调用方用 list_saves 分页获取
            var shown = names.Take(10).Select(save => save.Name);
            var suffix = names.Count > 10 ? $" 等共 {names.Count} 个（完整清单用 list_saves 查看）" : "";
            return $"存档「{saveName}」不存在。可用存档: {string.Join(", ", shown)}{suffix}";
        }

        private static ToolResult DescribeLoaded(string saveName, GameLoadSummary summary, bool paused)
        {
            var sb = new StringBuilder();
            sb.AppendLine(paused
                ? $"已加载存档「{saveName}」，游戏已暂停。"
                : $"已加载存档「{saveName}」，但未能确认暂停状态：游戏可能仍在运行，可用 get_game_speed 检查。");
            sb.AppendLine($"- 地图大小: {summary.MapWidth}x{summary.MapHeight}");
            sb.AppendLine($"- 殖民者: {summary.ColonistCount} 人");
            return ToolResult.Success(sb.ToString().TrimEnd());
        }

        public (int minX, int minZ, int maxX, int maxZ)? GetTargetRange(JsonElement? args) => null;
    }
}

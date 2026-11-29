using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Verse;
using RimWorld;
using RimWorldMCP.Helpers;
using SimpleMspServer.Mcp;

namespace RimWorldMCP.Tools
{
    public class Tool_GetGameSpeed : ITool, INoMapRequired, IReadOnlyTool
    {
        public string Name => "get_game_speed";
        public string Description => "获取当前游戏速度：所在的档位与运行时的真实倍率（同一档位的倍率随游戏情况变化），以及强制减速的剩余时间。";

        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { }
        });

        /// <summary>最近减速原因（由 Harmony Hook_Notification 写入）</summary>
        public static string LastSlowdownReason = "";
        public static int LastSlowdownTicksUntil = 0;

        /// <summary>查询真实暂停状态（供 Agent 侧同步 PaceController 用）</summary>
        public static bool IsPaused()
        {
            var tm = Find.TickManager;
            return tm != null && tm.Paused;
        }

        /// <summary>
        /// 获取速度标签文本（供所有模块统一使用）：所在档位与运行时的真实倍率。
        /// 倍率读自游戏的 TickManager，必须在主线程调用。
        /// </summary>
        public static string GetSpeedLabel()
        {
            var tm = Find.TickManager;
            if (tm == null) return "未知";

            string label = GameSpeedHelper.DescribeCurrent(tm);

            // 强制减速时游戏把倍率压到 1 倍，标签里补充剩余时间与原因
            if (!tm.Paused && !GamePaceEnforcer.IsHalfSpeedActive && tm.slower.ForcedNormalSpeed)
            {
                int remaining = LastSlowdownTicksUntil - tm.TicksGame;
                if (remaining < 0) remaining = 0;
                float seconds = remaining / 60f;
                string reason = string.IsNullOrEmpty(LastSlowdownReason) ? "" : $"，原因：{LastSlowdownReason}";
                label += $"，剩余 ~{remaining} ticks / {seconds:F0} 秒{reason}";
            }

            return label;
        }

        public async Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            return await McpCommandQueue.DispatchAsync(() =>
            {
                var tm = Find.TickManager;
                var speed = GetSpeedLabel();
                // 半速自己的暂停相不算暂停：照真实状态报告会让模型以为游戏暂停了去解除暂停，而解除暂停会退出半速
                var paused = !GamePaceEnforcer.IsHalfSpeedRunning && IsPaused();
                var tick = tm?.TicksGame ?? 0;
                var day = tick / 60000;

                // 检测窗口
                int windowsOpen = 0;
                string? windowsNames = null;
                var ws = Find.WindowStack;
                if (ws != null && ws.Windows != null)
                {
                    var dialogs = ws.Windows.Where(w =>
                        (w.layer == WindowLayer.Dialog || w.layer == WindowLayer.SubSuper || w.layer == WindowLayer.Super)
                        && w is not FloatMenu && w.GetType().Name != "Dialog_AiChat"
                        && w.GetType().Name != "ImmediateWindow").ToList();
                    windowsOpen = dialogs.Count;
                    if (windowsOpen > 0)
                        windowsNames = string.Join(", ", dialogs.Take(3).Select(w => w.GetType().Name));
                }

                // 空闲/睡眠计数（参照 Alert_ColonistsIdle 逻辑）
                int idleCount = 0, sleepingCount = 0;
                var map = Find.CurrentMap;
                if (map != null)
                {
                    foreach (var c in map.mapPawns.FreeColonistsSpawned)
                    {
                        if (c.mindState.IsIdle && !c.IsQuestLodger())
                            idleCount++;
                        if (!c.Awake())
                            sleepingCount++;
                    }
                }

                return ToolResult.Success(McpJson.Serialize(new
                {
                    paused,
                    speed,
                    tick,
                    day,
                    windows_open = windowsOpen,
                    windows_names = windowsNames,
                    idle_count = idleCount,
                    sleeping_count = sleepingCount
                }));
            });
        }

        public (int minX, int minZ, int maxX, int maxZ)? GetTargetRange(JsonElement? args) => null;
    }
}

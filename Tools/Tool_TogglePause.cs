using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Verse;

namespace RimWorldMCP.Tools
{
    public class Tool_TogglePause : ITool, INoMapRequired
    {
        public string Name => "toggle_pause";
        public string Description => "切换暂停或设置游戏速度。传 speed 参数直接设速度，不传则切换暂停（恢复时默认 3 倍速）。";

        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                speed = new
                {
                    type = "string",
                    description = "可选。目标速度: paused(暂停), half(0.5 倍速交替), normal(1x), fast(2x), superfast(3x), ultrafast(最快)"
                }
            }
        });

        private static readonly Dictionary<string, (TimeSpeed speed, string label)> _speedMap = new()
        {
            { "paused",    (TimeSpeed.Paused,    "已暂停") },
            { "normal",    (TimeSpeed.Normal,    "1 倍速") },
            { "fast",      (TimeSpeed.Fast,      "2 倍速") },
            { "superfast", (TimeSpeed.Superfast, "3 倍速") },
            { "ultrafast", (TimeSpeed.Ultrafast, "最快") },
        };

        public async Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            // 加载期间主线程不可用，提前返回错误避免 DispatchAsync 超时
            if (LongEventHandler.ForcePause)
                return ToolResult.Error("游戏正在加载中，主线程暂时不可用，请稍后重试。");

            return await McpCommandQueue.DispatchAsync(() =>
            {
                try
                {
                    var tm = Find.TickManager;
                    if (tm == null) return ToolResult.Error("TickManager 不可用");

                    var wasPaused = tm.Paused;

                    if (args != null && args.Value.TryGetProperty("speed", out var jSpeed) && jSpeed.ValueKind == JsonValueKind.String)
                    {
                        var key = jSpeed.GetString()?.ToLowerInvariant() ?? "";
                        if (key == "half")
                        {
                            // 0.5 倍速：1 倍速与暂停按真实时间交替（GamePaceEnforcer 驱动）
                            GamePaceEnforcer.HalfSpeedMode = true;
                            if (tm.Paused) tm.TogglePaused();
                            return ToolResult.Success("游戏速度已设为 0.5 倍速（1 倍速/暂停交替）。用其他速度或暂停可退出半速模式。");
                        }
                        if (!_speedMap.TryGetValue(key, out var entry))
                            return ToolResult.Error($"无效速度值 '{key}'。可选: paused, half, normal, fast, superfast, ultrafast");

                        GamePaceEnforcer.StopHalfSpeed();

                        if (entry.speed == TimeSpeed.Paused)
                        {
                            if (!tm.Paused)
                                tm.TogglePaused();
                        }
                        else
                        {
                            tm.CurTimeSpeed = entry.speed;
                            if (tm.Paused) tm.TogglePaused(); // 确保非暂停
                        }

                        var freezeNote = RimWorldMCPMod.Instance?.Settings is { AgentFreezeGame: true }
                            ? "（注意：AI 管理模式下非 advance 窗口会被自动暂停；推进时间请用 advance_tick）"
                            : "";
                        return ToolResult.Success($"游戏速度已设为 {entry.label}。{freezeNote}");
                    }

                    // 无参数：切换暂停（原有行为；暂停同时退出半速模式）
                    GamePaceEnforcer.StopHalfSpeed();
                    if (wasPaused)
                        tm.CurTimeSpeed = TimeSpeed.Superfast;
                    else
                        tm.TogglePaused();

                    var nowPaused = tm.Paused;
                    string state = nowPaused ? "已暂停" : (wasPaused ? "运行中（3 倍速）" : "运行中");

                    // 收集无法切换的原因
                    var reasons = new List<string>();

                    // 检查 PlayerCanControl（TogglePaused 第一道门）
                    var pcField = typeof(TickManager).GetProperty("PlayerCanControl",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    if (pcField != null)
                    {
                        var pc = pcField.GetValue(tm);
                        if (pc is AcceptanceReport report && !report)
                        {
                            var reason = report.Reason;
                            if (!string.IsNullOrEmpty(reason))
                                reasons.Add($"无法控制: {reason}");
                            else
                                reasons.Add("无法控制（过场动画或屏幕淡入淡出中）");
                        }
                    }

                    // 检查 ForcePaused（强制暂停窗口：Paused 含 ForcePaused，须单独判断才能收集原因）
                    if (tm.ForcePaused)
                    {
                        reasons.Add("游戏被强制暂停，原因可能是：");
                        var ws = Find.WindowStack;
                        if (ws != null)
                        {
                            for (int i = 0; i < ws.Count; i++)
                            {
                                var w = ws[i];
                                if (w.forcePause && w.GetType().Name != "ImmediateWindow")
                                {
                                    var windowName = w.GetType().Name;
                                    reasons.Add($"  - 窗口: {windowName}（已锁定暂停）");
                                }
                            }
                        }
                        if (LongEventHandler.ForcePause)
                            reasons.Add("  - 正在处理长事件");
                        if (Find.TilePicker?.Active == true)
                            reasons.Add("  - 地块选择器激活中");
                    }

                    if (reasons.Count > 0)
                    {
                        var sb = new StringBuilder();
                        sb.AppendLine(wasPaused == nowPaused
                            ? "暂停状态未变化。"
                            : $"游戏当前{state}。");
                        sb.AppendLine();
                        sb.AppendLine("## 注意");
                        foreach (var r in reasons)
                            sb.AppendLine(r);
                        return ToolResult.Success(sb.ToString());
                    }

                    return ToolResult.Success($"游戏当前{state}。");
                }
                catch (System.Exception ex)
                {
                    return ToolResult.Error($"切换暂停失败: {ex.Message}");
                }
            });
        }
        public (int minX, int minZ, int maxX, int maxZ)? GetTargetRange(JsonElement? args) => null;
    }
}

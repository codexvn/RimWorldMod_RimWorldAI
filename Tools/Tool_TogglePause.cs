using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Verse;
using RimWorldMCP.Helpers;

namespace RimWorldMCP.Tools
{
    public class Tool_TogglePause : ITool, INoMapRequired
    {
        /// <summary>speed 取值与游戏速度档位的对应。half 不是游戏档位，单独处理，不在这张表里。</summary>
        private static readonly Dictionary<string, TimeSpeed> _speedMap = new()
        {
            { "paused",    TimeSpeed.Paused },
            { "normal",    TimeSpeed.Normal },
            { "fast",      TimeSpeed.Fast },
            { "superfast", TimeSpeed.Superfast },
            { "ultrafast", TimeSpeed.Ultrafast },
        };

        /// <summary>speed 参数的全部合法取值：五个游戏档位加上半速。参数定义里的枚举与运行期校验共用这一份清单。</summary>
        private static readonly string[] SpeedValues = _speedMap.Keys.Append("half").ToArray();

        public string Name => "toggle_pause";
        public string Description =>
            "切换暂停或设置游戏速度档位。传 speed 参数直接设为指定档位，不传则切换暂停（恢复时使用第 3 档 superfast）。"
            + "档位与真实倍率的对应见 speed 参数的说明；半速是本 Mod 自己实现的功能，不是游戏档位。";

        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                speed = new
                {
                    type = "string",
                    description = $"可选。paused=暂停；normal/fast/superfast/ultrafast=设为对应档位（{GameSpeedHelper.GearMultipliers}）；"
                        + $"half={GameSpeedHelper.HalfSpeedSummary}。{GameSpeedHelper.MultiplierVaries}。",
                    @enum = SpeedValues
                }
            }
        });

        public async Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            // 加载期间主线程不可用，提前返回错误避免 DispatchAsync 超时
            if (LongEventHandler.ForcePause)
                return ToolResult.Error("游戏正在加载中，主线程暂时不可用，请稍后重试。");

            // speed 一旦传入就必须合法：非法值若落进下面的无参分支，会执行一次切换暂停，结果与调用方意图相反
            string? speedKey = null;
            if (args != null && args.Value.TryGetProperty("speed", out var jSpeed) && jSpeed.ValueKind != JsonValueKind.Null)
            {
                if (jSpeed.ValueKind != JsonValueKind.String)
                    return ToolResult.Error($"speed 必须是字符串，可选: {string.Join(", ", SpeedValues)}");
                speedKey = jSpeed.GetString()?.ToLowerInvariant() ?? "";
                if (!SpeedValues.Contains(speedKey))
                    return ToolResult.Error($"无效速度值 '{speedKey}'。可选: {string.Join(", ", SpeedValues)}");
            }

            return await McpCommandQueue.DispatchAsync(() =>
            {
                try
                {
                    var tm = Find.TickManager;
                    if (tm == null) return ToolResult.Error("TickManager 不可用");

                    if (speedKey != null)
                    {
                        // 半速不是游戏档位：第 1 档与暂停按真实时间交替，由 GamePaceEnforcer 驱动，所以它的目标档位是第 1 档
                        bool halfSpeed = speedKey == "half";
                        var targetSpeed = halfSpeed ? TimeSpeed.Normal : _speedMap[speedKey];
                        string targetName = halfSpeed ? "半速" : GameSpeedHelper.DescribeGear(targetSpeed);

                        // 直接写档位，半速、暂停与运行档位走同一条路。强制暂停（窗口锁定、长事件、地块选择器）本工具解除不了，
                        // 此时不能用 TogglePaused：它只做切换，会把速度改成与目标相反；也不能用 Paused 判断要不要切换，
                        // 强制暂停下 Paused 恒为真，照它做会什么都没发生，强制暂停一解除游戏就按原来的档位自己跑起来。
                        // 玩家暂时没有时间控制权时游戏会拒绝设速，必须回读确认，不能只报成功。
                        tm.CurTimeSpeed = targetSpeed;
                        if (tm.CurTimeSpeed != targetSpeed)
                        {
                            var actualSpeed = tm.CurTimeSpeed;
                            McpLog.Warn($"[toggle_pause] 设速未生效：目标 {targetName}，游戏拒绝变更时间速度，当前仍为 {actualSpeed}（玩家暂时没有时间控制权）");
                            return ToolResult.Error($"速度未生效（目标 {targetName}）：{DescribeControlBlock(tm)}。");
                        }

                        // 设速确认生效之后才切换半速模式，设速被拒绝时原来的半速状态保持不变
                        if (halfSpeed) GamePaceEnforcer.HalfSpeedMode = true;
                        else GamePaceEnforcer.StopHalfSpeed();

                        var forcePauseNote = "";
                        if (targetSpeed != TimeSpeed.Paused && tm.ForcePaused)
                        {
                            var forcePauseReasons = GameContextProvider.BuildForcePauseReasons();
                            forcePauseNote = $"（注意：当前被强制暂停{(forcePauseReasons.Length > 0 ? $"（{forcePauseReasons}）" : "")}，解除后才会按该速度运行）";
                        }

                        var freezeNote = BuildFreezeNote();
                        if (halfSpeed)
                            return ToolResult.Success($"游戏速度已设为半速（{GameSpeedHelper.HalfSpeedSummary}）。用其他速度或暂停可退出半速模式。{forcePauseNote}{freezeNote}");

                        return ToolResult.Success($"{DescribeResult(tm, targetSpeed)}{forcePauseNote}{freezeNote}");
                    }

                    // 无参数：切换暂停（暂停同时退出半速模式）
                    // 强制暂停下直接拒绝：此时 Paused 恒为真而切换只认档位，照常切换的结果取决于窗口弹出之前的档位，
                    // 可能什么都没变，也可能把窗口关掉之后的档位改掉，而返回里仍会说暂停状态没有变化
                    if (tm.ForcePaused)
                    {
                        var forcePauseReasons = GameContextProvider.BuildForcePauseReasons();
                        return ToolResult.Error($"游戏被强制暂停{(forcePauseReasons.Length > 0 ? $"（{forcePauseReasons}）" : "")}，无法切换暂停。请先解除强制暂停再试。");
                    }

                    bool wasPaused = tm.CurTimeSpeed == TimeSpeed.Paused;
                    if (wasPaused)
                        tm.CurTimeSpeed = TimeSpeed.Superfast;
                    else
                        tm.TogglePaused();

                    // 与带参数的分支一样，切换之后回读确认：玩家暂时没有时间控制权时游戏会拒绝，照常返回成功会让调用方以为切换已经生效
                    bool nowPaused = tm.CurTimeSpeed == TimeSpeed.Paused;
                    if (nowPaused == wasPaused)
                        return ToolResult.Error($"暂停状态未变化：{DescribeControlBlock(tm)}。");

                    // 切换确认生效之后才退出半速模式，切换没有生效时半速保持原样
                    GamePaceEnforcer.StopHalfSpeed();

                    string state = nowPaused ? "已暂停" : $"运行中，{Tool_GetGameSpeed.GetSpeedLabel()}";
                    // AI 管理模式下非 advance 窗口会被自动暂停，恢复运行后下一帧就会再次暂停，必须如实告知
                    string resumeNote = nowPaused ? "" : BuildFreezeNote();

                    return ToolResult.Success($"游戏当前{state}。{resumeNote}");
                }
                catch (System.Exception ex)
                {
                    McpLog.Warn($"[toggle_pause] 切换暂停失败: {ToolRegistry.FormatExceptionChain(ex)}");
                    return ToolResult.Error($"切换暂停失败: {ex.Message}");
                }
            });
        }

        /// <summary>
        /// 游戏拒绝玩家控制时间速度时的原因。TickManager 的 PlayerCanControl 是私有属性，用反射读取；
        /// 着陆确认等情形下它带着具体原因，读不到具体原因时给一个通用说法。
        /// </summary>
        private static string DescribeControlBlock(TickManager tm)
        {
            var canControl = typeof(TickManager).GetProperty("PlayerCanControl",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (canControl?.GetValue(tm) is AcceptanceReport report && !report && !string.IsNullOrEmpty(report.Reason))
                return $"游戏拒绝变更时间速度（{report.Reason}），玩家暂时没有时间控制权";
            return "游戏拒绝变更时间速度，玩家暂时没有时间控制权（可能处于过场动画或屏幕淡入淡出中）";
        }

        /// <summary>设速之后的结果句。档位用名称表示，倍率读运行时的真实值，因为同一档位的倍率会随游戏情况变化。</summary>
        private static string DescribeResult(TickManager tm, TimeSpeed targetSpeed)
        {
            if (targetSpeed == TimeSpeed.Paused)
                return "游戏速度已设为暂停。";
            string gear = GameSpeedHelper.DescribeGear(targetSpeed);
            return tm.Paused
                ? $"游戏速度已设为{gear}，但当前仍处于暂停。"
                : $"游戏速度已设为{gear}，当前 {GameSpeedHelper.DescribeMultiplier(tm)}。";
        }

        /// <summary>AI 管理模式的提示：非 advance 窗口下游戏会被自动暂停，推进时间只能用 advance_tick</summary>
        private static string BuildFreezeNote() =>
            RimWorldMCPMod.Instance?.Settings is { AgentFreezeGame: true }
                ? "（注意：AI 管理模式下非 advance 窗口会被自动暂停；推进时间请用 advance_tick）"
                : "";
        public (int minX, int minZ, int maxX, int maxZ)? GetTargetRange(JsonElement? args) => null;
    }
}

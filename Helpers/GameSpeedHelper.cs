using System;
using System.Globalization;
using System.Linq;
using System.Text;
using RimWorld;
using Verse;

namespace RimWorldMCP.Helpers
{
    /// <summary>
    /// 游戏速度档位的统一说明。档位对应游戏的 TimeSpeed 枚举，档位序号才是工具参数的取值。
    /// 倍率只是给模型看的参考：同一个档位的倍率会随游戏情况变化，运行时的真实倍率以 TickManager.TickRateMultiplier 为准。
    /// </summary>
    internal static class GameSpeedHelper
    {
        /// <summary>
        /// 游戏自带的四个运行档位、工具参数里的取值名、官方简体中文对速度快捷键的叫法，以及名义倍率。
        /// 名义倍率是「有地图且有事发生」时的值，出自游戏的 TickManager.TickRateMultiplier。
        /// </summary>
        private static readonly (TimeSpeed speed, string key, string gameLabel, float nominal)[] Gears =
        {
            (TimeSpeed.Normal, "normal", "正常", 1f),
            (TimeSpeed.Fast, "fast", "较快", 3f),
            (TimeSpeed.Superfast, "superfast", "非常快", 6f),
            (TimeSpeed.Ultrafast, "ultrafast", "极快", 15f),
        };

        /// <summary>
        /// 档位与倍率的对应，参数说明里共用。名义倍率之外还写明游戏自动加速的情形：
        /// 第 3 档在全体殖民者入睡且殖民地没有危险时为 12 倍、没有地图时为 18 倍，第 4 档没有地图时为 150 倍。
        /// </summary>
        internal static string GearMultipliers =>
            $"1/2/3/4 档的名义倍率依次为 {string.Join("/", Gears.Select(g => FormatMultiplier(g.nominal)))} 倍；"
            + "第 3 档在全体殖民者入睡且没有危险时 12 倍、没有地图时 18 倍，第 4 档为最快、没有地图时 150 倍";

        /// <summary>参数说明里共用的一句：提醒模型倍率不是固定值</summary>
        internal static string MultiplierVaries => "倍率随游戏情况变化，运行时的真实倍率用 get_game_speed 查询";

        /// <summary>半速的说明。半速不是游戏档位，是本 Mod 自己用 1 倍速与暂停交替实现的。</summary>
        internal static string HalfSpeedSummary =>
            "本 Mod 自己实现的半速，不是游戏档位：1 倍速与暂停按真实时间交替，平均约 0.5 倍";

        /// <summary>
        /// 档位的名称，形如「第 3 档 superfast（非常快）」。
        /// 第 4 档只对开发者开放，游戏的时间控制栏上没有它的按钮。
        /// </summary>
        internal static string DescribeGear(TimeSpeed speed)
        {
            int index = Array.FindIndex(Gears, g => g.speed == speed);
            if (index < 0) return speed.ToString();
            var gear = Gears[index];
            return speed == TimeSpeed.Ultrafast
                ? $"第 {index + 1} 档 {gear.key}（{gear.gameLabel}，Debug 档）"
                : $"第 {index + 1} 档 {gear.key}（{gear.gameLabel}）";
        }

        /// <summary>
        /// 当前速度的描述，形如「6 倍，第 3 档 superfast（非常快）」。
        /// 倍率在调用时读 TickManager.TickRateMultiplier，所以必须在主线程调用。
        /// </summary>
        internal static string DescribeCurrent(TickManager tm)
        {
            // 半速自己的暂停相不算暂停：按真实档位写会让标签在「已暂停」与「1 倍」之间来回变
            if (GamePaceEnforcer.IsHalfSpeedRunning)
                return $"半速（{HalfSpeedSummary}），{DescribeGear(TimeSpeed.Normal)}";

            // 强制暂停排在半速之前：窗口把游戏锁停时并没有在按半速运行，照半速写会报成「运行中」
            if (tm.Paused && GamePaceEnforcer.HalfSpeedMode)
                return $"已暂停（{(tm.ForcePaused ? "被强制暂停" : "手动暂停")}；{HalfSpeedOnHold(tm.ForcePaused)}）";

            if (tm.Paused) return "已暂停";

            float multiplier = tm.TickRateMultiplier;
            var text = new StringBuilder($"{FormatMultiplier(multiplier)} 倍，{DescribeGear(tm.CurTimeSpeed)}");

            if (tm.slower.ForcedNormalSpeed)
            {
                text.Append("，游戏强制减速中");
            }
            else
            {
                // 实际倍率高于名义倍率是游戏自己的加速，写明原因，免得模型以为读数与档位对不上
                float nominal = Array.Find(Gears, g => g.speed == tm.CurTimeSpeed).nominal;
                if (multiplier > nominal)
                    text.Append($"；高于名义倍率 {FormatMultiplier(nominal)}，游戏在无事发生或没有地图时会自动加速");
            }

            return text.ToString();
        }

        /// <summary>只说当前的真实倍率，形如「6 倍」；已暂停时返回「已暂停」。必须在主线程调用。</summary>
        internal static string DescribeMultiplier(TickManager tm) =>
            tm.Paused ? "已暂停" : $"{FormatMultiplier(tm.TickRateMultiplier)} 倍";

        /// <summary>半速模式开着、游戏却被强制暂停或玩家手动暂停时的说明，跟在暂停的说法后面。</summary>
        internal static string HalfSpeedOnHold(bool forcePaused) => forcePaused
            ? "半速模式仍然开着，强制暂停解除后会继续按半速运行"
            : "半速模式仍然开着，解除暂停后会继续按半速运行";

        internal static string FormatMultiplier(float multiplier) =>
            multiplier.ToString("0.##", CultureInfo.InvariantCulture);
    }
}

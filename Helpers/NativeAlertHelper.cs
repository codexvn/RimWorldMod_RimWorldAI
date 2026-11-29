using System;
using System.Collections.Generic;
using System.Linq;
using Verse;
using RimWorld;
using RimWorldMCP.Harmony;

namespace RimWorldMCP.Helpers
{
    /// <summary>
    /// 警报类别（与原生 Alert_* 子类的大致映射）。
    /// </summary>
    public enum AlertCategory
    {
        Idle,
        CrashRisk,
        Bleeding,
        Fleeing,
        FoodShortage,
        NoDefense,
        BedShortage,
        General
    }

    public static class NativeAlertHelper
    {
        // ========== 访问器（从 NotificationBus 自有镜像读取） ==========

        /// <summary>获取当前活跃警报的快照（拷贝自 NotificationBus 镜像，不持游戏对象引用）。</summary>
        public static IReadOnlyList<AlertInfo> GetActiveAlerts()
        {
            return NotificationBus.GetActiveAlerts();
        }

        // ========== 警报分类 ==========

        private static readonly Dictionary<AlertCategory, string[]> CategoryPatterns = new()
        {
            { AlertCategory.Idle, new[] { "Idle" } },
            { AlertCategory.CrashRisk, new[] { "Mood", "Boredom", "MentalBreak" } },
            { AlertCategory.Bleeding, new[] { "Tending", "Treatment", "Bleeding", "NeedsTreatment" } },
            { AlertCategory.Fleeing, new[] { "PanicFlee", "Berserk" } },
            { AlertCategory.FoodShortage, new[] { "Food", "Starving", "Starvation" } },
            { AlertCategory.NoDefense, new[] { "Defense", "NoDefense", "Undefended" } },
            { AlertCategory.BedShortage, new[] { "Bed", "NeedColonistBeds" } },
        };

        public static AlertCategory ClassifyAlert(AlertInfo alert)
        {
            foreach (var kv in CategoryPatterns)
            {
                foreach (var pat in kv.Value)
                {
                    if (alert.Key.Contains(pat))
                        return kv.Key;
                }
            }
            return AlertCategory.General;
        }

        public static Dictionary<AlertCategory, int> GetAlertCountsByCategory(IReadOnlyList<AlertInfo> alerts)
        {
            var dict = new Dictionary<AlertCategory, int>();
            foreach (var a in alerts)
            {
                var cat = ClassifyAlert(a);
                dict[cat] = dict.GetValueOrDefault(cat, 0) + 1;
            }
            return dict;
        }

        // ========== 格式化 ==========

        /// <summary>将活跃警报格式化为文本行（每行一条）。</summary>
        public static List<string> BuildAlertLines(IReadOnlyList<AlertInfo> alerts)
        {
            var lines = new List<string>(alerts.Count);
            foreach (var a in alerts)
            {
                string prio = a.Priority switch
                {
                    2 => "CRITICAL",
                    1 => "HIGH",
                    _ => "MEDIUM"
                };
                string label = string.IsNullOrEmpty(a.Label) ? a.Key : a.Label;
                if (a.Culprits.Length > 0)
                {
                    var names = a.Culprits.Take(3).Where(n => n != null);
                    lines.Add($"[{prio}] {label}: {string.Join(", ", names)}");
                }
                else
                {
                    lines.Add($"[{prio}] {label}");
                }
            }
            return lines;
        }

        /// <summary>紧凑摘要，用于 get_game_context 等快照场景。</summary>
        public static string GetAlertSummary(IReadOnlyList<AlertInfo> alerts)
        {
            if (alerts.Count == 0) return "无活跃警报";
            var counts = GetAlertCountsByCategory(alerts);
            var parts = new List<string>();
            foreach (var kv in counts.OrderByDescending(kv => kv.Key == AlertCategory.General ? 0 : 1))
            {
                string catName = kv.Key switch
                {
                    AlertCategory.Idle => "空闲",
                    AlertCategory.CrashRisk => "崩溃风险",
                    AlertCategory.Bleeding => "流血/需要治疗",
                    AlertCategory.Fleeing => "逃跑",
                    AlertCategory.FoodShortage => "食物不足",
                    AlertCategory.NoDefense => "无防御",
                    AlertCategory.BedShortage => "缺床",
                    _ => "其他"
                };
                parts.Add($"{catName}×{kv.Value}");
            }
            return $"{alerts.Count} 项警报: {string.Join(", ", parts)}";
        }

        // ========== 共享工具方法 ==========

        /// <summary>每名殖民者每天的食物需要（营养单位）。储备天数的估算统一用这个理论值，不随体型与饥饿率浮动。</summary>
        public const float NutritionPerColonistPerDay = 1.6f;

        /// <summary>殖民者能当食物吃下的物品：提供营养、人体可食，且不是树生食物。药物等可吞服但没有营养的物品不算。</summary>
        private static bool IsColonistFood(ThingDef def)
        {
            return def.IsNutritionGivingIngestible && def.ingestible?.HumanEdible == true
                && (def.ingestible?.foodType & FoodTypeFlags.Tree) == 0;
        }

        /// <summary>地图库存中殖民者可食食物的总件数（按物品件数计，不按营养折算）</summary>
        public static int CountColonistFoodPortions(Map map)
        {
            var resources = map?.resourceCounter?.AllCountedAmounts;
            if (resources == null) return 0;

            int portions = 0;
            foreach (var kv in resources)
            {
                if (IsColonistFood(kv.Key)) portions += kv.Value;
            }
            return portions;
        }

        public static int CalcFoodDays(Map map, int colonistCount)
        {
            if (colonistCount <= 0) return 999;
            float total = 0f;
            var resources = map?.resourceCounter?.AllCountedAmounts;
            if (resources == null) return 999;
            foreach (var kv in resources)
            {
                var def = kv.Key;
                if (IsColonistFood(def))
                {
                    total += kv.Value * (def.ingestible?.CachedNutrition ?? 0f);
                }
            }
            return (int)(total / (colonistCount * NutritionPerColonistPerDay));
        }

        /// <summary>
        /// 食物储备行后面的补充说明：资源计数器漏掉的、以及殖民者取用不了的可食食物（按物品件数计）。
        /// 资源计数器只统计储藏区（储存区、货架等存放位置）里的物品，留在外面的食物不计入储备；被禁止的食物要先解除禁止。
        /// 两个数量是两个有交集的集合：地上的食物可能同时被禁止，储藏区里被禁止的食物只计入「被禁止」、不在「未计入」里。
        /// 没有这类食物时返回空串。
        /// </summary>
        public static string BuildColonistFoodNote(Map map)
        {
            if (map?.listerThings == null) return "";

            int outsideStorage = 0, forbidden = 0;
            foreach (var thing in map.listerThings.AllThings)
            {
                // 与资源计数器同口径：只看新鲜、不在迷雾里的物品
                if (!thing.Spawned || !IsColonistFood(thing.def) || thing.IsNotFresh() || thing.Position.Fogged(map)) continue;
                if (thing.GetSlotGroup() == null) outsideStorage += thing.stackCount;
                if (thing.IsForbidden(Faction.OfPlayer)) forbidden += thing.stackCount;
            }

            var parts = new List<string>();
            if (outsideStorage > 0) parts.Add($"地图上另有 {outsideStorage} 份未计入（不在储藏区）");
            if (forbidden > 0) parts.Add($"被禁止的共 {forbidden} 份");
            return parts.Count > 0 ? "；" + string.Join("；", parts) : "";
        }

        // ========== 工具扩展方法 ==========

        public static TValue GetValueOrDefault<TKey, TValue>(
            this Dictionary<TKey, TValue> dict, TKey key, TValue defaultValue)
            where TKey : notnull
        {
            return dict.TryGetValue(key, out var val) ? val : defaultValue;
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimWorldMCP.Helpers
{
    /// <summary>
    /// 复用 RimWorld 原生袭击公式与无副作用抽样接口，提供可量化的财富拆解、袭击点数拆解与敌军规模/装备推演。
    /// 不生成真实 Pawn、不污染全局 RNG、不硬编码 Mod 数值。
    /// </summary>
    public static class RaidThreatEstimator
    {
        private const int SampleCount = 20;
        private const int MaxDisplayedFactions = 5;

        private static readonly SimpleCurve FallbackPointsPerWealth = new()
        {
            new CurvePoint(0f, 0f),
            new CurvePoint(14000f, 0f),
            new CurvePoint(400000f, 2400f),
            new CurvePoint(700000f, 3600f),
            new CurvePoint(1000000f, 4200f)
        };

        private static readonly SimpleCurve FallbackPointsPerColonist = new()
        {
            new CurvePoint(0f, 15f),
            new CurvePoint(10000f, 15f),
            new CurvePoint(400000f, 140f),
            new CurvePoint(1000000f, 200f)
        };

        private static readonly SimpleCurve FallbackPawnAgeFactor = new()
        {
            new CurvePoint(3f, 0f),
            new CurvePoint(13f, 0.5f),
            new CurvePoint(18f, 1f)
        };

        private static readonly SimpleCurve FallbackMechFactor = new()
        {
            new CurvePoint(0f, 0.2f),
            new CurvePoint(10000f, 0.2f),
            new CurvePoint(400000f, 0.3f),
            new CurvePoint(1000000f, 0.4f)
        };

        private static SimpleCurve? _pointsPerWealthCurve;
        private static SimpleCurve? _pointsPerColonistCurve;
        private static SimpleCurve? _pawnAgeFactorCurve;
        private static SimpleCurve? _mechFactorCurve;
        private static SimpleCurve? _subhumanFactorCurve;
        private static bool _curvesResolved;

        private static List<ThingStuffPair>? _cachedApparelPairs;

        public readonly struct ThreatBreakdown
        {
            public float EffectiveWealth { get; init; }
            public float WealthItems { get; init; }
            public float WealthBuildingsHalf { get; init; }
            public float WealthPawns { get; init; }
            public bool FixedWealthMode { get; init; }
            public float WealthPoints { get; init; }
            public float PawnPoints { get; init; }
            public float AdaptFactor { get; init; }
            public float ThreatScale { get; init; }
            public float DaysFactor { get; init; }
            public float CurrentPoints { get; init; }
        }

        private sealed class WeaponProfile
        {
            public string Label { get; init; } = "";
            public bool IsRanged { get; init; }
            public float Range { get; init; }
            public float ArmorPen { get; init; }
            public float Weight { get; set; }
        }

        private static void EnsureCurves()
        {
            if (_curvesResolved) return;
            _curvesResolved = true;
            try
            {
                var t = typeof(StorytellerUtility);
                _pointsPerWealthCurve = AccessTools.Field(t, "PointsPerWealthCurve")?.GetValue(null) as SimpleCurve;
                _pointsPerColonistCurve = AccessTools.Field(t, "PointsPerColonistByWealthCurve")?.GetValue(null) as SimpleCurve;
                _pawnAgeFactorCurve = AccessTools.Field(t, "PointsFactorForPawnAgeYearsCurve")?.GetValue(null) as SimpleCurve;
                _mechFactorCurve = AccessTools.Field(t, "PointsFactorForColonyMechsCurve")?.GetValue(null) as SimpleCurve;
                _subhumanFactorCurve = AccessTools.Field(t, "PointsFactorForColonySubhumanCurve")?.GetValue(null) as SimpleCurve;
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[RaidThreatEstimator] 读取 StorytellerUtility 曲线失败，使用回退曲线: {ex.Message}");
            }
        }

        private static List<ThingStuffPair> GetAllApparelPairs()
        {
            if (_cachedApparelPairs != null && _cachedApparelPairs.Count > 0)
                return _cachedApparelPairs;

            try
            {
                var field = AccessTools.Field(typeof(PawnApparelGenerator), "allApparelPairs");
                if (field?.GetValue(null) is List<ThingStuffPair> pairs && pairs.Count > 0)
                {
                    _cachedApparelPairs = pairs;
                    return pairs;
                }
            }
            catch (Exception ex)
            {
                McpLog.Warn($"[RaidThreatEstimator] 读取 PawnApparelGenerator.allApparelPairs 失败: {ex.Message}");
            }

            _cachedApparelPairs = ThingStuffPair.AllWith(d => d.IsApparel);
            return _cachedApparelPairs;
        }

        public static ThreatBreakdown ComputeBreakdown(Map map)
        {
            EnsureCurves();

            var ww = map.wealthWatcher;
            float items = ww?.WealthItems ?? 0f;
            float bldHalf = (ww?.WealthBuildings ?? 0f) * StorytellerUtility.BuildingWealthFactor;
            float pawnsWealth = ww?.WealthPawns ?? 0f;
            float effectiveWealth = map.PlayerWealthForStoryteller;

            var st = Find.Storyteller;
            var diff = st?.difficulty;
            bool fixedWealth = diff?.fixedWealthMode == true;

            var wealthCurve = _pointsPerWealthCurve ?? FallbackPointsPerWealth;
            var colonistCurve = _pointsPerColonistCurve ?? FallbackPointsPerColonist;
            var ageCurve = _pawnAgeFactorCurve ?? FallbackPawnAgeFactor;
            var mechCurve = _mechFactorCurve ?? FallbackMechFactor;
            var subhumanCurve = _subhumanFactorCurve ?? FallbackMechFactor;

            float wealthPts = wealthCurve.Evaluate(effectiveWealth);
            float pawnPts = 0f;
            foreach (var p in map.PlayerPawnsForStoryteller)
            {
                if (p == null || p.IsQuestLodger()) continue;
                float pts = 0f;
                if (p.IsFreeColonist)
                {
                    pts = colonistCurve.Evaluate(effectiveWealth);
                }
                else if (p.IsAnimal && p.Faction == Faction.OfPlayer && !p.Downed
                         && p.training != null && p.training.CanAssignToTrain(TrainableDefOf.Release).Accepted)
                {
                    pts = 0.08f * p.kindDef.combatPower;
                }
                else if (p.IsColonyMech && !p.Downed)
                {
                    pts = p.kindDef.combatPower * mechCurve.Evaluate(effectiveWealth);
                }
                else if (p.IsSubhuman)
                {
                    pts = p.kindDef.combatPower * subhumanCurve.Evaluate(effectiveWealth);
                }

                if (pts > 0f)
                {
                    if (p.ParentHolder is Building_CryptosleepCasket)
                        pts *= 0.3f;
                    pts = Mathf.Lerp(pts, pts * p.health.summaryHealth.SummaryHealthPercent, 0.65f);
                    if (p.IsSlaveOfColony)
                        pts *= 0.75f;
                    if (ModsConfig.BiotechActive && p.RaceProps.Humanlike)
                        pts *= ageCurve.Evaluate(p.ageTracker.AgeBiologicalYearsFloat);
                    pawnPts += pts;
                }
            }

            float rawAdapt = Find.StoryWatcher?.watcherAdaptation?.TotalThreatPointsFactor ?? 1f;
            float adaptEffect = diff?.adaptationEffectFactor ?? 1f;
            float adaptFactor = Mathf.Lerp(1f, rawAdapt, adaptEffect);
            float threatScale = diff?.threatScale ?? 1f;
            float daysFactor = st?.def?.pointsFactorFromDaysPassed?.Evaluate(GenDate.DaysPassedSinceSettle) ?? 1f;
            float currentPoints = StorytellerUtility.DefaultThreatPointsNow(map);

            return new ThreatBreakdown
            {
                EffectiveWealth = effectiveWealth,
                WealthItems = items,
                WealthBuildingsHalf = bldHalf,
                WealthPawns = pawnsWealth,
                FixedWealthMode = fixedWealth,
                WealthPoints = wealthPts,
                PawnPoints = pawnPts,
                AdaptFactor = adaptFactor,
                ThreatScale = threatScale,
                DaysFactor = daysFactor,
                CurrentPoints = currentPoints
            };
        }

        /// <summary>供 get_game_context 使用的两行紧凑财富与袭击点数摘要</summary>
        public static void AppendContextLines(StringBuilder sb, Map map)
        {
            var b = ComputeBreakdown(map);
            string fixedTag = b.FixedWealthMode ? " [按天数递增进度]" : "";
            sb.AppendLine($"- 袭击计算财富: {b.EffectiveWealth:N0}（物品 {b.WealthItems:N0} / 建筑×0.5 {b.WealthBuildingsHalf:N0} / 生物 {b.WealthPawns:N0}）{fixedTag}");
            sb.AppendLine($"- 当前袭击点数: {b.CurrentPoints:N0} 点（财富 {b.WealthPoints:N0} + 人口/战宠 {b.PawnPoints:N0}，适应系数 {b.AdaptFactor:F2} × 难度 {b.ThreatScale:F2}，规模估算见 get_defense_status）");
        }

        /// <summary>供 get_defense_status 使用的紧凑纯数据袭击规模估算</summary>
        public static void AppendDefenseRaidReport(StringBuilder sb, Map map, float? simPoints = null)
        {
            var b = ComputeBreakdown(map);
            float evalPoints = simPoints.HasValue
                ? Mathf.Clamp(simPoints.Value, StorytellerUtility.GlobalPointsMin(), StorytellerUtility.GlobalPointsMax)
                : b.CurrentPoints;

            sb.AppendLine();
            sb.AppendLine(simPoints.HasValue
                ? $"### 袭击规模估算（模拟点数: {evalPoints:N0} 点，当前基准: {b.CurrentPoints:N0} 点）"
                : $"### 袭击规模估算（当前基准: {evalPoints:N0} 点）");
            sb.AppendLine();

            string fixedTag = b.FixedWealthMode ? " [按天数递增进度]" : "";
            sb.AppendLine($"- 点数拆解: 财富 {b.WealthPoints:N0}点 + 人口/战宠 {b.PawnPoints:N0}点 × 适应系数 {b.AdaptFactor:F2} × 难度 {b.ThreatScale:F2} × 天数 {b.DaysFactor:F2} | 袭击计算财富 {b.EffectiveWealth:N0}（物 {b.WealthItems:N0} / 建×0.5 {b.WealthBuildingsHalf:N0} / 生 {b.WealthPawns:N0}）{fixedTag}");

            var factions = GetEligibleHostileFactions(map, evalPoints, ignoreEarliestDays: simPoints.HasValue);
            if (factions.Count == 0)
            {
                sb.AppendLine("- 当前条件下暂无可来袭的敌对派系。");
                return;
            }

            var (strategies, arrivals) = CollectUnlockedModes(map, factions, evalPoints);
            if (strategies.Count > 0 || arrivals.Count > 0)
            {
                string stratStr = strategies.Count > 0 ? string.Join("/", strategies) : "-";
                string arrStr = arrivals.Count > 0 ? string.Join("/", arrivals) : "-";
                sb.AppendLine($"- 已解锁方式: {stratStr} | 抵达: {arrStr}");
            }

            foreach (var faction in factions)
            {
                string? line = BuildFactionSampleLine(map, faction, evalPoints);
                if (!string.IsNullOrEmpty(line))
                    sb.AppendLine(line);
            }
        }

        private static List<Faction> GetEligibleHostileFactions(Map map, float points, bool ignoreEarliestDays)
        {
            var result = new List<(Faction faction, float weight)>();
            var layer = map.Tile.Valid ? map.Tile.LayerDef : null;

            foreach (var f in Find.FactionManager.AllFactionsListForReading)
            {
                if (f == null || !f.HostileTo(Faction.OfPlayer) || f.deactivated) continue;
                if (f.def.pawnGroupMakers.NullOrEmpty()) continue;
                if (!ignoreEarliestDays && GenDate.DaysPassedSinceSettle < f.def.earliestRaidDays) continue;

                if (layer != null)
                {
                    if (!f.def.raidArrivalLayerWhitelist.NullOrEmpty() && !f.def.raidArrivalLayerWhitelist.Contains(layer))
                        continue;
                    if (!f.def.raidArrivalLayerBlacklist.NullOrEmpty() && f.def.raidArrivalLayerBlacklist.Contains(layer))
                        continue;
                }

                float adjPts = SafeAdjustedPoints(points, f, map);
                if (adjPts < f.def.MinPointsToGeneratePawnGroup(PawnGroupKindDefOf.Combat)) continue;
                if (!PawnGroupMakerUtility.CanGenerateAnyNormalGroup(f, adjPts)) continue;

                float weight = f.def.RaidCommonalityFromPoints(points);
                if (weight <= 0f) continue;

                result.Add((f, weight));
            }

            return result
                .OrderByDescending(x => x.weight)
                .Take(MaxDisplayedFactions)
                .Select(x => x.faction)
                .ToList();
        }

        private static float SafeAdjustedPoints(float basePoints, Faction faction, Map map)
        {
            try
            {
                return IncidentWorker_Raid.AdjustedRaidPoints(
                    basePoints,
                    PawnsArrivalModeDefOf.EdgeWalkIn,
                    RaidStrategyDefOf.ImmediateAttack,
                    faction,
                    PawnGroupKindDefOf.Combat,
                    map);
            }
            catch
            {
                return basePoints;
            }
        }

        private static (List<string> strategies, List<string> arrivals) CollectUnlockedModes(
            Map map, List<Faction> factions, float points)
        {
            var strategies = new List<string>();
            var stratSeen = new HashSet<string>(StringComparer.Ordinal);
            var arrivals = new List<string>();
            var arrSeen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var s in DefDatabase<RaidStrategyDef>.AllDefsListForReading)
            {
                if (s == null || s.Worker == null || s.arriveModes.NullOrEmpty()) continue;
                if (s == RaidStrategyDefOf.ImmediateAttackFriendly) continue;
                if (s.defName.IndexOf("Friendly", StringComparison.OrdinalIgnoreCase) >= 0) continue;

                bool strategyUsable = false;
                foreach (var f in factions)
                {
                    var parms = new IncidentParms
                    {
                        target = map,
                        faction = f,
                        points = points,
                        raidStrategy = s
                    };

                    bool canUse;
                    try { canUse = s.Worker.CanUseWith(parms, PawnGroupKindDefOf.Combat); }
                    catch { canUse = false; }
                    if (!canUse) continue;

                    strategyUsable = true;
                    foreach (var mode in s.arriveModes)
                    {
                        if (mode?.Worker == null) continue;
                        bool modeOk;
                        try { modeOk = mode.Worker.CanUseWith(parms) && mode.Worker.GetSelectionWeight(parms) > 0f; }
                        catch { modeOk = false; }
                        if (!modeOk) continue;

                        string arrLabel = FormatArrivalLabel(mode);
                        if (arrSeen.Add(arrLabel))
                            arrivals.Add(arrLabel);
                    }
                }

                if (strategyUsable)
                {
                    string sLabel = FormatStrategyLabel(s);
                    if (stratSeen.Add(sLabel))
                        strategies.Add(sLabel);
                }
            }

            return (strategies, arrivals);
        }

        private static string? BuildFactionSampleLine(Map map, Faction faction, float basePoints)
        {
            float adjPts = SafeAdjustedPoints(basePoints, faction, map);
            var counts = new List<int>(SampleCount);
            var kindTotals = new Dictionary<PawnKindDef, int>();

            for (int i = 0; i < SampleCount; i++)
            {
                int seed = unchecked(faction.loadID * 397 ^ (i + 1) * 7919 ^ (int)Math.Round(adjPts) * 31);
                var groupParms = new PawnGroupMakerParms
                {
                    groupKind = PawnGroupKindDefOf.Combat,
                    tile = map.Tile,
                    faction = faction,
                    points = adjPts,
                    raidStrategy = RaidStrategyDefOf.ImmediateAttack,
                    seed = seed
                };

                Rand.PushState(seed);
                try
                {
                    if (!PawnGroupMakerUtility.TryGetRandomPawnGroupMaker(groupParms, out var gm))
                        continue;

                    int sampleCount = 0;
                    foreach (var kind in gm.GeneratePawnKindsExample(groupParms))
                    {
                        if (kind == null) continue;
                        sampleCount++;
                        kindTotals[kind] = kindTotals.TryGetValue(kind, out int c) ? c + 1 : 1;
                    }
                    if (sampleCount > 0)
                        counts.Add(sampleCount);
                }
                catch (Exception ex)
                {
                    McpLog.Warn($"[RaidThreatEstimator] 抽样派系 {faction.Name} 失败: {ex.Message}");
                }
                finally
                {
                    Rand.PopState();
                }
            }

            if (counts.Count == 0) return null;

            counts.Sort();
            int minCnt = counts[0];
            int maxCnt = counts[counts.Count - 1];
            int medianCnt = counts[counts.Count / 2];

            bool isMech = faction.def.defName.IndexOf("Mechanoid", StringComparison.OrdinalIgnoreCase) >= 0
                          || kindTotals.Keys.All(k => k.RaceProps?.IsMechanoid == true);
            string unit = isMech ? "台" : "人";
            string countText = minCnt == maxCnt
                ? $"{medianCnt}{unit}"
                : $"{minCnt}~{maxCnt}{unit}(中位{medianCnt})";

            var topKinds = kindTotals
                .OrderByDescending(kv => kv.Value)
                .Take(4)
                .Select(kv =>
                {
                    float avg = kv.Value / (float)counts.Count;
                    string numStr = avg >= 1f ? $"{Math.Round(avg):0}" : $"{avg:0.0}";
                    return $"{GetKindLabel(kv.Key)}×{numStr}";
                });

            var weaponPool = new Dictionary<string, WeaponProfile>(StringComparer.Ordinal);
            float sharpMin = float.MaxValue, sharpMax = 0f;
            float bluntMin = float.MaxValue, bluntMax = 0f;
            var specials = new HashSet<string>(StringComparer.Ordinal);

            foreach (var kv in kindTotals)
            {
                var kind = kv.Key;
                float kindWeight = kv.Value / (float)counts.Count;
                CollectKindWeaponProfile(kind, kindWeight, weaponPool, specials);
                CollectKindArmorProfile(kind, faction.def, ref sharpMin, ref sharpMax, ref bluntMin, ref bluntMax, specials);
            }

            string weaponsText = weaponPool.Count > 0
                ? string.Join(", ", weaponPool.Values
                    .OrderByDescending(w => w.Weight)
                    .Take(3)
                    .Select(w => w.IsRanged
                        ? $"{w.Label}({w.Range:0}/{w.ArmorPen:P0})"
                        : $"{w.Label}(近/{w.ArmorPen:P0})"))
                : "无武器";

            string armorText;
            if (sharpMin <= sharpMax && (sharpMax > 0.005f || bluntMax > 0.005f))
            {
                string sharpPart = Mathf.Abs(sharpMax - sharpMin) < 0.03f
                    ? $"{sharpMax:P0}"
                    : $"{sharpMin:P0}~{sharpMax:P0}";
                string bluntPart = Mathf.Abs(bluntMax - bluntMin) < 0.03f
                    ? $"{bluntMax:P0}"
                    : $"{bluntMin:P0}~{bluntMax:P0}";
                armorText = isMech
                    ? $"本体 利器{sharpPart}/钝器{bluntPart}"
                    : $"利器{sharpPart}/钝器{bluntPart}";
            }
            else
            {
                armorText = "无护甲";
            }

            string specialSuffix = specials.Count > 0
                ? $" | 特殊:{string.Join(",", specials)}"
                : "";

            return $"- {faction.Name}: {countText} | {string.Join(", ", topKinds)} | 武器:{weaponsText} | 护甲:{armorText}{specialSuffix}";
        }

        private static void CollectKindWeaponProfile(
            PawnKindDef kind,
            float kindWeight,
            Dictionary<string, WeaponProfile> pool,
            HashSet<string> specials)
        {
            if (kind.canBeSapper) specials.Add("工兵");
            if (kind.isGoodBreacher) specials.Add("破墙兵");

            var allWeapons = PawnWeaponGenerator.AllWeaponPairs;
            if (allWeapons != null && !kind.weaponTags.NullOrEmpty() && kind.weaponMoney.max > 0f)
            {
                if (kind.weaponTags.Contains("GunSingleUse"))
                    specials.Add("单次火箭筒");

                var matched = new List<(ThingStuffPair pair, float weight)>();
                float totalW = 0f;
                for (int i = 0; i < allWeapons.Count; i++)
                {
                    var w = allWeapons[i];
                    if (w.Price > kind.weaponMoney.max) continue;
                    if (kind.weaponStuffOverride != null && w.stuff != kind.weaponStuffOverride) continue;
                    if (w.thing.weaponTags == null || !kind.weaponTags.Any(t => w.thing.weaponTags.Contains(t))) continue;

                    float wt = w.Commonality * Math.Max(w.Price, 1f);
                    if (wt <= 0f) continue;
                    matched.Add((w, wt));
                    totalW += wt;

                    if (w.thing.weaponTags.Contains("GunSingleUse"))
                        specials.Add("单次火箭筒");
                    if (w.thing.weaponTags.Contains("GrenadeDestructive") || w.thing.weaponTags.Contains("GrenadeFlame"))
                        specials.Add("手雷/燃烧瓶");
                }

                if (totalW > 0f)
                {
                    // 按 ThingDef 归并不同材料变体
                    foreach (var grp in matched.GroupBy(m => m.pair.thing))
                    {
                        var def = grp.Key;
                        float share = grp.Sum(m => m.weight) / totalW;
                        var repStuff = grp.OrderByDescending(m => m.weight).First().pair.stuff;
                        ExtractWeaponStats(def, repStuff, out bool isRanged, out float range, out float ap);

                        string key = def.defName;
                        if (pool.TryGetValue(key, out var existing))
                        {
                            existing.Weight += kindWeight * share;
                        }
                        else
                        {
                            pool[key] = new WeaponProfile
                            {
                                Label = def.label ?? def.defName,
                                IsRanged = isRanged,
                                Range = range,
                                ArmorPen = ap,
                                Weight = kindWeight * share
                            };
                        }
                    }
                    return;
                }
            }

            // 生物 / 无外部武器机械族（如镰刀机）回退到种族自带工具
            var raceTools = kind.race?.tools;
            if (raceTools != null && raceTools.Count > 0)
            {
                var bestTool = raceTools.OrderByDescending(t => t.power).First();
                float ap = bestTool.armorPenetration >= 0f ? bestTool.armorPenetration : bestTool.power * 0.015f;
                string key = $"{kind.race!.defName}:melee";
                string label = !string.IsNullOrEmpty(bestTool.label) ? bestTool.label : "近战";
                if (pool.TryGetValue(key, out var existing))
                    existing.Weight += kindWeight;
                else
                    pool[key] = new WeaponProfile { Label = label, IsRanged = false, Range = 1f, ArmorPen = ap, Weight = kindWeight };
            }
        }

        private static void ExtractWeaponStats(ThingDef def, ThingDef? stuff, out bool isRanged, out float range, out float ap)
        {
            isRanged = def.IsRangedWeapon;
            range = 1f;
            ap = 0f;

            if (isRanged && def.Verbs != null && def.Verbs.Count > 0)
            {
                var v = def.Verbs.FirstOrDefault(vb => vb.defaultProjectile != null) ?? def.Verbs[0];
                range = v.range;
                var proj = v.defaultProjectile?.projectile;
                if (proj != null)
                {
                    ap = proj.GetArmorPenetration(null);
                    float apMult = def.GetStatValueAbstract(StatDefOf.RangedWeapon_ArmorPenetrationMultiplier, stuff);
                    if (apMult > 0f && !Mathf.Approximately(apMult, 1f))
                        ap *= apMult;
                }
            }
            else if (def.tools != null && def.tools.Count > 0)
            {
                var best = def.tools.OrderByDescending(t => t.power).First();
                ap = best.armorPenetration >= 0f ? best.armorPenetration : best.power * 0.015f;
            }
        }

        private static void CollectKindArmorProfile(
            PawnKindDef kind,
            FactionDef? factionDef,
            ref float sharpMin,
            ref float sharpMax,
            ref float bluntMin,
            ref float bluntMax,
            HashSet<string> specials)
        {
            float innateSharp = kind.race?.GetStatValueAbstract(StatDefOf.ArmorRating_Sharp) ?? 0f;
            float innateBlunt = kind.race?.GetStatValueAbstract(StatDefOf.ArmorRating_Blunt) ?? 0f;

            if (kind.RaceProps == null || !kind.RaceProps.Humanlike)
            {
                UpdateRange(innateSharp, innateBlunt, ref sharpMin, ref sharpMax, ref bluntMin, ref bluntMax);
                return;
            }

            float kindBestSharp = innateSharp;
            float kindBestBlunt = innateBlunt;
            float kindMinArmorSharp = float.MaxValue;
            float kindMinArmorBlunt = float.MaxValue;
            bool foundProtective = false;

            // 必穿护甲
            if (!kind.apparelRequired.NullOrEmpty())
            {
                foreach (var def in kind.apparelRequired)
                {
                    if (def == null) continue;
                    if (def == ThingDefOf.Apparel_ShieldBelt)
                    {
                        specials.Add("护盾腰带");
                        continue;
                    }
                    var stuff = def.MadeFromStuff ? GenStuff.DefaultStuffFor(def) : null;
                    float s = def.GetStatValueAbstract(StatDefOf.ArmorRating_Sharp, stuff);
                    float bl = def.GetStatValueAbstract(StatDefOf.ArmorRating_Blunt, stuff);
                    if (s > kindBestSharp) kindBestSharp = s;
                    if (bl > kindBestBlunt) kindBestBlunt = bl;
                    if (s >= 0.1f)
                    {
                        foundProtective = true;
                        if (s < kindMinArmorSharp) kindMinArmorSharp = s;
                        if (bl < kindMinArmorBlunt) kindMinArmorBlunt = bl;
                    }
                }
            }

            // 按标签与预算匹配护甲池
            if (!kind.apparelTags.NullOrEmpty() && kind.apparelMoney.max > 0f)
            {
                var pairs = GetAllApparelPairs();
                for (int i = 0; i < pairs.Count; i++)
                {
                    var p = pairs[i];
                    if (p.Price > kind.apparelMoney.max) continue;
                    if (p.stuff != null && factionDef != null && !kind.ignoreFactionApparelStuffRequirements && !factionDef.CanUseStuffForApparel(p.stuff))
                        continue;
                    var tags = p.thing.apparel?.tags;
                    if (tags.NullOrEmpty()) continue;
                    if (!kind.apparelTags.Any(t => tags.Contains(t))) continue;
                    if (!kind.apparelDisallowTags.NullOrEmpty() && kind.apparelDisallowTags.Any(t => tags.Contains(t)))
                        continue;

                    if (p.thing == ThingDefOf.Apparel_ShieldBelt)
                    {
                        specials.Add("护盾腰带");
                        continue;
                    }

                    float s = p.thing.GetStatValueAbstract(StatDefOf.ArmorRating_Sharp, p.stuff);
                    float bl = p.thing.GetStatValueAbstract(StatDefOf.ArmorRating_Blunt, p.stuff);
                    if (s > kindBestSharp) kindBestSharp = s;
                    if (bl > kindBestBlunt) kindBestBlunt = bl;
                    if (s >= 0.1f)
                    {
                        foundProtective = true;
                        if (s < kindMinArmorSharp) kindMinArmorSharp = s;
                        if (bl < kindMinArmorBlunt) kindMinArmorBlunt = bl;
                    }
                }
            }

            if (foundProtective)
            {
                UpdateRange(kindMinArmorSharp, kindMinArmorBlunt, ref sharpMin, ref sharpMax, ref bluntMin, ref bluntMax);
                UpdateRange(kindBestSharp, kindBestBlunt, ref sharpMin, ref sharpMax, ref bluntMin, ref bluntMax);
            }
            else
            {
                UpdateRange(kindBestSharp, kindBestBlunt, ref sharpMin, ref sharpMax, ref bluntMin, ref bluntMax);
            }
        }

        private static void UpdateRange(
            float sharp, float blunt,
            ref float sharpMin, ref float sharpMax,
            ref float bluntMin, ref float bluntMax)
        {
            if (sharp < sharpMin) sharpMin = sharp;
            if (sharp > sharpMax) sharpMax = sharp;
            if (blunt < bluntMin) bluntMin = blunt;
            if (blunt > bluntMax) bluntMax = blunt;
        }

        private static string GetKindLabel(PawnKindDef kind)
        {
            if (!string.IsNullOrEmpty(kind.label)) return kind.label;
            return kind.defName;
        }

        private static string FormatStrategyLabel(RaidStrategyDef s) => s.defName switch
        {
            "ImmediateAttack" => "直接进攻",
            "ImmediateAttackSmart" => "智能进攻",
            "ImmediateAttackSappers" => "工兵",
            "ImmediateAttackBreaching" or "ImmediateAttackBreachingSmart" => "破墙",
            "StageThenAttack" => "整队进攻",
            "Siege" => "围攻",
            "PsychicRitualSiege" => "灵能仪式围攻",
            "ShamblerAssault" => "蹒跚者突袭",
            _ => !string.IsNullOrEmpty(s.letterLabelEnemy) ? s.letterLabelEnemy : s.defName
        };

        private static string FormatArrivalLabel(PawnsArrivalModeDef m) => m.defName switch
        {
            "EdgeWalkIn" or "EdgeWalkInGroups" or "EdgeWalkInDistributed" => "徒步",
            "EdgeDrop" or "EdgeDropGroups" => "边缘空投",
            "CenterDrop" => "中心空投",
            "RandomDrop" => "分散空投",
            "EmergeFromWater" => "水域突袭",
            _ => !string.IsNullOrEmpty(m.label) ? m.label : m.defName
        };
    }
}

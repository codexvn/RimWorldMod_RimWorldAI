using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using UnityEngine;
using Verse;
using RimWorld;

namespace RimWorldMCP.Tools
{
    public static class CameraHelper
    {
        private const float MaxZoomOut = 45f;
        private const float MinZoomIn = 25f;

        /// <summary>移动到区域中心，自动缩放到舒适视野（12~45 格）</summary>
        public static async Task MoveToRange(int minX, int minZ, int maxX, int maxZ)
        {
            await McpCommandQueue.DispatchAsync<object?>(() =>
            {
                var map = Find.CurrentMap;
                if (map == null) return null;

                var driver = Find.CameraDriver;
                float aspect = (float)UI.screenWidth / (float)UI.screenHeight;

                float centerX = (minX + maxX + 1) / 2f;
                float centerZ = (minZ + maxZ + 1) / 2f;
                float rectW = (maxX - minX + 1);
                float rectH = (maxZ - minZ + 1);

                // 加 30% 留白，计算能舒适容纳目标区域的缩格大小
                float needSizeW = (rectW * 1.3f) / (2f * aspect);
                float needSizeH = (rectH * 1.3f) / 2f;
                float needSize = Mathf.Max(needSizeW, needSizeH);
                float idealSize = Mathf.Clamp(needSize, MinZoomIn, MaxZoomOut);
                float curSize = driver.RootSize;

                // 当前缩放与理想值差异小于 20% 时不调整（避免抖）
                float targetSize;
                if (Mathf.Abs(curSize - idealSize) / Mathf.Max(curSize, 0.01f) < 0.2f)
                    targetSize = curSize;
                else
                    targetSize = idealSize;

                float targetY = 15f + (targetSize - driver.config.sizeRange.min)
                    / (driver.config.sizeRange.max - driver.config.sizeRange.min) * 50f;
                var targetLoc = new Vector3(centerX, targetY, centerZ);

                driver.PanToMapLocAndSize(targetLoc, targetSize, 0.35f);

                return null;
            });

            await Task.Delay(400);
        }

        // ============== 自动追踪殖民者集群 ==============

        /// <summary>为 true 期间自动跟踪暂停。由截图流程在主线程上置位与清除：采样与截帧之间不允许相机移动</summary>
        internal static bool CameraHold;

        private static double _lastAutoTrackCheckReal;
        private static double _noColonistVisibleSince;
        private const double AutoTrackCheckIntervalSec = 2.0;
        private const double AutoTrackTriggerDelaySec = 1.0;
        private const float ClusterDistance = 20f;

        /// <summary>
        /// 每帧由 GameComponentUpdate 末尾调用。战斗时持续追踪战斗集群；
        /// 非战斗时殖民者离开视野后自动回追。暂停状态下也会跟踪。
        /// </summary>
        public static void AutoTrackColonistsTick()
        {
            if (RimWorldMCPMod.Instance?.Settings?.AutoTrackColonists != true)
                return;
            if (CameraHold)
                return;

            var now = Time.realtimeSinceStartupAsDouble;

            var map = Find.CurrentMap;
            if (map == null) return;

            var colonists = map.mapPawns.FreeColonistsSpawned;
            if (colonists.Count == 0) return;

            // 检查是否有战斗中的殖民者（征召 或 战斗 Job）
            var combatColonists = colonists.Where(c =>
                c.Drafted ||
                (c.CurJobDef != null && (
                    c.CurJobDef == JobDefOf.AttackMelee ||
                    c.CurJobDef == JobDefOf.AttackStatic ||
                    c.CurJobDef == JobDefOf.UseVerbOnThingStatic ||
                    c.CurJobDef == JobDefOf.Wait_Combat))
            ).ToList();

            if (combatColonists.Count > 0)
            {
                // 战斗模式：快速追踪（0.5 秒），始终跟随战斗集群
                if (now - _lastAutoTrackCheckReal < 0.5)
                    return;
                _lastAutoTrackCheckReal = now;

                var combatCluster = FindBestCluster(combatColonists);
                if (combatCluster == null) return;

                var viewRect = Find.CameraDriver.CurrentViewRect;
                var cc = combatCluster.Value;
                int cx = (cc.minX + cc.maxX) / 2, cz = (cc.minZ + cc.maxZ) / 2;

                // 战斗集群的中心点已在视野内则不重复移动
                if (viewRect.Contains(new IntVec3(cx, 0, cz)))
                    return;

                _ = MoveToRange(cc.minX, cc.minZ, cc.maxX, cc.maxZ);
                _noColonistVisibleSince = now;
                return;
            }

            // 非战斗模式：大部分殖民者离开屏幕聚焦区域后才跟踪集群中心
            if (now - _lastAutoTrackCheckReal < AutoTrackCheckIntervalSec)
                return;
            _lastAutoTrackCheckReal = now;

            {
                var viewRect = Find.CameraDriver.CurrentViewRect;
                // 聚焦区域 = 视野中心的 2/3 范围
                int focusW = Math.Max(1, viewRect.Width * 2 / 3);
                int focusH = Math.Max(1, viewRect.Height * 2 / 3);
                int cx = viewRect.CenterCell.x;
                int cz = viewRect.CenterCell.z;
                var focusRect = CellRect.FromLimits(cx - focusW / 2, cz - focusH / 2, cx + focusW / 2, cz + focusH / 2);

                int inFocus = 0;
                foreach (var c in colonists)
                {
                    if (focusRect.Contains(c.Position))
                        inFocus++;
                }

                // 超半数的殖民者在聚焦区域 → 不跟踪
                if (colonists.Count > 0 && (float)inFocus / colonists.Count >= 0.5f)
                {
                    _noColonistVisibleSince = now;
                    return;
                }
            }

            if (_noColonistVisibleSince <= 0)
                _noColonistVisibleSince = now;
            if (now - _noColonistVisibleSince < AutoTrackTriggerDelaySec)
                return;

            if (colonists.Count > 0)
            {
                var bestCluster = FindBestCluster(colonists);
                if (bestCluster == null) return;

                _ = MoveToRange(bestCluster.Value.minX, bestCluster.Value.minZ,
                               bestCluster.Value.maxX, bestCluster.Value.maxZ);
                Messages.Message("AI 视角移动", MessageTypeDefOf.SilentInput, false);
            }
            else
            {
                _ = MoveToRange(0, 0, map.Size.x - 1, map.Size.z - 1);
            }
        }

        /// <summary>殖民者当前 Job → 镜头聚簇权重。按 JobDef 引用匹配，对 defName 漂移免疫</summary>
        private static readonly Dictionary<JobDef, int> JobWeightMap = BuildJobWeightMap();

        private static Dictionary<JobDef, int> BuildJobWeightMap()
        {
            var map = new Dictionary<JobDef, int>();
            void Add(JobDef? def, int weight)
            {
                if (def != null) map[def] = weight;
            }

            // 战斗 / 紧急（原字符串表大半 defName 已失效：WaitCombat→Wait_Combat、TendSelf 并入
            // TendPatient、Craft/Smelt→DoBill、Construct→FinishFrame、Sleep→LayDown、FightFire→BeatFire）
            Add(JobDefOf.AttackMelee, 10);
            Add(JobDefOf.AttackStatic, 10);
            Add(JobDefOf.UseVerbOnThingStatic, 10);
            Add(JobDefOf.Wait_Combat, 10);
            Add(JobDefOf.Flee, 10);
            Add(JobDefOf.FleeAndCower, 10);
            Add(JobDefOf.TendPatient, 10);
            Add(JobDefOf.VisitSickPawn, 10);
            Add(JobDefOf.Arrest, 10);
            Add(JobDefOf.Capture, 10);
            Add(JobDefOf.Rescue, 10);
            Add(JobDefOf.ExtinguishSelf, 10);
            Add(JobDefOf.ExtinguishFiresNearby, 10);
            Add(JobDefOf.BeatFire, 10);
            Add(JobDefOf.Hunt, 10);
            // 建造 / 生产
            Add(JobDefOf.BuildRoof, 5);
            Add(JobDefOf.RemoveRoof, 5);
            Add(JobDefOf.FinishFrame, 5);
            Add(JobDefOf.Deconstruct, 5);
            Add(JobDefOf.Mine, 5);
            Add(JobDefOf.DoBill, 5);
            Add(JobDefOf.Research, 5);
            Add(JobDefOf.Sow, 5);
            Add(JobDefOf.Harvest, 5);
            Add(JobDefOf.CutPlant, 5);
            // 搬运 / 日常
            Add(JobDefOf.HaulToCell, 2);
            Add(JobDefOf.HaulToContainer, 2);
            Add(JobDefOf.Clean, 2);
            Add(JobDefOf.Wait_Wander, 1);
            Add(JobDefOf.Wait, 1);
            Add(JobDefOf.Wait_Downed, 1);
            Add(JobDefOf.LayDown, 1);
            Add(JobDefOf.Goto, 1);
            return map;
        }

        private static int GetColonistWeight(Pawn pawn)
        {
            try
            {
                if (pawn.Drafted) return 10;
                if (pawn.mindState.IsIdle) return 1;
                var jd = pawn.CurJobDef;
                if (jd != null && JobWeightMap.TryGetValue(jd, out var w)) return w;
                return 3;
            }
            catch (Exception ex) { McpLog.Warn($"[CameraHelper] 读取殖民者权重失败: {ex.Message}"); return 1; }
        }

        /// <summary>连通分量聚类：距离 ≤ ClusterDistance 的殖民者归为一簇</summary>
        private static (int minX, int minZ, int maxX, int maxZ)? FindBestCluster(List<Pawn> colonists)
        {
            int n = colonists.Count;
            if (n == 0) return null;

            // 提取位置
            var positions = new List<(Pawn pawn, IntVec3 pos)>();
            foreach (var c in colonists)
                if (c.Spawned)
                    positions.Add((c, c.Position));

            if (positions.Count == 0) return null;

            var visited = new bool[positions.Count];
            int bestScore = -1;
            (int minX, int minZ, int maxX, int maxZ)? bestCluster = null;

            for (int i = 0; i < positions.Count; i++)
            {
                if (visited[i]) continue;

                // BFS 找簇
                var queue = new Queue<int>();
                queue.Enqueue(i);
                visited[i] = true;

                int minX = positions[i].pos.x, minZ = positions[i].pos.z;
                int maxX = positions[i].pos.x, maxZ = positions[i].pos.z;
                int clusterScore = 0;

                while (queue.Count > 0)
                {
                    int idx = queue.Dequeue();
                    var p_pos = positions[idx].pos;
                    clusterScore += GetColonistWeight(positions[idx].pawn);
                    minX = Math.Min(minX, p_pos.x);
                    minZ = Math.Min(minZ, p_pos.z);
                    maxX = Math.Max(maxX, p_pos.x);
                    maxZ = Math.Max(maxZ, p_pos.z);

                    for (int j = 0; j < positions.Count; j++)
                    {
                        if (visited[j]) continue;
                        var d = Mathf.Sqrt(
                            (positions[j].pos.x - p_pos.x) * (positions[j].pos.x - p_pos.x) +
                            (positions[j].pos.z - p_pos.z) * (positions[j].pos.z - p_pos.z));
                        if (d <= ClusterDistance)
                        {
                            visited[j] = true;
                            queue.Enqueue(j);
                        }
                    }
                }

                if (clusterScore > bestScore)
                {
                    bestScore = clusterScore;
                    bestCluster = (minX, minZ, maxX, maxZ);
                }
            }

            return bestCluster;
        }

        internal static Pawn? FindPawnById(Map map, int id)
        {
            foreach (var p in map.mapPawns.AllPawnsSpawned)
                if (p.thingIDNumber == id) return p;
            return null;
        }

        internal static Thing? FindThingById(Map map, int id)
        {
            foreach (var t in map.listerThings.AllThings)
                if (t.thingIDNumber == id) return t;
            return null;
        }
    }
}

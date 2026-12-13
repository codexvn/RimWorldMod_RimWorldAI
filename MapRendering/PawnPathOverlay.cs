using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI;

namespace RimWorldMCP.MapRendering
{
    /// <summary>
    /// 地图路线常驻覆盖层：每帧绘制自由殖民者与可见活跃敌人的寻路路径、终点圆圈及任务目标连线。
    /// 走原版 GenDraw 渲染管线，take_screenshot 截帧时同步入图。
    /// </summary>
    public static class PawnPathOverlay
    {
        private const float LineWidth = 0.2f;
        private const float DestRingRadius = 0.35f;

        public static void Tick(Map? map)
        {
            if (map == null) return;
            if (RimWorldMCPMod.Instance?.Settings is not { ShowPawnPaths: true }) return;
            if (!WorldRendererUtility.DrawingMap) return;
            if (Find.ScreenshotModeHandler?.Active == true) return;

            float y = AltitudeLayer.Item.AltitudeFor();
            var selector = Find.Selector;

            foreach (var pawn in map.mapPawns.AllPawnsSpawned)
            {
                if (pawn.Dead || pawn.Downed) continue;

                if (pawn.IsFreeColonist)
                {
                    // 已选中的殖民者由原版 SelectionDrawer 绘制白色路径，避免同高度叠线
                    if (selector != null && selector.IsSelected(pawn)) continue;
                    var color = pawn.Drafted ? SimpleColor.Yellow : SimpleColor.Cyan;
                    DrawColonistOverlay(pawn, map, color, y);
                }
                else if (!pawn.Fogged() && pawn.HostileTo(Faction.OfPlayer))
                {
                    DrawEnemyOverlay(pawn, map, y);
                }
            }
        }

        private static void DrawColonistOverlay(Pawn pawn, Map map, SimpleColor color, float y)
        {
            bool drewPath = TryDrawPath(pawn, color, y, out Vector3 anchor);
            var jobs = pawn.jobs;
            if (jobs == null) return;

            if (!drewPath)
            {
                anchor = pawn.Position.ToVector3Shifted();
                anchor.y = y;

                var curJob = jobs.curJob;
                if (curJob != null && curJob.def != JobDefOf.LayDown && TryGetTargetPos(curJob.targetA, map, y, out var targetPos))
                {
                    GenDraw.DrawLineBetween(anchor, targetPos, color, LineWidth);
                    anchor = targetPos;
                }
            }

            var queue = jobs.jobQueue;
            if (queue == null) return;
            for (int i = 0; i < queue.Count; i++)
            {
                var queuedJob = queue[i].job;
                if (queuedJob == null) continue;

                if (TryGetTargetPos(queuedJob.targetA, map, y, out var targetPos))
                {
                    GenDraw.DrawLineBetween(anchor, targetPos, color, LineWidth);
                    anchor = targetPos;
                    continue;
                }

                var targetQueueA = queuedJob.targetQueueA;
                if (targetQueueA == null) continue;
                for (int j = 0; j < targetQueueA.Count; j++)
                {
                    if (TryGetTargetPos(targetQueueA[j], map, y, out var qPos))
                    {
                        GenDraw.DrawLineBetween(anchor, qPos, color, LineWidth);
                        anchor = qPos;
                    }
                }
            }
        }

        private static void DrawEnemyOverlay(Pawn pawn, Map map, float y)
        {
            if (TryDrawPath(pawn, SimpleColor.Red, y, out _))
                return;

            // 原地接敌或攻击墙体时标出当前攻击目标连线
            var curJob = pawn.CurJob;
            if (curJob != null
                && (curJob.def == JobDefOf.AttackStatic || curJob.def == JobDefOf.AttackMelee)
                && TryGetTargetPos(curJob.targetA, map, y, out var targetPos))
            {
                var origin = pawn.DrawPos;
                origin.y = y;
                GenDraw.DrawLineBetween(origin, targetPos, SimpleColor.Red, LineWidth);
            }
        }

        private static bool TryDrawPath(Pawn pawn, SimpleColor color, float y, out Vector3 destPos)
        {
            destPos = default;
            var path = pawn.pather?.curPath;
            if (path == null || !path.Found || path.NodesLeftCount <= 0)
                return false;

            int count = path.NodesLeftCount;
            var first = path.Peek(0).ToVector3Shifted();
            first.y = y;

            var drawPos = pawn.DrawPos;
            drawPos.y = y;
            if ((drawPos - first).sqrMagnitude > 0.01f)
                GenDraw.DrawLineBetween(drawPos, first, color, LineWidth);

            var prev = first;
            for (int i = 1; i < count; i++)
            {
                var next = path.Peek(i).ToVector3Shifted();
                next.y = y;
                GenDraw.DrawLineBetween(prev, next, color, LineWidth);
                prev = next;
            }

            destPos = prev;
            GenDraw.DrawCircleOutline(destPos, DestRingRadius, color);
            return true;
        }

        private static bool TryGetTargetPos(LocalTargetInfo target, Map map, float y, out Vector3 pos)
        {
            pos = default;
            if (!target.IsValid) return false;
            if (target.HasThing && (!target.Thing.Spawned || target.Thing.Map != map))
                return false;
            pos = target.CenterVector3;
            pos.y = y;
            return true;
        }
    }
}

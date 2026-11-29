using Verse;
using Verse.AI;

namespace RimWorldMCP
{
    /// <summary>
    /// Job 排队模式
    /// </summary>
    public enum QueueMode
    {
        /// <summary>不排队，清空队列替换当前任务</summary>
        Replace,
        /// <summary>排到队尾（等价 Shift+右键）</summary>
        End,
        /// <summary>排到队首（MCP 指令优先）</summary>
        Front
    }

    /// <summary>
    /// 统一 Job 排队入口，封装 TryTakeOrderedJob + 队列位置控制。
    /// </summary>
    public static class JobQueueHelper
    {
        /// <summary>
        /// 尝试将 Job 加入队列。
        /// </summary>
        /// <param name="pawn">目标殖民者</param>
        /// <param name="job">要执行的 Job</param>
        /// <param name="mode">排队模式，默认 Front（MCP 指令优先）</param>
        /// <returns>是否成功加入队列</returns>
        public static bool TryTake(Pawn pawn, Job job, QueueMode mode = QueueMode.Front)
        {
            bool requestQueueing = mode != QueueMode.Replace;
            if (!pawn.jobs.TryTakeOrderedJob(job, JobTag.Misc, requestQueueing))
                return false;

            // Front 模式：将刚排到队尾的 Job 提取到队首
            if (mode == QueueMode.Front && pawn.CurJob != job && pawn.jobs.jobQueue != null)
            {
                pawn.jobs.jobQueue.Extract(job);
                pawn.jobs.jobQueue.EnqueueFirst(job, JobTag.Misc);
            }
            return true;
        }

        /// <summary>
        /// 执行者当前不能接受玩家指令的原因，形如「某殖民者 已倒地」「某殖民者 濒死休眠中」；能接受时返回 null。
        /// 游戏的右键菜单对这两种状态一律拒绝，而 TryTakeOrderedJob 与征召开关都不检查：照发会回报成功却没人执行，
        /// 濒死休眠者还会被中断休眠。给殖民者下指令的工具都要在产生任何副作用之前用它拒绝，在返回的文字后面接上「，无法……」。
        /// </summary>
        public static string? IncapableReason(Pawn pawn)
        {
            if (pawn.Downed) return $"{pawn.LabelShort} 已倒地";
            if (pawn.Deathresting) return $"{pawn.LabelShort} 濒死休眠中";
            return null;
        }
    }
}

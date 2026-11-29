using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Verse;
using Verse.AI;
using RimWorld;
using RimWorldMCP;

namespace RimWorldMCP.Tools
{
    public class Tool_IngestItem : ITool, IRequiresAdvanceTick
    {
        public string Name => "ingest_item";
        public string Description => "强制殖民者食用/饮用/服用指定物品（食物、药物、饮料）。利用游戏 Job 系统（Ingest），殖民者将自动走过去使用。";
        public JsonElement InputSchema => JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                colonist_id = new { type = "integer", description = "殖民者 ID（来自 get_colonists）" },
                thing_id = new { type = "integer", description = "物品唯一 ID（来自 get_tile_detail）" },
                queue = new { type = "boolean", description = "加入任务队列末尾而非立即执行（默认 true）", @default = true }
            },
            required = new[] { "colonist_id", "thing_id" }
        });

        public async Task<ToolResult> ExecuteAsync(JsonElement? args)
        {
            if (args == null) return ToolResult.Error("缺少参数");
            if (!args.Value.TryGetProperty("colonist_id", out var jCid) || !jCid.TryGetInt32(out var colonistId))
                return ToolResult.Error("缺少必填参数: colonist_id");

            if (!args.Value.TryGetProperty("thing_id", out var jTid) || !jTid.TryGetInt32(out var thingId))
                return ToolResult.Error("缺少必填参数: thing_id");

            bool queue = true;
            if (args.Value.TryGetProperty("queue", out var jQueue) && jQueue.ValueKind == JsonValueKind.False)
                queue = false;
            var capQueue = queue;

            return await McpCommandQueue.DispatchAsync(() =>
            {
                try
                {
                    var colonists = PawnsFinder.AllMaps_FreeColonistsSpawned;
                    if (colonists == null || colonists.Count == 0)
                        return ToolResult.Error("当前没有自由殖民者。");

                    Pawn pawn = colonists.FirstOrDefault(c => c.thingIDNumber == colonistId);
                    if (pawn == null)
                        return ToolResult.Error($"找不到殖民者 ID={colonistId}");

                    if (JobQueueHelper.IncapableReason(pawn) is string incapable)
                        return ToolResult.Error($"{incapable}，无法执行服食。");

                    Map map = Find.CurrentMap;
                    if (map == null)
                        return ToolResult.Error("没有当前地图。");

                    // 在全地图中查找目标（AllThings + 校验链过滤，与原版 FloatMenuOptionProvider_Ingest 一致）
                    var allThings = map.listerThings.AllThings;
                    if (allThings == null || allThings.Count == 0)
                        return ToolResult.Error("地图上没有任何物品。");

                    Thing? thing = allThings.FirstOrDefault(t => t.thingIDNumber == thingId);
                    if (thing == null)
                        return ToolResult.Error($"找不到匹配 ID={thingId} 的物品。");

                    // 校验 —— 对齐 FloatMenuOptionProvider_Ingest
                    if (thing.def.ingestible == null || !thing.def.ingestible.showIngestFloatOption)
                        return ToolResult.Error($"{thing.Label} 不可食用。");

                    if (!thing.IngestibleNow || !pawn.RaceProps.CanEverEat(thing.def))
                        return ToolResult.Error($"{pawn.Name.ToStringShort} 无法食用 {thing.Label}。");

                    if (!thing.def.IsDrug && !pawn.FoodIsSuitable(thing.def))
                        return ToolResult.Error($"{thing.Label} 对该殖民者不适宜。");

                    if (thing.def.IsDrug && !pawn.DrugIsSuitable(thing.def))
                        return ToolResult.Error($"{thing.Label} 对该殖民者不适宜（药物耐受/成瘾问题）。");

                    if (thing.def.IsNonMedicalDrug && !pawn.CanTakeDrug(thing.def))
                        return ToolResult.Error($"{pawn.Name.ToStringShort} 受戒酒/禁药特性影响，无法使用 {thing.Label}。");

                    if (!pawn.CanReach(thing, PathEndMode.OnCell, Danger.Deadly))
                        return ToolResult.Error($"{pawn.Name.ToStringShort} 无法到达 {thing.Label}。");

                    // 计算服食数量
                    int willIngestCount;
                    if (thing.def.IsDrug)
                    {
                        willIngestCount = 1;
                    }
                    else
                    {
                        float nutrition = FoodUtility.NutritionForEater(pawn, thing);
                        willIngestCount = FoodUtility.WillIngestStackCountOf(pawn, thing.def, nutrition);
                    }

                    int maxAmount = FoodUtility.GetMaxAmountToPickup(thing, pawn, willIngestCount);
                    if (maxAmount <= 0)
                        return ToolResult.Error($"{pawn.Name.ToStringShort} 无法拾取 {thing.Label}（携带能力不足或物品不可用）。");

                    // 执行服食 Job
                    thing.SetForbidden(false, true);
                    Job job = JobMaker.MakeJob(JobDefOf.Ingest, thing);
                    job.count = maxAmount;
                    // End: 服食/吃药，追加到队尾
                    if (!JobQueueHelper.TryTake(pawn, job, QueueMode.End))
                        return ToolResult.Error($"{pawn.Name.ToStringShort} 无法执行服食（物品可能已被占用或当前任务无法中断）。");

                    return ToolResult.Success($"殖民者已前往服食: {thing.Label} x{maxAmount}");
                }
                catch (Exception ex)
                {
                    return ToolResult.Error($"服食失败: {ex.Message}");
                }
            });
        }
        public (int minX, int minZ, int maxX, int maxZ)? GetTargetRange(JsonElement? args)
        {
            if (args == null) return null;
            var map = Find.CurrentMap;
            if (map == null) return null;
            if (!args.Value.TryGetProperty("colonist_id", out var jA) || !jA.TryGetInt32(out var idA)) return null;
            if (!args.Value.TryGetProperty("thing_id", out var jB) || !jB.TryGetInt32(out var idB)) return null;
            var a = CameraHelper.FindPawnById(map, idA);
            var b = CameraHelper.FindThingById(map, idB);
            if (a == null || b == null) return null;
            return (Math.Min(a.Position.x, b.Position.x), Math.Min(a.Position.z, b.Position.z),
                    Math.Max(a.Position.x, b.Position.x), Math.Max(a.Position.z, b.Position.z));
        }
    }
}

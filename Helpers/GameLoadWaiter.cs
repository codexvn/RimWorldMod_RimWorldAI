using System;
using System.Linq;
using System.Threading.Tasks;
using RimWorld;
using Verse;

namespace RimWorldMCP.Helpers
{
    /// <summary>加载完成后可供工具返回的摘要。</summary>
    internal readonly record struct GameLoadSummary(int ColonistCount, int MapWidth, int MapHeight);

    /// <summary>一次等待的结局，五种互斥。</summary>
    internal enum GameLoadOutcomeKind
    {
        /// <summary>新的一局已就绪（游戏完成回调已打点）且地图已可用。</summary>
        Finished,
        /// <summary>游戏弹出了确认对话框（版本或 mod 列表不匹配），加载停在了对话框上。</summary>
        BlockedByDialog,
        /// <summary>游戏没有接受本次加载请求：长事件没有入队，多半是版本或 mod 检查被拒。</summary>
        NeverStarted,
        /// <summary>加载流程已经启动，但中途失败回到了主菜单，存档没有被读取。</summary>
        Failed,
        /// <summary>加载已经在进行，但超过了等待上限仍未完成。</summary>
        TimedOut,
    }

    /// <summary>
    /// 等待结局。只有 Finished 带有 Summary；其余结局不带数据，原因由结局种类本身说明。
    /// 只能通过 GameLoadWaiter 的工厂方法创建，以保证字段与结局一致。
    /// </summary>
    internal readonly record struct GameLoadOutcome
    {
        public GameLoadOutcomeKind Kind { get; }
        public GameLoadSummary? Summary { get; }

        private GameLoadOutcome(GameLoadOutcomeKind kind, GameLoadSummary? summary)
        {
            Kind = kind;
            Summary = summary;
        }

        internal static GameLoadOutcome Finished(GameLoadSummary summary) => new(GameLoadOutcomeKind.Finished, summary);
        internal static GameLoadOutcome BlockedByDialog() => new(GameLoadOutcomeKind.BlockedByDialog, null);
        internal static GameLoadOutcome NeverStarted() => new(GameLoadOutcomeKind.NeverStarted, null);
        internal static GameLoadOutcome Failed() => new(GameLoadOutcomeKind.Failed, null);
        internal static GameLoadOutcome TimedOut() => new(GameLoadOutcomeKind.TimedOut, null);
    }

    /// <summary>
    /// 等待一次游戏加载（新开局或读档）结束。完成信号不靠轮询游戏状态，而靠加载代次：
    /// GameComponent 的 LoadedGame / StartedNewGame 回调在游戏真正就绪时递增静态计数，
    /// 等待方持有发起时的基线，代次前进即成功。轮询会被加载长事件整体阻塞
    /// （Root.Update 在长事件期间不调 UIRootUpdate，主线程队列无人消费），所以轮询只用于
    /// 失败与拦截这两个「长事件已经结束」后的补判，不能用来观测进行中的加载。
    /// restart_game 与 load_game 共用这一段等待。
    /// </summary>
    internal static class GameLoadWaiter
    {
        /// <summary>
        /// 等待加载完成的上限。大存档读入、地图上全部实体生成可能要几十秒，取 120 秒留出足够余量；
        /// 超过它基本可以判定加载卡住或失败，再等下去只会让工具调用一直挂着。
        /// </summary>
        private const int LoadTimeoutSeconds = 120;

        /// <summary>
        /// 判定「已启动的加载以失败告终」前的宽限。加载长事件一旦启动，轮询会被整体阻塞，
        /// 只有它结束（失败回主菜单）后轮询才恢复；用同一段宽限兼顾「尚未开跑」和「快速失败」两种情形，
        /// 避免把还在排队的加载误判成失败。
        /// </summary>
        private const int FailGraceSeconds = 10;

        /// <summary>两次状态查询之间的间隔。查询经主线程队列执行，间隔太密会挤占主线程、反而拖慢加载。</summary>
        private const int PollIntervalMs = 500;

        /// <summary>不接受弹窗提醒的拒绝请求补判时长：检查被拒时对话框是同步弹出的，短暂轮询只为兜底时序。</summary>
        private const int RefusedCheckSeconds = 2;

        /// <summary>
        /// 加载代次。必须放静态字段：GameComponent 是存档级对象，读档后旧实例被替换，
        /// 存在实例上的计数会在最需要它的时刻丢失。
        /// </summary>
        private static int _loadGeneration;

        /// <summary>当前加载代次。调用方在发起加载的同一主线程帧里先取基线，之后代次前进即代表一局就绪。</summary>
        internal static int LoadGeneration => _loadGeneration;

        /// <summary>主线程调用：一局游戏（新开局或读档）已就绪。由 GameComponent 的两个回调驱动。</summary>
        internal static void NotifyGameReady() => _loadGeneration++;

        /// <summary>
        /// 等待加载结束，返回五种结局之一。load 由调用方在主线程发起：generationAtStart 是发起前的代次基线，
        /// loadAccepted 是发起后同步读到的长事件入队信号（false 表示游戏当场拒绝，例如版本或 mod 检查不过）。
        /// </summary>
        internal static async Task<GameLoadOutcome> WaitUntilLoadedAsync(int generationAtStart, bool loadAccepted)
        {
            if (!loadAccepted)
                return await AwaitRefusedAsync();
            return await AwaitCompletionAsync(generationAtStart);
        }

        /// <summary>把失败的结局转成给调用方看的说明文字。成功的结局没有说明文字，传进来是调用方的错误。</summary>
        internal static string DescribeFailure(GameLoadOutcome outcome) => outcome.Kind switch
        {
            GameLoadOutcomeKind.BlockedByDialog =>
                "存档记录的 mod 列表与当前启用的 mod 不一致，游戏弹出了「mod 不匹配」确认框，加载停在了它上面，存档尚未读取。"
                + "可用 ui_snapshot 查看该对话框、用 ui_click 选择继续加载或取消。",
            GameLoadOutcomeKind.NeverStarted =>
                "游戏没有接受这次加载请求（长事件未入队），存档没有被读取。可用 ui_snapshot 查看当前界面是否有提示。",
            GameLoadOutcomeKind.Failed =>
                "加载流程已启动但中途失败，游戏回到了主菜单，存档没有被读取。具体原因见游戏日志（Player.log），可用 ui_snapshot 查看当前界面。",
            GameLoadOutcomeKind.TimedOut =>
                $"游戏加载超过 {LoadTimeoutSeconds} 秒仍未完成，请用 get_game_context 检查当前状态。",
            _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome.Kind, "成功的结局没有说明文字"),
        };

        /// <summary>发起即被拒：短暂轮询确认是否弹出了拦截对话框，没有则按未接受处理。</summary>
        private static async Task<GameLoadOutcome> AwaitRefusedAsync()
        {
            var deadline = DateTime.UtcNow.AddSeconds(RefusedCheckSeconds);
            while (DateTime.UtcNow < deadline)
            {
                var dialogOpen = await QueryAsync(static () => Find.WindowStack.IsOpen(typeof(Dialog_ModMismatch)));
                if (dialogOpen)
                    return GameLoadOutcome.BlockedByDialog();
                await Task.Delay(PollIntervalMs);
            }
            return GameLoadOutcome.NeverStarted();
        }

        /// <summary>已入队：等代次前进（成功），或宽限期后仍停回主菜单（中途失败），或整体超时。</summary>
        private static async Task<GameLoadOutcome> AwaitCompletionAsync(int generationAtStart)
        {
            var startedAt = DateTime.UtcNow;
            var finishDeadline = startedAt.AddSeconds(LoadTimeoutSeconds);
            var failGraceDeadline = startedAt.AddSeconds(FailGraceSeconds);

            while (DateTime.UtcNow < finishDeadline)
            {
                var state = await QueryStateAsync();
                if (state.Generation > generationAtStart && state.Summary.HasValue)
                    return GameLoadOutcome.Finished(state.Summary.Value);
                // 读档入口在 mod 列表不匹配时创建 Dialog_ModMismatch 并放弃发起加载；它只在加载尚未开始时出现，
                // 所以「它存在」就等价于「加载被拦下」。别的对话框（Dialog_MessageBox 等）在正常加载中也可能出现，不能当作拦截信号。
                if (state.IsModMismatchDialogOpen)
                    return GameLoadOutcome.BlockedByDialog();
                // 宽限期过后，如果轮询恢复且游戏停在主菜单（没有 Game 对象、也没有进行中的长事件），
                // 说明已入队的加载已经结束却没有走到就绪回调——只有中途失败这一条路能到达这个状态。
                // 长事件进行期间轮询本身会被阻塞，不会在这里误判仍在加载的情形。
                if (DateTime.UtcNow >= failGraceDeadline && !state.InProgress && !state.HasGame)
                    return GameLoadOutcome.Failed();
                await Task.Delay(PollIntervalMs);
            }
            return GameLoadOutcome.TimedOut();
        }

        private readonly record struct LoadState(GameLoadSummary? Summary, int Generation, bool InProgress, bool HasGame, bool IsModMismatchDialogOpen);

        /// <summary>
        /// 在主线程读取一次状态。Summary 只做展示摘要，不参与完成判定：
        /// 殖民者可能全在商队或全死亡，用它判定完成会把成功的加载误报成超时。
        /// </summary>
        private static async Task<LoadState> QueryStateAsync()
        {
            return await QueryAsync(() =>
            {
                var map = Find.CurrentMap;
                var colonists = PawnsFinder.AllMaps_FreeColonistsSpawned;
                GameLoadSummary? summary = map != null
                    ? new GameLoadSummary(colonists?.Count ?? 0, map.Size.x, map.Size.z)
                    : null;

                var inProgress = LongEventHandler.AnyEventNowOrWaiting
                    || Current.ProgramState == ProgramState.MapInitializing;

                return new LoadState(
                    summary,
                    _loadGeneration,
                    inProgress,
                    Current.Game != null,
                    Find.WindowStack.IsOpen(typeof(Dialog_ModMismatch)));
            });
        }

        private static async Task<T> QueryAsync<T>(Func<T> query)
        {
            return await McpCommandQueue.DispatchAsync(query);
        }
    }
}

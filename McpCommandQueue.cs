using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Verse;

namespace RimWorldMCP
{
    public class McpCommand
    {
        public Func<object?> Action { get; set; } = null!;
        // RunContinuationsAsynchronously：主线程在 ProcessPending 里结算时，调用方 await 之后的代码
        // 若无此选项会顺着调用栈内联回游戏主线程执行（截图工具曾因此把文件搬移和图像编码跑在主线程上，
        // 每次截图卡一帧）；设了之后续体回到线程池。全仓库 await 之后没有直接读写游戏对象的调用点
        // （排查见共享笔记 dispatch-continuation-audit-20261129.md），加选项不会引入跨线程访问。
        public TaskCompletionSource<object?> Completion { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public DateTime EnqueuedAt { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// 调用方超时后由 DispatchAsync 置位：命令已按超时报告，消费者必须跳过执行。
        /// 不置位的话，命令会留在队列里，等之后有消费者时迟到执行——对重启这类命令就是迟到生效的意外副作用。
        /// 边界：只能阻止「排队中的迟到执行」。主线程已取出并正在执行的命令无法取消，
        /// 调用方收到超时之后副作用仍会发生，advance_tick 这类长耗时命令是现实场景。
        /// </summary>
        public volatile bool Cancelled;

        /// <summary>
        /// 入队时是否处于「允许主菜单调度」的作用域。入队时的场景检查挡不住场景切换：
        /// 游玩期间入队的普通工具命令，可能在切回主菜单后才被主菜单消费者取出，那时命令的执行环境已不在。
        /// 主菜单消费者只执行放行标记为真的命令，其余命令当场以异常结算，不让它们读到空对象。
        /// </summary>
        public bool AllowedInMainMenu;
    }

    /// <summary>主线程命令队列当前无人消费（游戏停在主菜单）时抛出，调用方应当立即失败而不是等到超时。</summary>
    public class MainThreadUnavailableException : InvalidOperationException
    {
        public MainThreadUnavailableException(string message) : base(message) { }
    }

    public static class McpCommandQueue
    {
        private static readonly ConcurrentQueue<McpCommand> _queue = new();
        private const int MaxCommandsPerFrame = 5;

        /// <summary>工具依赖已加载的存档、而游戏停在主菜单时返回给调用方的说明。注册表的预检与队列的检查共用这一句。</summary>
        public const string GameNotStartedMessage = "游戏未启动（当前在主菜单）。请先开始新游戏，或用 load_game 加载存档。";

        /// <summary>
        /// 当前异步调用链是否允许在主菜单下调度。随 await 流动，只对同一次工具调用可见，并发请求之间互不影响。
        /// 由 ToolRegistry 在执行标了 IAvailableInMainMenu 的工具前打开。
        /// </summary>
        private static readonly AsyncLocal<bool> _mainMenuDispatchAllowed = new();

        /// <summary>打开「主菜单下也允许调度」的作用域，返回值用于恢复原状，配合 using 使用。</summary>
        public static IDisposable AllowDispatchInMainMenu()
        {
            var scope = new RestoreFlag(_mainMenuDispatchAllowed);
            _mainMenuDispatchAllowed.Value = true;
            return scope;
        }

        /// <summary>作用域结束时把标记恢复为打开之前的值。必须在标记被置为 true 之前读取原值。</summary>
        private sealed class RestoreFlag : IDisposable
        {
            private readonly AsyncLocal<bool> _flag;
            private readonly bool _previous;

            public RestoreFlag(AsyncLocal<bool> flag)
            {
                _flag = flag;
                _previous = flag.Value;
            }

            public void Dispose() => _flag.Value = _previous;
        }

        public static void Enqueue(McpCommand command)
        {
            _queue.Enqueue(command);
        }

        /// <summary>
        /// 主线程每帧调用。每帧最多处理 MaxCommandsPerFrame 个命令，防止卡帧。
        /// mainMenuConsumer 为真时（主菜单下的消费者），只执行入队时放行过的命令；其余命令入队时依据的场景
        /// 已经不在了，立即以异常结算，避免它们在主菜单环境里读到空对象、也避免留到下一次游玩迟到执行。
        /// </summary>
        public static void ProcessPending(bool mainMenuConsumer = false)
        {
            for (int executed = 0; executed < MaxCommandsPerFrame;)
            {
                if (!_queue.TryDequeue(out var command))
                    break;
                // 已取消的命令只做出队丢弃，不计入当帧配额：长队列超时恢复后可能积了一串取消命令，
                // 不能让它们挤占真实命令的执行名额
                if (command.Cancelled)
                    continue;
                if (mainMenuConsumer && !command.AllowedInMainMenu)
                {
                    command.Completion.TrySetException(new MainThreadUnavailableException(
                        "命令入队后游戏已回到主菜单，该命令未执行；请重新发起调用。"));
                    continue;
                }
                executed++;
                var waitMs = (DateTime.UtcNow - command.EnqueuedAt).TotalMilliseconds;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    var result = command.Action();
                    sw.Stop();
                    command.Completion.TrySetResult(result);
                    if (sw.Elapsed.TotalMilliseconds > 100 || waitMs > 500)
                        McpLog.Debug($"[McpCommandQueue] 命令执行: 排队等待 {waitMs:F0}ms, 主线程执行 {sw.Elapsed.TotalMilliseconds:F0}ms");
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    McpLog.Warn($"[McpCommandQueue] 命令执行异常: 排队等待 {waitMs:F0}ms, 执行 {sw.Elapsed.TotalMilliseconds:F0}ms, {ex.GetType().Name}: {ex.Message}");
                    command.Completion.TrySetException(ex);
                }
            }

            if (_queue.Count > 0)
                McpLog.Debug($"[McpCommandQueue] ProcessPending 本轮结束, 仍积压 {_queue.Count} 个命令");
        }

        public static int PendingCount => _queue.Count;

        private static readonly ConcurrentQueue<Action> _deferredCleanup = new();

        /// <summary>调度一个延迟到下一帧执行的操作（用于需要 Unity 帧末完成后再执行的清理）</summary>
        public static void ScheduleDeferred(Action action)
        {
            _deferredCleanup.Enqueue(action);
        }

        /// <summary>主线程每帧调用，在 ProcessPending 和 ProcessPendingUploads 之后执行延迟清理</summary>
        public static void ProcessDeferredCleanup()
        {
            while (_deferredCleanup.TryDequeue(out var action))
            {
                try { action(); }
                catch (Exception ex) { McpLog.Warn($"延迟清理操作异常: {ex.Message}"); }
            }
        }

        /// <summary>调度同步操作到主线程执行，等待结果（超时 5 分钟，适应 advance_tick 等长耗时 Tool）。
        /// 游戏停在主菜单、且当前调用链未声明可在主菜单执行时抛出 MainThreadUnavailableException。</summary>
        public static async Task<T> DispatchAsync<T>(Func<T> action, int timeoutMs = 300000)
        {
            // 游玩场景下队列由 GameComponent_McpServer.GameComponentUpdate 消费；其余场景由 Hook_MainMenuDispatch
            // 在每帧界面更新时消费。没有声明可在主菜单执行的工具在主菜单下派发，即使有人消费也没有存档可读，
            // 与其让它读到空对象，不如入队前直接失败。
            if (!(Current.Root is Root_Play) && !_mainMenuDispatchAllowed.Value)
                throw new MainThreadUnavailableException(GameNotStartedMessage);

            var preCount = _queue.Count;
            if (preCount > 0)
                McpLog.Debug($"[McpCommandQueue] DispatchAsync 入队前积压 {preCount} 个命令");
            var command = new McpCommand
            {
                Action = () => action(),
                AllowedInMainMenu = _mainMenuDispatchAllowed.Value
            };
            _queue.Enqueue(command);

            var timeout = Task.Delay(timeoutMs);
            var completed = await Task.WhenAny(command.Completion.Task, timeout);
            if (completed == timeout)
            {
                command.Cancelled = true;
                throw new TimeoutException($"主线程命令执行超时 (积压 {_queue.Count})");
            }

            // 用 await 而不是 .Result：命令抛出的原始异常经 await 原样上抛，包一层 AggregateException 会
            // 把真实异常的类型与堆栈埋在 InnerException 里，注册表的日志与客户端都看不到
            return (T)await command.Completion.Task;
        }
    }
}

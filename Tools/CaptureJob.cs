using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using UnityEngine;
using Verse;
using RimWorld;
using RimWorldMCP.MapRendering;
using RectangleF = System.Drawing.RectangleF;

namespace RimWorldMCP.Tools
{
    /// <summary>
    /// 一次截图的流程：主线程上跑取景与截帧的状态机，后台线程驱动它并在收尾后组装结果。
    /// 取景按轮推进，一轮是一次主线程回调：按范围取景时，每轮采样视野并修正缩放值；截当前视野时，每轮检查相机是否已经静止。
    /// 游戏在设置镜头参数时立即把它作用到相机上，所以一轮里设置的值下一轮马上能采样到，两轮不必隔开一帧。
    /// 取景之前先等镜头的震动停下来。截帧前相机保持静止，网格线按截帧前最后一次采样的视野换算。
    /// </summary>
    internal sealed class CaptureJob
    {
        /// <summary>主线程单次回调的超时时间。取景与截帧的每轮回调都只占极短时间，等不到说明主线程已经卡住</summary>
        private const int MainThreadTimeoutMs = 30000;
        /// <summary>按范围取景时逼近缩放值所允许的最大轮数，一轮是一次主线程回调。通常三四轮即可到位</summary>
        private const int MaxZoomSolveRounds = 60;
        /// <summary>
        /// 截当前视野时等待相机静止的时间上限（秒，真实时间）。
        /// 游戏自己的镜头平移动画最长 0.25 秒，这里留出 8 倍余量，用来覆盖低帧率和首尾相接的多段平移。
        /// </summary>
        private const double CameraSettleTimeoutSec = 2.0;
        /// <summary>
        /// 等待镜头震动结束的时间上限（秒，真实时间）。震动幅度每秒衰减 0.5 格，设置里的强度最高是 2，这时幅度上限是 0.4 格，
        /// 衰减到零最多 0.8 秒，一次震动等得到；带持续刻数的震动和接连不断的震动等不到头，这两种到时间就截，并在结果里说明
        /// </summary>
        private const double ShakeWaitTimeoutSec = 1.0;
        /// <summary>可见范围与取景目标的相对误差在该值以内即视为取景到位</summary>
        private const float FramingTolerance = 0.02f;
        /// <summary>取景时换一个缩放值再采样，用它量出缩放值与可见范围的关系</summary>
        private const float ProbeSizeStep = 4f;
        /// <summary>两个缩放值的差小于该值时，视为同一个采样点</summary>
        private const float SizeEpsilon = 1e-3f;
        /// <summary>相机位置与取景中心的差（格）小于该值时，视为相机仍在取景位置</summary>
        private const float CameraPositionEpsilon = 0.01f;
        /// <summary>可见半高随缩放值的变化率小于该值时，视为量不出二者的关系</summary>
        private const float MinZoomSlope = 1e-4f;

        /// <summary>流程已被放弃时，主线程回调的返回值。此时等待方早已超时离开，没有人会读它</summary>
        private static readonly ToolResult AbandonedResult = ToolResult.Error("截图流程已放弃。");

        /// <summary>
        /// 当前占着相机并暂停了自动跟踪的流程。同一时刻最多一个。
        /// 被放弃的流程要等收尾执行之后才让出，下一个流程开始时会先替它收尾
        /// </summary>
        private static CaptureJob? _cameraOwner;

        private readonly ScreenshotRequest _request;
        private readonly List<string> _notes = new List<string>();

        private Vector3 _oldRootPos;
        private float _oldRootSize;
        private float _centerX, _centerZ;
        private float _targetHalfHeight;
        private float _referenceSize = float.NaN, _referenceHalfHeight;
        private float _setSize = float.NaN;
        private int _mapWidth, _mapHeight;
        private int _zoomSolveRounds;
        /// <summary>开始等待相机静止的时刻（真实时间，秒）。每个 CaptureJob 只服务一次截图，NaN 表示还没开始等</summary>
        private double _settleStartRealtime = double.NaN;
        /// <summary>开始等待镜头震动结束的时刻（真实时间，秒）。NaN 表示还没开始等</summary>
        private double _shakeWaitStartRealtime = double.NaN;
        /// <summary>等镜头震动已经等满了上限。之后的各轮不再等，免得同一次截图反复等</summary>
        private bool _shakeWaitTimedOut;
        private bool _cameraMoved, _gridSuppressed;
        private ViewMapping _mapping;
        /// <summary>开始截图时所在的地图。收尾时它可能已经换了，镜头只复原到原来的地图上</summary>
        private Map? _map;
        /// <summary>截帧那一刻的视野，截帧前在主线程上记下；后台线程只凭它生成结果</summary>
        private CapturedView _view = null!;
        private string _gameShotPath = "", _targetPath = "";
        /// <summary>游戏自己的截图目录。流程失败后在那里清理迟到的截帧；路径在主线程上记下，后台线程不再去读游戏的状态</summary>
        private string _gameShotFolder = "";
        /// <summary>请求截帧那一刻引擎窗口是否在呈现画面，读不到时为 null。它和下面一项只在等不到截图文件时用来解释原因</summary>
        private bool? _windowPresents;
        /// <summary>请求引擎重绘失败的原因，请求到了为 null</summary>
        private string? _redrawFailure;

        private bool CaptureRequested { get; set; }
        private bool Released { get; set; }
        /// <summary>
        /// 流程被放弃后置位，主线程回调开头检查：已放弃的流程不再碰相机和自动跟踪。
        /// 命令队列会把调度超时的命令标记为已取消并跳过执行，所以这道检查通常走不到，
        /// 只在命令刚好已经出队、正要执行时才用得上。留着它，是因为镜头和自动跟踪是否正确不该寄托在队列的内部实现上。
        /// </summary>
        private volatile bool _abandoned;

        public CaptureJob(ScreenshotRequest request)
        {
            _request = request;
        }

        /// <summary>后台线程：驱动主线程状态机走完取景与截帧，再生成结果</summary>
        public async Task<ToolResult> RunAsync()
        {
            try
            {
                var begin = await McpCommandQueue.DispatchAsync(Begin, MainThreadTimeoutMs).ConfigureAwait(false);
                if (begin.IsError) return begin;

                // 逐轮推进直到请求截帧。何时停止推进由 CaptureJob 自己保证：按范围取景有轮数上限，截当前视野有真实时间上限。
                while (!CaptureRequested)
                {
                    var step = await McpCommandQueue.DispatchAsync(Advance, MainThreadTimeoutMs).ConfigureAwait(false);
                    if (step.IsError) return step;
                }
                return await WaitForFileAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not MainThreadUnavailableException)
            {
                // 停在主菜单是可预期的状态，那一种异常原样交给注册表，由它按统一的写法告知调用方
                McpLog.Error($"[take_screenshot] 截图流程中断: {ex}");
                return Fail($"截图失败: {ex.Message}");
            }
            finally
            {
                Abandon();
            }
        }

        /// <summary>主线程第一轮：校验范围、暂停自动跟踪，算出取景目标</summary>
        public ToolResult Begin()
        {
            if (_abandoned) return AbandonedResult;
            try
            {
                var map = Find.CurrentMap;
                if (map == null) return ToolResult.Error("没有当前地图，请先加载游戏存档。");
                // 上一个流程被放弃后，它的收尾登记在延迟清理队列里，可能排到本流程开始之后才执行。
                // 先替它收尾：本流程记下的「截图前的镜头」必须是它复原之后的镜头
                if (_cameraOwner is { } previous)
                {
                    string? leftover = previous.Release();
                    if (leftover != null) _notes.Add($"上一个截图的{leftover}");
                }
                _map = map;
                _mapWidth = map.Size.x;
                _mapHeight = map.Size.z;
                _gameShotFolder = Path.GetFullPath(GenFilePaths.ScreenshotFolderPath);

                // 记的是逻辑位置：相机变换上的位置带着画面震动偏移，拿它复原会把偏移也复原进去
                _oldRootPos = CameraDriverInternals.RootPos;
                _oldRootSize = Find.CameraDriver.RootSize;
                _centerX = _oldRootPos.x;
                _centerZ = _oldRootPos.z;
                _cameraOwner = this;
                CameraHelper.CameraHold = true;

                if (_request.Range is not { } range) return ToolResult.Success(string.Empty);

                if (range.MinX < 0 || range.MaxX >= _mapWidth)
                    return ToolResult.Error($"X 范围 ({range.MinX}~{range.MaxX}) 超出地图边界");
                if (range.MinZ.HasValue && (range.MinZ.Value < 0 || range.MaxZ!.Value >= _mapHeight))
                    return ToolResult.Error($"Z 范围 ({range.MinZ}~{range.MaxZ}) 超出地图边界");

                // 游戏会把相机中心限制在距地图边缘 2 格以内，这里先按同样的范围取整，免得设置后被改掉
                _centerX = Mathf.Clamp(range.CenterX, 2f, _mapWidth - 2f);
                _centerZ = Mathf.Clamp(range.CenterZ ?? _oldRootPos.z, 2f, _mapHeight - 2f);
                float aspect = (float)UI.screenWidth / (float)UI.screenHeight;
                _targetHalfHeight = Mathf.Max(range.FramedHeight / 2f, range.FramedWidth / (2f * aspect));
                return ToolResult.Success(string.Empty);
            }
            catch (Exception ex)
            {
                McpLog.Error($"[take_screenshot] 准备截图失败: {ex}");
                return ToolResult.Error($"截图失败: {ex.Message}");
            }
        }

        /// <summary>主线程逐轮推进：取景到位（或等不到相机静止）后请求截帧</summary>
        public ToolResult Advance()
        {
            if (_abandoned) return AbandonedResult;
            try
            {
                var driver = Find.CameraDriver;
                if (!PrepareCapture(driver)) return ToolResult.Success(string.Empty);

                if (_notes.Count > 0)
                    McpLog.Warn($"[take_screenshot] {string.Join("；", _notes)}");
                CollectOverlayContext();
                RequestCapture();
                return ToolResult.Success(string.Empty);
            }
            catch (Exception ex)
            {
                McpLog.Error($"[take_screenshot] 取景失败: {ex}");
                return ToolResult.Error($"截图失败: {ex.Message}");
            }
        }

        /// <summary>主线程：判断这一轮能否截帧。返回 false 表示下一轮再来</summary>
        private bool PrepareCapture(CameraDriver driver)
        {
            if (!WaitForShakeToEnd(IsShaking(driver), Time.realtimeSinceStartupAsDouble))
                return false;

            if (_request.Range == null)
                return PrepareCurrentView(driver);

            // 按范围取景要主动让相机停下。读不到相机运动状态时取景没有保障，宁可失败也不给出错位的画面
            if (!CameraDriverInternals.StopCameraMotion(driver, out var failure))
                throw new InvalidOperationException($"无法让相机停下来，截图已取消：{failure}");

            var mapping = ViewMapping.Sample(_centerX, _centerZ);
            if (++_zoomSolveRounds > MaxZoomSolveRounds)
            {
                _notes.Add("取景未能在限定帧数内完成，画面可能与请求范围有偏差");
                _mapping = mapping;
                return true;
            }

            float size = driver.RootSize, halfHeight = mapping.HalfHeightCells;
            if (Math.Abs(halfHeight / _targetHalfHeight - 1f) <= FramingTolerance && IsCameraOurs(driver))
            {
                _mapping = mapping;
                return true;
            }

            var sizeRange = driver.config.sizeRange;
            if (float.IsNaN(_referenceSize) || Math.Abs(size - _referenceSize) < SizeEpsilon)
            {
                // 手里只有一个采样点，换一个缩放值，下一轮再采第二个
                _referenceSize = size;
                _referenceHalfHeight = halfHeight;
                SetCamera(driver, size + ProbeSizeStep <= sizeRange.max ? size + ProbeSizeStep : size - ProbeSizeStep);
                return false;
            }

            // 缩放值与可见范围的关系由引擎决定，用两个采样点的割线逼近取景目标
            float slope = (halfHeight - _referenceHalfHeight) / (size - _referenceSize);
            _referenceSize = size;
            _referenceHalfHeight = halfHeight;
            float solved = slope > MinZoomSlope
                ? Mathf.Clamp(size + (_targetHalfHeight - halfHeight) / slope, sizeRange.min, sizeRange.max)
                : size;
            if (Math.Abs(solved - size) >= SizeEpsilon)
            {
                SetCamera(driver, solved);
                return false;
            }

            // 缩放值已到上下限，仍然够不着取景目标
            if (!IsCameraOurs(driver))
            {
                SetCamera(driver, size);
                return false;
            }
            if (halfHeight < _targetHalfHeight)
                _notes.Add("相机缩放已到上下限，画面没有完整覆盖请求范围");
            _mapping = mapping;
            return true;
        }

        /// <summary>主线程：截当前视野时不主动移动镜头，等平移动画自然走完、镜头静止下来再截</summary>
        private bool PrepareCurrentView(CameraDriver driver)
        {
            if (!CameraDriverInternals.IsCameraStill(driver, out var still, out var failure))
            {
                SuppressGrid($"读不到相机运动状态，截帧时相机可能仍在移动（{failure}）");
            }
            else if (!still)
            {
                // 等的是一段真实时间，不数帧：帧率越高，同样帧数对应的时间越短，数帧会在高帧率下等不到平移结束
                if (double.IsNaN(_settleStartRealtime))
                    _settleStartRealtime = Time.realtimeSinceStartupAsDouble;
                if (Time.realtimeSinceStartupAsDouble - _settleStartRealtime < CameraSettleTimeoutSec)
                    return false;
                SuppressGrid("等待相机静止超时，截帧时相机可能仍在移动");
            }

            _mapping = ViewMapping.Sample(_centerX, _centerZ);
            return true;
        }

        /// <summary>
        /// 主线程：镜头震动期间画面带着拖影，网格线与格子边界的偏差会增大，先等震动停下来再取景。
        /// 等的是一段真实时间，到时间还在震就不再等，由结果文本说明。返回 false 表示下一轮再来
        /// </summary>
        private bool WaitForShakeToEnd(bool shaking, double nowRealtime)
        {
            if (_shakeWaitTimedOut || !shaking) return true;
            if (double.IsNaN(_shakeWaitStartRealtime))
                _shakeWaitStartRealtime = nowRealtime;
            if (nowRealtime - _shakeWaitStartRealtime < ShakeWaitTimeoutSec) return false;
            _shakeWaitTimedOut = true;
            _notes.Add("等待镜头震动结束超时，截帧时镜头仍在震动，画面有拖影，网格线与格子边界的偏差可达到 0.3 格");
            return true;
        }

        /// <summary>主线程：画面此刻是否带着镜头震动偏移</summary>
        private static bool IsShaking(CameraDriver driver)
        {
            return ShakeOffsetApplies(Current.ProgramState == ProgramState.Playing, Find.TickManager.Paused,
                       WorldComponent_GravshipController.CutsceneInProgress)
                   && driver.shaker.CurShakeMag > 0f;
        }

        /// <summary>
        /// 镜头震动偏移在什么情况下作用于画面，条件与 CameraShaker.ShakeOffset 相同：
        /// 只在游玩中才有偏移；暂停时偏移恒为零，引力飞船的过场期间例外，那期间即使暂停也照样震动
        /// </summary>
        private static bool ShakeOffsetApplies(bool playing, bool paused, bool cutsceneInProgress)
        {
            return playing && !(paused && !cutsceneInProgress);
        }

        /// <summary>截帧时相机停不下来，网格线就不可信：不画网格，并在结果里说明原因</summary>
        private void SuppressGrid(string reason)
        {
            if (!_request.Grid) return;
            _gridSuppressed = true;
            _notes.Add($"{reason}，未叠加坐标网格");
        }

        /// <summary>相机是否还停在上一次设置的位置。平移动画的收尾会把相机改回它自己的终点</summary>
        private bool IsCameraOurs(CameraDriver driver)
        {
            if (float.IsNaN(_setSize) || Math.Abs(driver.RootSize - _setSize) >= SizeEpsilon) return false;
            // 与逻辑位置比较：画面震动期间相机变换上的位置一直在变，拿它比较会误判成相机不在取景位置
            var position = CameraDriverInternals.RootPos;
            return Math.Abs(position.x - _centerX) < CameraPositionEpsilon
                && Math.Abs(position.z - _centerZ) < CameraPositionEpsilon;
        }

        private void SetCamera(CameraDriver driver, float size)
        {
            _setSize = size;
            driver.SetRootPosAndSize(new Vector3(_centerX, _oldRootPos.y, _centerZ), size);
            _cameraMoved = true;
        }

        private static readonly FieldInfo? SuppressScreenshotMessageField =
            AccessTools.Field(typeof(ScreenshotTaker), "suppressMessage");

        private void RequestCapture()
        {
            string localFile = ScreenshotFiles.CreateShotFileName(_request.FileName);
            _gameShotPath = Path.Combine(_gameShotFolder, localFile + ".png");
            _targetPath = Path.Combine(ScreenshotFiles.ScreenshotDir, localFile + ".png");
            ScreenshotTaker.TakeNonSteamShot(localFile);
            // 抑制原版下一帧弹出的「屏幕截图已保存至...」提示，避免污染画面与事件积压队列
            try { SuppressScreenshotMessageField?.SetValue(null, true); } catch { }
            CaptureRequested = true;
            // 截帧要等引擎渲染下一帧才完成，而引擎在窗口不呈现画面时不渲染（显示器关闭、会话被锁定、窗口最小化）。
            // 代玩的时候用户常常不在电脑前，所以每次都请求一次重绘，让这一帧照常渲染。
            // 窗口此刻是否呈现画面、重绘有没有请求到，都是引擎一侧的事实，只在主线程上读得到，记下来供等不到文件时解释原因
            _redrawFailure = EngineWindow.TryRequestRedraw(out var failure) ? null : failure;
            _windowPresents = EngineWindow.TryGetPresenting(out var presenting, out _) ? presenting : null;
        }

        /// <summary>
        /// 主线程：记下截帧那一刻的视野。分块大小来自 Mod 设置，窗口位置来自窗口栈（换算成归一化坐标），
        /// 后续画网格与写结果文本都在线程池上进行，不去读游戏对象和 Mod 设置。
        /// </summary>
        private void CollectOverlayContext()
        {
            var settings = RimWorldMCPMod.Instance?.Settings;
            if (settings == null)
                throw new InvalidOperationException("读不到 Mod 设置，无法确定分块大小");
            int chunkWidth = Math.Max(1, settings.ChunkWidth);
            int chunkHeight = Math.Max(1, settings.ChunkHeight);

            var windowRects = new List<RectangleF>();
            float screenWidth = UI.screenWidth, screenHeight = UI.screenHeight;
            foreach (var window in Find.WindowStack.Windows)
            {
                var rect = window.windowRect;
                if (rect.width <= 0f || rect.height <= 0f) continue;
                windowRects.Add(new RectangleF(rect.x / screenWidth, rect.y / screenHeight,
                    rect.width / screenWidth, rect.height / screenHeight));
            }
            _view = new CapturedView(_mapping, (_mapWidth, _mapHeight), (chunkWidth, chunkHeight), windowRects);
        }

        /// <summary>
        /// 主线程：镜头复原，并恢复被截图暂停的自动跟踪。同一个流程只收尾一次：
        /// 调度的那一次、兜底登记的那一次、下一个流程开始时代为调用的那一次，可能排上了不止一个，后执行的直接返回。
        /// 返回复原失败的原因，成功时为 null，调用方把它写进结果。
        /// </summary>
        public string? Release()
        {
            if (Released) return null;
            try
            {
                // 流程被拖得很久时地图可能已经换了，例如主线程卡住期间读了别的存档。这时不能把新地图的镜头挪到旧坐标去，只解除占用
                if (!_cameraMoved || !ReferenceEquals(Find.CurrentMap, _map)) return null;

                var driver = Find.CameraDriver;
                // 被放弃的流程，它的收尾会晚于别的操作：主线程恢复后的那一帧里，排在它前面的命令可能已经移动过镜头。
                // 镜头还停在本流程的取景位置才复原，免得把之后的移动盖掉
                if (!_abandoned || IsCameraOurs(driver))
                    driver.SetRootPosAndSize(_oldRootPos, _oldRootSize);
                return null;
            }
            catch (Exception ex)
            {
                McpLog.Error($"[take_screenshot] 复原镜头失败: {ex}");
                return $"镜头未能复原到截图前的位置（{ex.Message}）";
            }
            finally
            {
                Released = true;
                // 只有自己还占着相机时才解除暂停。被放弃的流程，它的收尾可能晚于下一个流程的开始，不能替别人解除
                if (ReferenceEquals(_cameraOwner, this))
                {
                    _cameraOwner = null;
                    CameraHelper.CameraHold = false;
                }
            }
        }

        /// <summary>
        /// 截图流程在任何一步中断后的兜底。相机与自动跟踪的恢复都交回主线程执行，这里只负责登记。
        /// 镜头复原的那次调度如果超时，命令会被队列取消、不再执行；登记在延迟清理队列里的这一次
        /// 不受取消影响，主线程处理的下一帧就会补上。
        /// </summary>
        public void Abandon()
        {
            if (Released) return;
            // 先置标记再登记收尾：万一还有命令没有执行，它们看到标记就什么也不做
            _abandoned = true;
            McpCommandQueue.ScheduleDeferred(() => Release());
        }

        /// <summary>
        /// 后台线程：流程以失败结束。游戏截图目录里的那一份当场删一次，过一会儿后台再清理一次：
        /// 截帧命令如果恰好在流程放弃的那一刻才在主线程上执行，文件要到那一帧结束才写出来，当场删不到。
        /// 没删掉的原因拼进报错
        /// </summary>
        private ToolResult Fail(string message)
        {
            string? leftover = CaptureRequested ? ScreenshotFiles.TryDiscard(_gameShotPath) : null;
            ScreenshotFiles.DeleteLeftoversLater(_gameShotFolder);
            return ToolResult.Error(message + (leftover == null ? "" : $"（{leftover}）"));
        }

        /// <summary>后台线程：等游戏落盘、复原镜头，再生成结果图像</summary>
        private async Task<ToolResult> WaitForFileAsync()
        {
            try
            {
                if (!await ScreenshotFiles.WaitForFile(_gameShotPath).ConfigureAwait(false))
                    return Fail(WaitTimeoutMessage());

                // 图片已经落盘，复原镜头失败不该让这一次截图失败：原因写进注意，照常返回图像。
                // 调度超时时这条命令会被队列取消、不再执行，镜头与自动跟踪的恢复由 RunAsync 末尾 Abandon 登记的延迟收尾补上
                try
                {
                    string? restoreFailure = await McpCommandQueue.DispatchAsync(Release, MainThreadTimeoutMs).ConfigureAwait(false);
                    if (restoreFailure != null)
                        _notes.Add(restoreFailure);
                }
                catch (Exception ex)
                {
                    McpLog.Warn($"[take_screenshot] 复原镜头的调度没有返回，改由延迟收尾复原: {ex}");
                    _notes.Add("镜头未能复原到截图前的位置（复原的调度没有返回，已改由后台收尾在稍后复原）");
                }

                // 搬移与图像处理明确放到线程池，不占主线程的帧。
                // 主线程上那次调度的完成回调是否会内联到这里，取决于命令队列的实现，这里不依赖它
                return await Task.Run(ProcessResult).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                McpLog.Error($"[take_screenshot] 搬移截图文件或复原镜头失败: {ex}");
                return Fail($"截图处理失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 后台线程：等不到截图文件时的报错。引擎那一侧有明确的问题就把它写出来：
        /// 只说超时的话，调用方无从判断该去开显示器、该接着等，还是该重试
        /// </summary>
        private string WaitTimeoutMessage()
        {
            var message = $"等待游戏生成截图文件超时（{ScreenshotFiles.FileWaitTimeoutSec} 秒）。";
            if (_windowPresents == false)
            {
                message += _redrawFailure == null
                    ? "游戏窗口当前不渲染画面（显示器关闭、会话被锁定或窗口最小化），请求重绘后仍然没有生成截图。"
                    : $"游戏窗口当前不渲染画面（显示器关闭、会话被锁定或窗口最小化），并且无法请求重绘（{_redrawFailure}）。";
            }
            else if (_redrawFailure != null)
            {
                message += $"没能请求引擎渲染下一帧（{_redrawFailure}）。";
                // 读不到窗口的呈现状态时，窗口如果不显示画面，截帧就完不成，而这里无从确认
                if (!_windowPresents.HasValue)
                    message += "游戏窗口如果当前不显示画面（显示器关闭、会话被锁定或窗口最小化），就生成不了截图。";
            }
            return message;
        }

        /// <summary>线程池：把游戏写出的截图搬进临时目录，再加工成工具结果</summary>
        private ToolResult ProcessResult()
        {
            ScreenshotFiles.MoveIntoPlace(_gameShotPath, _targetPath);
            var result = ScreenshotResult.Build(_targetPath, _view, _request.Grid && !_gridSuppressed, _notes);
            // 顺带清理游戏截图目录：之前失败的截图如果迟到现在才写出来，文件还留在那里
            ScreenshotFiles.DeleteLeftovers(_gameShotFolder);
            return result;
        }
    }
}

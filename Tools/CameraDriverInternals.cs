using System;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace RimWorldMCP.Tools
{
    /// <summary>
    /// 经反射访问 CameraDriver 的私有状态：逻辑位置、平移动画与惯性速度。只供主线程调用。
    /// 这些状态没有公开接口；游戏更新后字段若改名，这里会失败并如实报告。
    /// 每个字段只查找一次，查找失败的原因记下来沿用，之后不再重复查找，也不重复记日志——成员找不到在一个进程里不会恢复。
    /// 调用时才出现的异常（例如截图进行中主线程去读了档）不算查找失败：每次调用都记日志，下一次调用照常重试。
    /// 逻辑位置是必需的，读不到就抛出异常；平移与速度是可选的，读不到时调用方可以降级，所以用返回值带出失败原因。
    /// </summary>
    internal static class CameraDriverInternals
    {
        /// <summary>相机速度的平方小于该值时，视为相机已经静止</summary>
        private const float StillVelocityEpsilon = 1e-4f;
        /// <summary>读不到平移与速度字段时写进日志的说明</summary>
        private const string CameraMotionFailureLog = "读不到相机的平移与速度字段，无法让相机停下或判断它是否静止";

        private static AccessTools.FieldRef<CameraDriver, Vector3>? _rootPosRef;
        private static AccessTools.FieldRef<CameraDriver, CameraPanner>? _pannerRef;
        private static AccessTools.FieldRef<CameraDriver, Vector3>? _velocityRef;
        /// <summary>字段第一次查找失败的原因。为 null 表示还没有失败过</summary>
        private static string? _rootPosFailure;
        private static string? _cameraMotionFailure;

        /// <summary>
        /// 相机的逻辑位置。相机变换上的位置等于逻辑位置加上画面震动偏移，
        /// 所以判断相机停在哪里、把镜头复原到哪里，都要用逻辑位置。读不到时抛出异常，异常信息说明是哪个字段找不到
        /// </summary>
        public static Vector3 RootPos
        {
            get
            {
                if (_rootPosRef == null && _rootPosFailure == null)
                {
                    try
                    {
                        _rootPosRef = RequireFieldRef<CameraDriver, Vector3>("rootPos");
                    }
                    catch (Exception ex)
                    {
                        RememberFailure(ref _rootPosFailure, ex, "读不到相机的逻辑位置字段");
                    }
                }
                if (_rootPosRef == null)
                    throw new InvalidOperationException(_rootPosFailure);
                return _rootPosRef(Find.CameraDriver);
            }
        }

        /// <summary>
        /// 主线程：让相机停下来。平移动画进行期间 CameraDriver.Update 每帧用插值覆盖相机位置，
        /// 惯性速度也会让镜头漂移，截帧前必须停掉，否则截帧那一刻的相机与采样不一致。
        /// 动画用游戏自带的 JumpOnNextUpdate 收尾：直接清掉 Moving 会丢掉它的完成回调，引力飞船的起降过场靠这个回调才会继续。
        /// 动画状态与速度都是私有字段，只能经反射访问；游戏更新后字段若改名，这里会失败并如实报告。
        /// </summary>
        public static bool StopCameraMotion(CameraDriver driver, out string? failure)
        {
            if (!TryGetCameraMotionRefs(out failure)) return false;
            try
            {
                _pannerRef!(driver).JumpOnNextUpdate();
                _velocityRef!(driver) = Vector3.zero;
                return true;
            }
            catch (Exception ex)
            {
                failure = Report(ex, "让相机停下来时出错");
                return false;
            }
        }

        /// <summary>主线程：判断相机是否已经静止。读不到运动状态时返回 false，failure 说明原因</summary>
        public static bool IsCameraStill(CameraDriver driver, out bool still, out string? failure)
        {
            still = false;
            if (!TryGetCameraMotionRefs(out failure)) return false;
            try
            {
                still = !_pannerRef!(driver).Moving && _velocityRef!(driver).sqrMagnitude < StillVelocityEpsilon;
                return true;
            }
            catch (Exception ex)
            {
                failure = Report(ex, "读取相机的运动状态时出错");
                return false;
            }
        }

        private static bool TryGetCameraMotionRefs(out string? failure)
        {
            failure = _cameraMotionFailure;
            if (failure != null) return false;
            if (_pannerRef != null && _velocityRef != null) return true;
            try
            {
                _pannerRef = RequireFieldRef<CameraDriver, CameraPanner>("panner");
                _velocityRef = RequireFieldRef<CameraDriver, Vector3>("velocity");
                return true;
            }
            catch (Exception ex)
            {
                failure = RememberFailure(ref _cameraMotionFailure, ex, CameraMotionFailureLog);
                return false;
            }
        }

        /// <summary>取实例字段的快速访问器。字段找不到时抛出带字段名的异常，它会原样进入给调用方的失败原因</summary>
        private static AccessTools.FieldRef<TOwner, TField> RequireFieldRef<TOwner, TField>(string fieldName)
        {
            var field = AccessTools.Field(typeof(TOwner), fieldName);
            if (field == null)
                throw new InvalidOperationException(
                    $"{typeof(TOwner).Name} 里找不到字段 {fieldName}，游戏更新后它可能改了名。");
            return AccessTools.FieldRefAccess<TOwner, TField>(field);
        }

        /// <summary>只在第一次查找失败时记日志，之后沿用同一条失败原因。what 说明读的是什么，拼进日志</summary>
        private static string RememberFailure(ref string? cached, Exception ex, string what)
        {
            if (cached == null)
            {
                cached = ex.Message;
                McpLog.Warn($"[take_screenshot] {what}: {ex}");
            }
            return cached;
        }

        /// <summary>
        /// 调用期的失败：每次都记一条带完整异常链的警告，原因不缓存，下一次调用照常重试。
        /// what 说明做的是哪一步，拼进日志
        /// </summary>
        private static string Report(Exception ex, string what)
        {
            McpLog.Warn($"[take_screenshot] {what}: {ex}");
            return ex.GetBaseException().Message;
        }
    }
}

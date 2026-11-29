using System;
using UnityEngine;
using Verse;

namespace RimWorldMCP.MapRendering
{
    /// <summary>
    /// 截帧那一刻的世界坐标到屏幕的换算关系，取自引擎自己的投影换算。
    /// 屏幕坐标做了归一化（原点在左上角），与截图的实际分辨率无关。
    /// </summary>
    internal readonly struct ViewMapping
    {
        private const float SampleSpan = 100f;
        /// <summary>每格对应的归一化位移小于该值，说明相机投影无效</summary>
        private const float ProjectionEpsilon = 1e-7f;

        /// <summary>参考点 (X0, Z0) 的归一化屏幕坐标，原点在左上角</summary>
        private readonly (float X, float Y) _origin;
        /// <summary>每格对应的归一化位移，两个分量均为正值（z 向北，屏幕 y 向下）</summary>
        private readonly (float X, float Y) _perCell;
        private readonly float _x0, _z0;

        private ViewMapping((float X, float Y) origin, (float X, float Y) perCell, float x0, float z0)
        {
            if (perCell.X <= ProjectionEpsilon || perCell.Y <= ProjectionEpsilon)
                throw new InvalidOperationException("相机投影无效，无法换算地图坐标。");
            _origin = origin;
            _perCell = perCell;
            _x0 = x0;
            _z0 = z0;
        }

        /// <summary>可见半高（格）。缩放值与它没有固定关系，只能这样实测</summary>
        public float HalfHeightCells => 0.5f / _perCell.Y;
        public float MinX => _x0 - _origin.X / _perCell.X;
        public float MaxX => _x0 + (1f - _origin.X) / _perCell.X;
        public float MinZ => _z0 - (1f - _origin.Y) / _perCell.Y;
        public float MaxZ => _z0 + _origin.Y / _perCell.Y;
        public float PixelsPerCellX(float width) => width * _perCell.X;
        public float PixelsPerCellY(float height) => height * _perCell.Y;

        public float ToPixelX(float x, float width) => width * (_origin.X + (x - _x0) * _perCell.X);
        public float ToPixelY(float z, float height) => height * (_origin.Y - (z - _z0) * _perCell.Y);

        public static ViewMapping Sample(float x0, float z0)
        {
            var camera = Find.Camera;

            (float X, float Y) ToScreen(float worldX, float worldZ)
            {
                var point = camera.WorldToScreenPoint(new Vector3(worldX, 0f, worldZ));
                return (point.x / Screen.width, 1f - point.y / Screen.height);
            }

            var origin = ToScreen(x0, z0);
            var stepX = ToScreen(x0 + SampleSpan, z0);
            var stepZ = ToScreen(x0, z0 + SampleSpan);
            return new ViewMapping(origin,
                ((stepX.X - origin.X) / SampleSpan, (origin.Y - stepZ.Y) / SampleSpan), x0, z0);
        }
    }
}

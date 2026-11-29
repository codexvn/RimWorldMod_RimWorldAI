using System.Collections.Generic;
using RectangleF = System.Drawing.RectangleF;

namespace RimWorldMCP.MapRendering
{
    /// <summary>
    /// 截帧那一刻的视野：投影换算、地图与 chunk 的尺寸、要避开的窗口。
    /// 全部在主线程上记下，后台线程画网格、写结果文本时只读它。
    /// </summary>
    internal sealed class CapturedView
    {
        public CapturedView(ViewMapping mapping, (int Width, int Height) mapSize, (int Width, int Height) chunkSize,
            List<RectangleF> windowRects)
        {
            Mapping = mapping;
            MapWidth = mapSize.Width;
            MapHeight = mapSize.Height;
            ChunkWidth = chunkSize.Width;
            ChunkHeight = chunkSize.Height;
            WindowRects = windowRects;
        }

        public ViewMapping Mapping { get; }
        public int MapWidth { get; }
        public int MapHeight { get; }
        public int ChunkWidth { get; }
        public int ChunkHeight { get; }
        public List<RectangleF> WindowRects { get; }
    }
}

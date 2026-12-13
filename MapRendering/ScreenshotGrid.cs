using System;
using Bitmap = System.Drawing.Bitmap;

namespace RimWorldMCP.MapRendering
{
    /// <summary>
    /// 截图上的地图坐标网格：决定哪些坐标画线、标什么文字。
    /// 画笔与字体由 GridPalette 提供，线位由 ViewMapping 换算。
    /// </summary>
    internal static class ScreenshotGrid
    {
        /// <summary>每格像素数达到该值才画每格细线；中远景低于此值只画 chunk 与子分区线，避免细线过密形成遮挡网</summary>
        private const int MinPixelsPerCellLine = 28;
        /// <summary>chunk 编号相对 chunk 左上角的横向偏移（像素），让开网格线</summary>
        private const float ChunkTagIndentX = 4f;
        /// <summary>
        /// chunk 编号右侧与下方需要空出的像素。画面边缘处只露出一部分的 chunk 空不出这么多位置，
        /// 不给它标编号，避免编号被截断或与相邻的编号重叠。
        /// </summary>
        private const float ChunkTagReserveX = 60f, ChunkTagReserveY = 30f;

        /// <summary>
        /// 在原分辨率截图上叠加地图坐标网格，所有线都落在整数地图坐标上：
        /// chunk 边界画粗线并标注坐标与 chunk 编号，chunk 四等分线画细线，足够放大时每格画细线。
        /// </summary>
        public static void Draw(Bitmap image, CapturedView view)
        {
            var mapping = view.Mapping;
            int width = image.Width, height = image.Height;
            float scale = GridPalette.ComputeScale(width, height);
            float cellPixels = Math.Min(mapping.PixelsPerCellX(width), mapping.PixelsPerCellY(height));
            // 视野伸出地图边界的部分是空白，网格只画到地图边缘为止
            int firstX = Math.Max(0, (int)Math.Ceiling(mapping.MinX));
            int lastX = Math.Min(view.MapWidth - 1, (int)Math.Floor(mapping.MaxX));
            int firstZ = Math.Max(0, (int)Math.Ceiling(mapping.MinZ));
            int lastZ = Math.Min(view.MapHeight - 1, (int)Math.Floor(mapping.MaxZ));

            using var palette = new GridPalette(image, cellPixels >= MinPixelsPerCellLine * scale);
            palette.ExcludeWindows(view.WindowRects);
            palette.DrawXAxis(x => mapping.ToPixelX(x, width), firstX, lastX, view.ChunkWidth);
            palette.DrawZAxis(z => mapping.ToPixelY(z, height), firstZ, lastZ, view.ChunkHeight);
            palette.FlushAxes();

            // 只给左上角落在图内的 chunk 标编号，边缘处只露出一部分的 chunk 不标，避免编号互相重叠
            float tagIndentX = ChunkTagIndentX * scale;
            float tagReserveX = ChunkTagReserveX * scale;
            float tagReserveY = ChunkTagReserveY * scale;
            for (int col = firstX / view.ChunkWidth; col <= lastX / view.ChunkWidth; col++)
            {
                for (int row = firstZ / view.ChunkHeight; row <= lastZ / view.ChunkHeight; row++)
                {
                    float px = mapping.ToPixelX(col * view.ChunkWidth, width) + tagIndentX;
                    float py = mapping.ToPixelY((row + 1) * view.ChunkHeight, height) + palette.ChunkTagOffset;
                    if (px < 0f || px > width - tagReserveX || py < 0f || py > height - tagReserveY) continue;
                    palette.DrawTag($"{col}_{row}", px, py);
                }
            }

            palette.ResetClip();
            palette.DrawHeader(
                $"x {firstX}-{lastX}  z {firstZ}-{lastZ}  chunk {view.ChunkWidth}x{view.ChunkHeight}  {cellPixels:F1}px/cell");
        }
    }
}

using System;
using System.Collections.Generic;
using System.Drawing.Text;
using Bitmap = System.Drawing.Bitmap;
using Graphics = System.Drawing.Graphics;
using Pen = System.Drawing.Pen;
using SolidBrush = System.Drawing.SolidBrush;
using Font = System.Drawing.Font;
using FontStyle = System.Drawing.FontStyle;
using SdColor = System.Drawing.Color;
using Region = System.Drawing.Region;
using RectangleF = System.Drawing.RectangleF;
using PointF = System.Drawing.PointF;
using StringFormat = System.Drawing.StringFormat;
using GraphicsUnit = System.Drawing.GraphicsUnit;
using SmoothingMode = System.Drawing.Drawing2D.SmoothingMode;
using CombineMode = System.Drawing.Drawing2D.CombineMode;

namespace RimWorldMCP.MapRendering
{
    /// <summary>画网格用的画布、画笔、字体与标签样式</summary>
    internal sealed class GridPalette : IDisposable
    {
        /// <summary>chunk 编号相对 chunk 左上角的纵向偏移，让开顶边的坐标标签</summary>
        public const int ChunkTagOffset = 27;

        /// <summary>每个 chunk 被细线等分的份数</summary>
        private const int SubLinesPerChunk = 4;
        /// <summary>细线的最小间距（格）。chunk 很小时按它兜底，再密就看不清</summary>
        private const int MinSubLineStepCells = 4;
        /// <summary>细线落在像素中心才能画出清晰的 1 像素</summary>
        private const float ThinLinePixelOffset = 0.5f;
        /// <summary>标签相对画面边缘和所属网格线的偏移（像素）</summary>
        private const float LabelOffset = 3f;
        /// <summary>标签文字在底色块内的左右与上下留白（像素）</summary>
        private const float LabelPaddingX = 3f, LabelPaddingY = 1f;
        /// <summary>图例画在左下角，距左边缘与底边各留出的像素</summary>
        private const float HeaderOffsetX = 4f, HeaderOffsetFromBottom = 22f;

        private enum LineKind { Chunk, Sub, Cell }
        private enum LabelKind { Coordinate, Sub, Chunk, Header }

        /// <summary>
        /// 网格的一个坐标轴。X 轴的线是竖线、标签贴着画面顶边；Z 轴的线是横线、标签贴着画面左边界。
        /// 方向与轴名封装在这里，画线的循环不必再按方向分支。
        /// </summary>
        private readonly struct GridAxis
        {
            private readonly int _width, _height;

            private GridAxis(string name, bool vertical, int width, int height)
            {
                Name = name;
                Vertical = vertical;
                _width = width;
                _height = height;
            }

            public string Name { get; }
            public bool Vertical { get; }

            public static GridAxis X(int width, int height) => new GridAxis("x", vertical: true, width, height);
            public static GridAxis Z(int width, int height) => new GridAxis("z", vertical: false, width, height);

            /// <summary>落在像素 pixel 上的那条网格线的两个端点，横贯整个画面</summary>
            public (PointF Start, PointF End) LineAt(float pixel) => Vertical
                ? (new PointF(pixel, 0f), new PointF(pixel, _height))
                : (new PointF(0f, pixel), new PointF(_width, pixel));

            /// <summary>这条线的标签的绘制原点，贴着画面边缘、紧挨着这条线</summary>
            public PointF LabelOriginAt(float pixel) => Vertical
                ? new PointF(pixel + LabelOffset, LabelOffset)
                : new PointF(LabelOffset, pixel + LabelOffset);
        }

        private readonly Graphics _graphics;
        private readonly int _width, _height;
        private readonly bool _drawCellLines;
        private readonly Font _coordFont;
        private readonly Font _subFont;
        private readonly Font _headerFont;
        private readonly Pen _chunkPen;
        private readonly Pen _subPen;
        private readonly Pen _cellPen;
        private readonly SolidBrush _coordBrush;
        private readonly SolidBrush _chunkBrush;
        private readonly SolidBrush _headerBrush;
        private readonly SolidBrush _background;
        private readonly List<(LineKind Kind, PointF Start, PointF End)> _pendingLines = new();
        private readonly List<(LabelKind Kind, string Text, PointF Origin)> _pendingLabels = new();
        private bool _resourcesReady;

        public GridPalette(Bitmap image, bool drawCellLines)
        {
            _width = image.Width;
            _height = image.Height;
            _drawCellLines = drawCellLines;
            try
            {
                // GDI 对象逐个创建。任何一个创建失败，finally 都会把已经建好的释放掉：
                // 构造没有完成，调用方的 using 语句还接管不了这个对象
                _graphics = Graphics.FromImage(image);
                _graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                _graphics.SmoothingMode = SmoothingMode.None;
                _coordFont = new Font("Consolas", 15, FontStyle.Bold, GraphicsUnit.Pixel);
                _subFont = new Font("Consolas", 13, FontStyle.Bold, GraphicsUnit.Pixel);
                _headerFont = new Font("Consolas", 14, FontStyle.Bold, GraphicsUnit.Pixel);
                // 降低网格线不透明度，避免暗场景与中远景被亮白/强黄网格线糊住地图细节
                _chunkPen = new Pen(SdColor.FromArgb(165, 255, 235, 60), 1.5f);
                _subPen = new Pen(SdColor.FromArgb(58, 255, 255, 255), 1f);
                _cellPen = new Pen(SdColor.FromArgb(36, 255, 255, 255), 1f);
                _coordBrush = new SolidBrush(SdColor.White);
                _chunkBrush = new SolidBrush(SdColor.FromArgb(255, 255, 235, 60));
                _headerBrush = new SolidBrush(SdColor.FromArgb(255, 0, 255, 255));
                _background = new SolidBrush(SdColor.FromArgb(205, 0, 0, 0));
                _resourcesReady = true;
            }
            finally
            {
                if (!_resourcesReady) Dispose();
            }
        }

        /// <summary>线和标签不画进窗口范围，避免遮住界面上的文字</summary>
        public void ExcludeWindows(List<RectangleF> normalizedRects)
        {
            using var clip = new Region(new RectangleF(0f, 0f, _width, _height));
            foreach (var window in normalizedRects)
                clip.Exclude(new RectangleF(window.X * _width, window.Y * _height,
                    window.Width * _width, window.Height * _height));
            _graphics.SetClip(clip, CombineMode.Replace);
        }

        /// <summary>收集 X 轴的网格线与标签（竖线，标签贴着画面顶边）</summary>
        public void DrawXAxis(Func<int, float> toPixel, int first, int last, int chunkSize)
            => CollectAxis(GridAxis.X(_width, _height), toPixel, first, last, chunkSize);

        /// <summary>收集 Z 轴的网格线与标签（横线，标签贴着画面左边界）</summary>
        public void DrawZAxis(Func<int, float> toPixel, int first, int last, int chunkSize)
            => CollectAxis(GridAxis.Z(_width, _height), toPixel, first, last, chunkSize);

        /// <summary>
        /// 按层级顺序落笔：先画每格细线 → 子分区线 → chunk 粗线，最后把所有坐标标签压在线之上，
        /// 防止细线盖掉 chunk 边界，也防止另一轴的网格线横穿坐标文字。
        /// </summary>
        public void FlushAxes()
        {
            DrawLinesOfKind(LineKind.Cell);
            DrawLinesOfKind(LineKind.Sub);
            DrawLinesOfKind(LineKind.Chunk);
            foreach (var item in _pendingLabels)
                DrawLabel(item.Kind, item.Text, item.Origin);
            _pendingLines.Clear();
            _pendingLabels.Clear();
        }

        private void DrawLinesOfKind(LineKind kind)
        {
            var pen = LinePen(kind);
            for (int i = 0; i < _pendingLines.Count; i++)
            {
                if (_pendingLines[i].Kind == kind)
                    _graphics.DrawLine(pen, _pendingLines[i].Start, _pendingLines[i].End);
            }
        }

        /// <summary>
        /// 沿一个坐标轴收集可见范围内的全部网格线与坐标标签。
        /// 细线落在像素中心才能画出清晰的 1 像素。
        /// </summary>
        private void CollectAxis(GridAxis axis, Func<int, float> toPixel, int first, int last, int chunkSize)
        {
            int step = Math.Max(MinSubLineStepCells, chunkSize / SubLinesPerChunk);
            for (int coordinate = first; coordinate <= last; coordinate++)
            {
                if (!TryClassify(coordinate, chunkSize, step, out var line, out var label)) continue;
                float pixel = (float)Math.Round(toPixel(coordinate))
                    + (line == LineKind.Chunk ? 0f : ThinLinePixelOffset);
                var (start, end) = axis.LineAt(pixel);
                _pendingLines.Add((line, start, end));

                if (label == LabelKind.Coordinate)
                    _pendingLabels.Add((LabelKind.Coordinate, axis.Name + coordinate, axis.LabelOriginAt(pixel)));
                else if (label == LabelKind.Sub)
                    _pendingLabels.Add((LabelKind.Sub, coordinate.ToString(), axis.LabelOriginAt(pixel)));
            }
        }

        /// <summary>在 chunk 左上角内侧标出它的编号</summary>
        public void DrawTag(string text, float x, float y) => DrawLabel(LabelKind.Chunk, text, new PointF(x, y));

        /// <summary>左下角的图例。调用前先 ResetClip，让它盖在线之上</summary>
        public void DrawHeader(string text)
            => DrawLabel(LabelKind.Header, text, new PointF(HeaderOffsetX, _height - HeaderOffsetFromBottom));

        public void ResetClip() => _graphics.ResetClip();

        public void Dispose()
        {
            _graphics?.Dispose();
            _coordFont?.Dispose();
            _subFont?.Dispose();
            _headerFont?.Dispose();
            _chunkPen?.Dispose();
            _subPen?.Dispose();
            _cellPen?.Dispose();
            _coordBrush?.Dispose();
            _chunkBrush?.Dispose();
            _headerBrush?.Dispose();
            _background?.Dispose();
        }

        /// <summary>把一个整数坐标归到一种线：chunk 边界、chunk 四等分线或每格细线</summary>
        private bool TryClassify(int coordinate, int chunkSize, int step, out LineKind line, out LabelKind? label)
        {
            if (coordinate % chunkSize == 0)
            {
                line = LineKind.Chunk;
                label = LabelKind.Coordinate;
                return true;
            }
            if (coordinate % step == 0)
            {
                line = LineKind.Sub;
                label = LabelKind.Sub;
                return true;
            }
            line = LineKind.Cell;
            label = null;
            return _drawCellLines;
        }

        private Pen LinePen(LineKind kind) => kind switch
        {
            LineKind.Chunk => _chunkPen,
            LineKind.Sub => _subPen,
            _ => _cellPen,
        };

        /// <summary>在 origin 处画一个带底色块的标签，origin 是底色块的左上角</summary>
        private void DrawLabel(LabelKind kind, string text, PointF origin)
        {
            var format = StringFormat.GenericTypographic;
            var font = kind == LabelKind.Sub ? _subFont : kind == LabelKind.Header ? _headerFont : _coordFont;
            var brush = kind == LabelKind.Chunk ? _chunkBrush : kind == LabelKind.Header ? _headerBrush : _coordBrush;
            var size = _graphics.MeasureString(text, font, PointF.Empty, format);
            _graphics.FillRectangle(_background, origin.X, origin.Y,
                size.Width + 2 * LabelPaddingX, size.Height + 2 * LabelPaddingY);
            _graphics.DrawString(text, font, brush, origin.X + LabelPaddingX, origin.Y + LabelPaddingY, format);
        }
    }
}

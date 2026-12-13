using System;
using System.IO;
using Bitmap = System.Drawing.Bitmap;
using Graphics = System.Drawing.Graphics;
using InterpolationMode = System.Drawing.Drawing2D.InterpolationMode;
using ImageCodecInfo = System.Drawing.Imaging.ImageCodecInfo;
using EncoderParameter = System.Drawing.Imaging.EncoderParameter;
using EncoderParameters = System.Drawing.Imaging.EncoderParameters;

namespace RimWorldMCP.Tools
{
    /// <summary>结果图像的生成：加载截图并等比缩小到内联尺寸上限内，再编码为 JPEG</summary>
    internal static class ScreenshotImage
    {
        /// <summary>内联图像的长边上限，对齐主流视觉模型的下采样尺寸</summary>
        private const int MaxInlineImageEdge = 1568;
        private const long InlineJpegQuality = 88L;

        /// <summary>加载截图并等比缩小到内联尺寸上限内，后续的画线与编码都在这张图上进行</summary>
        public static Bitmap LoadScaled(string path)
        {
            using var source = new Bitmap(path);
            return ScaleToFit(source, MaxInlineImageEdge);
        }

        /// <summary>把结果图像编码为 JPEG 字节，供结果内联返回</summary>
        public static byte[] EncodeJpeg(Bitmap image)
        {
            ImageCodecInfo? encoder = null;
            foreach (var candidate in ImageCodecInfo.GetImageEncoders())
                if (candidate.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid) { encoder = candidate; break; }
            if (encoder == null)
                throw new InvalidOperationException("系统缺少 JPEG 编码器，无法内联返回截图。");

            using var encoderParams = new EncoderParameters(1);
            encoderParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, InlineJpegQuality);
            using var stream = new MemoryStream();
            image.Save(stream, encoder, encoderParams);
            return stream.ToArray();
        }

        /// <summary>长边超过上限时等比缩小，否则原样返回副本</summary>
        private static Bitmap ScaleToFit(Bitmap source, int maxEdge)
        {
            int maxSide = Math.Max(source.Width, source.Height);
            if (maxSide <= maxEdge)
            {
                // 必须生成一张与源文件无关的新图。Clone 出来的副本仍占着源文件，
                // 调用方随后把结果存回同一路径时会报 GDI+ 通用错误
                return new Bitmap(source);
            }

            double scale = (double)maxEdge / maxSide;
            int width = Math.Max(1, (int)Math.Round(source.Width * scale));
            int height = Math.Max(1, (int)Math.Round(source.Height * scale));
            var target = new Bitmap(width, height);
            try
            {
                using (var g = Graphics.FromImage(target))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(source, 0, 0, width, height);
                }
                return target;
            }
            catch (Exception ex)
            {
                // 画到一半失败时把新建的图释放掉，再交由调用方处理
                target.Dispose();
                McpLog.Error($"[take_screenshot] 缩放截图失败: {ex}");
                throw;
            }
        }
    }
}

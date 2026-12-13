using System;
using System.IO;
using Bitmap = System.Drawing.Bitmap;
using ImageCodecInfo = System.Drawing.Imaging.ImageCodecInfo;
using EncoderParameter = System.Drawing.Imaging.EncoderParameter;
using EncoderParameters = System.Drawing.Imaging.EncoderParameters;

namespace RimWorldMCP.Tools
{
    /// <summary>结果图像的生成：按原分辨率加载截图并编码为 JPEG</summary>
    internal static class ScreenshotImage
    {
        private const long InlineJpegQuality = 88L;

        /// <summary>按原分辨率加载截图为独立位图副本（立即释放源文件句柄），后续画线与编码都在这张图上进行</summary>
        public static Bitmap Load(string path)
        {
            using var source = new Bitmap(path);
            // 必须生成一张与源文件无关的新图，避免占用中转 PNG 导致后续删除失败
            return new Bitmap(source);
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
    }
}

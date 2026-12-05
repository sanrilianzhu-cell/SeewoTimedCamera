using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace SeewoTimedCamera
{
    public static class SnapshotWriter
    {
        private static readonly object CodecLock = new object();
        private static ImageCodecInfo jpegCodec;

        public static string Save(CapturedFrame frame, string folder)
        {
            if (frame == null)
            {
                throw new ArgumentNullException("frame");
            }
            if (string.IsNullOrWhiteSpace(folder))
            {
                throw new ArgumentException("保存路径不能为空。", "folder");
            }

            string fullFolder = Path.GetFullPath(folder);
            Directory.CreateDirectory(fullFolder);

            string baseName = NetworkClock.Now.ToString(
                "yyyyMMddHHmmss",
                CultureInfo.InvariantCulture);
            string targetPath = GetUniquePath(fullFolder, baseName);
            string temporaryPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                if (frame.Format.Subtype == DirectShowGuids.MediaSubtypeMjpg
                    || IsJpeg(frame.Data))
                {
                    File.WriteAllBytes(temporaryPath, frame.Data);
                }
                else
                {
                    SaveRawFrameAsJpeg(frame, temporaryPath);
                }

                File.Move(temporaryPath, targetPath);
                AppLog.Info("照片已保存：" + targetPath);
                return targetPath;
            }
            finally
            {
                if (File.Exists(temporaryPath))
                {
                    try
                    {
                        File.Delete(temporaryPath);
                    }
                    catch
                    {
                    }
                }
            }
        }

        public static Image LoadThumbnail(string filePath, int maximumWidth, int maximumHeight)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                return null;
            }

            using (FileStream stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete))
            using (Image original = Image.FromStream(stream, true, true))
            {
                double scale = Math.Min(
                    maximumWidth / (double)original.Width,
                    maximumHeight / (double)original.Height);
                scale = Math.Min(1.0, scale);
                int width = Math.Max(1, (int)Math.Round(original.Width * scale));
                int height = Math.Max(1, (int)Math.Round(original.Height * scale));
                return new Bitmap(original, width, height);
            }
        }

        private static void SaveRawFrameAsJpeg(CapturedFrame frame, string outputPath)
        {
            if (frame.Format == null || frame.Format.Width <= 0 || frame.Format.Height <= 0)
            {
                throw new InvalidOperationException("相机没有返回有效画面。");
            }

            int width = frame.Format.Width;
            int height = frame.Format.Height;
            int stride = ((width * 24 + 31) / 32) * 4;
            byte[] rgb = new byte[checked(stride * height)];

            if (frame.Format.Subtype == DirectShowGuids.MediaSubtypeRgb24)
            {
                ConvertRgb24(frame, rgb, stride);
            }
            else if (frame.Format.Subtype == DirectShowGuids.MediaSubtypeRgb32)
            {
                ConvertRgb32(frame, rgb, stride);
            }
            else if (frame.Format.Subtype == DirectShowGuids.MediaSubtypeYuy2)
            {
                ConvertYuy2(frame, rgb, stride);
            }
            else if (frame.Format.Subtype == DirectShowGuids.MediaSubtypeUyvy)
            {
                ConvertUyvy(frame, rgb, stride);
            }
            else if (frame.Format.Subtype == DirectShowGuids.MediaSubtypeNv12)
            {
                ConvertNv12(frame, rgb, stride);
            }
            else if (frame.Format.Subtype == DirectShowGuids.MediaSubtypeYv12)
            {
                ConvertYv12(frame, rgb, stride);
            }
            else
            {
                throw new NotSupportedException(
                    "摄像头输出格式 “" + frame.Format.Compression
                    + "” 暂不支持直接保存。请刷新摄像头，或关闭相机的 H.264/HEVC 输出模式。");
            }

            IntPtr scan0 = Marshal.AllocHGlobal(rgb.Length);
            try
            {
                Marshal.Copy(rgb, 0, scan0, rgb.Length);
                using (Bitmap bitmap = new Bitmap(
                    width,
                    height,
                    stride,
                    PixelFormat.Format24bppRgb,
                    scan0))
                {
                    ImageCodecInfo codec = GetJpegCodec();
                    using (EncoderParameters parameters = new EncoderParameters(1))
                    {
                        parameters.Param[0] = new EncoderParameter(
                            System.Drawing.Imaging.Encoder.Quality,
                            96L);
                        bitmap.Save(outputPath, codec, parameters);
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(scan0);
            }
        }

        private static void ConvertRgb24(CapturedFrame frame, byte[] destination, int destinationStride)
        {
            int width = frame.Format.Width;
            int height = frame.Format.Height;
            int sourceStride = Math.Max(frame.Format.Stride, width * 3);
            EnsureSourceSize(frame.Data, sourceStride * height);

            for (int destinationRow = 0; destinationRow < height; destinationRow++)
            {
                int sourceRow = frame.Format.BottomUp
                    ? height - 1 - destinationRow
                    : destinationRow;
                Buffer.BlockCopy(
                    frame.Data,
                    sourceRow * sourceStride,
                    destination,
                    destinationRow * destinationStride,
                    width * 3);
            }
        }

        private static void ConvertRgb32(CapturedFrame frame, byte[] destination, int destinationStride)
        {
            int width = frame.Format.Width;
            int height = frame.Format.Height;
            int sourceStride = Math.Max(frame.Format.Stride, width * 4);
            EnsureSourceSize(frame.Data, sourceStride * height);

            for (int destinationRow = 0; destinationRow < height; destinationRow++)
            {
                // DirectShow USB webcams deliver packed YUV frames top-down even
                // when the bitmap header uses a positive height.
                int sourceRow = destinationRow;
                int sourceOffset = sourceRow * sourceStride;
                int destinationOffset = destinationRow * destinationStride;

                for (int x = 0; x < width; x++)
                {
                    destination[destinationOffset++] = frame.Data[sourceOffset];
                    destination[destinationOffset++] = frame.Data[sourceOffset + 1];
                    destination[destinationOffset++] = frame.Data[sourceOffset + 2];
                    sourceOffset += 4;
                }
            }
        }

        private static void ConvertYuy2(CapturedFrame frame, byte[] destination, int destinationStride)
        {
            int width = frame.Format.Width;
            int height = frame.Format.Height;
            int sourceStride = Math.Max(frame.Format.Stride, width * 2);
            EnsureSourceSize(frame.Data, sourceStride * height);

            for (int destinationRow = 0; destinationRow < height; destinationRow++)
            {
                int sourceRow = destinationRow;
                int sourceOffset = sourceRow * sourceStride;
                int destinationOffset = destinationRow * destinationStride;

                for (int x = 0; x + 1 < width; x += 2)
                {
                    int y0 = frame.Data[sourceOffset];
                    int u = frame.Data[sourceOffset + 1];
                    int y1 = frame.Data[sourceOffset + 2];
                    int v = frame.Data[sourceOffset + 3];
                    sourceOffset += 4;
                    WriteYuvPair(
                        destination,
                        ref destinationOffset,
                        y0,
                        y1,
                        u,
                        v);
                }
            }
        }

        private static void ConvertUyvy(CapturedFrame frame, byte[] destination, int destinationStride)
        {
            int width = frame.Format.Width;
            int height = frame.Format.Height;
            int sourceStride = Math.Max(frame.Format.Stride, width * 2);
            EnsureSourceSize(frame.Data, sourceStride * height);

            for (int destinationRow = 0; destinationRow < height; destinationRow++)
            {
                int sourceRow = frame.Format.BottomUp
                    ? height - 1 - destinationRow
                    : destinationRow;
                int sourceOffset = sourceRow * sourceStride;
                int destinationOffset = destinationRow * destinationStride;

                for (int x = 0; x + 1 < width; x += 2)
                {
                    int u = frame.Data[sourceOffset];
                    int y0 = frame.Data[sourceOffset + 1];
                    int v = frame.Data[sourceOffset + 2];
                    int y1 = frame.Data[sourceOffset + 3];
                    sourceOffset += 4;
                    WriteYuvPair(
                        destination,
                        ref destinationOffset,
                        y0,
                        y1,
                        u,
                        v);
                }
            }
        }

        private static void ConvertNv12(CapturedFrame frame, byte[] destination, int destinationStride)
        {
            int width = frame.Format.Width;
            int height = frame.Format.Height;
            int sourceStride = Math.Max(frame.Format.Stride, width);
            int required = sourceStride * height + sourceStride * ((height + 1) / 2);
            EnsureSourceSize(frame.Data, required);
            int uvOffset = sourceStride * height;

            for (int destinationRow = 0; destinationRow < height; destinationRow++)
            {
                int sourceRow = destinationRow;
                int yOffset = sourceRow * sourceStride;
                int destinationOffset = destinationRow * destinationStride;

                for (int x = 0; x + 1 < width; x += 2)
                {
                    int uvRow = (sourceRow / 2) * sourceStride;
                    int u = frame.Data[uvOffset + uvRow + x];
                    int v = frame.Data[uvOffset + uvRow + x + 1];
                    WriteYuvPair(
                        destination,
                        ref destinationOffset,
                        frame.Data[yOffset + x],
                        frame.Data[yOffset + x + 1],
                        u,
                        v);
                }
            }
        }

        private static void ConvertYv12(CapturedFrame frame, byte[] destination, int destinationStride)
        {
            int width = frame.Format.Width;
            int height = frame.Format.Height;
            int yStride = Math.Max(frame.Format.Stride, width);
            int chromaStride = (width + 1) / 2;
            int chromaHeight = (height + 1) / 2;
            int uOffset = yStride * height;
            int vOffset = uOffset + chromaStride * chromaHeight;
            EnsureSourceSize(frame.Data, vOffset + chromaStride * chromaHeight);

            for (int destinationRow = 0; destinationRow < height; destinationRow++)
            {
                int sourceRow = destinationRow;
                int yOffset = sourceRow * yStride;
                int destinationOffset = destinationRow * destinationStride;
                int chromaRow = (sourceRow / 2) * chromaStride;

                for (int x = 0; x + 1 < width; x += 2)
                {
                    int u = frame.Data[uOffset + chromaRow + (x / 2)];
                    int v = frame.Data[vOffset + chromaRow + (x / 2)];
                    WriteYuvPair(
                        destination,
                        ref destinationOffset,
                        frame.Data[yOffset + x],
                        frame.Data[yOffset + x + 1],
                        u,
                        v);
                }
            }
        }

        private static void WriteYuvPair(
            byte[] destination,
            ref int destinationOffset,
            int y0,
            int y1,
            int u,
            int v)
        {
            int c0 = y0 - 16;
            int c1 = y1 - 16;
            int d = u - 128;
            int e = v - 128;

            int red0 = (298 * c0 + 409 * e + 128) >> 8;
            int green0 = (298 * c0 - 100 * d - 208 * e + 128) >> 8;
            int blue0 = (298 * c0 + 516 * d + 128) >> 8;
            int red1 = (298 * c1 + 409 * e + 128) >> 8;
            int green1 = (298 * c1 - 100 * d - 208 * e + 128) >> 8;
            int blue1 = (298 * c1 + 516 * d + 128) >> 8;

            // GDI+ Format24bppRgb stores scan-line bytes in B, G, R order.
            destination[destinationOffset++] = (byte)ClampByte(blue0);
            destination[destinationOffset++] = (byte)ClampByte(green0);
            destination[destinationOffset++] = (byte)ClampByte(red0);
            destination[destinationOffset++] = (byte)ClampByte(blue1);
            destination[destinationOffset++] = (byte)ClampByte(green1);
            destination[destinationOffset++] = (byte)ClampByte(red1);
        }

        private static void EnsureSourceSize(byte[] source, int requiredLength)
        {
            if (source == null || source.Length < requiredLength)
            {
                throw new InvalidOperationException(
                    string.Format(
                        "相机画面数据不完整（需要 {0} 字节，实际 {1} 字节）。",
                        requiredLength,
                        source == null ? 0 : source.Length));
            }
        }

        private static int ClampByte(int value)
        {
            if (value < 0)
            {
                return 0;
            }
            if (value > 255)
            {
                return 255;
            }
            return value;
        }

        private static bool IsJpeg(byte[] data)
        {
            return data != null
                && data.Length >= 3
                && data[0] == 0xFF
                && data[1] == 0xD8
                && data[2] == 0xFF;
        }

        private static string GetUniquePath(string folder, string baseName)
        {
            string target = Path.Combine(folder, baseName + ".jpg");
            if (!File.Exists(target))
            {
                return target;
            }

            for (int suffix = 1; suffix < 100000; suffix++)
            {
                target = Path.Combine(
                    folder,
                    baseName + "_" + suffix.ToString(CultureInfo.InvariantCulture) + ".jpg");
                if (!File.Exists(target))
                {
                    return target;
                }
            }

            throw new IOException("同一秒钟内照片数量过多，无法生成唯一文件名。");
        }

        private static ImageCodecInfo GetJpegCodec()
        {
            lock (CodecLock)
            {
                if (jpegCodec != null)
                {
                    return jpegCodec;
                }

                foreach (ImageCodecInfo codec in ImageCodecInfo.GetImageEncoders())
                {
                    if (codec.FormatID == ImageFormat.Jpeg.Guid)
                    {
                        jpegCodec = codec;
                        return jpegCodec;
                    }
                }

                throw new NotSupportedException("Windows 未提供 JPEG 编码器。");
            }
        }
    }
}

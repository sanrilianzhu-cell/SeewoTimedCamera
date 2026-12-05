using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using D = DirectShowLib;

namespace SeewoTimedCamera
{
    public sealed class CameraDeviceInfo
    {
        public string Name { get; set; }
        public string DevicePath { get; set; }

        public override string ToString()
        {
            return Name;
        }
    }

    public sealed class CameraConnectionInfo
    {
        public string DeviceName { get; set; }
        public string FormatDescription { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public double FramesPerSecond { get; set; }
        public string Compression { get; set; }
    }

    public sealed class CapturedFrame
    {
        public byte[] Data { get; set; }
        public DateTime CapturedAtLocal { get; set; }
        public CameraFrameFormat Format { get; set; }
    }

    public sealed class CameraFrameFormat
    {
        public Guid Subtype { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int BitCount { get; set; }
        public int Stride { get; set; }
        public int ImageSize { get; set; }
        public bool BottomUp { get; set; }
        public double FramesPerSecond { get; set; }
        public string Compression { get; set; }

        public CameraFrameFormat Clone()
        {
            CameraFrameFormat copy = new CameraFrameFormat();
            copy.Subtype = Subtype;
            copy.Width = Width;
            copy.Height = Height;
            copy.BitCount = BitCount;
            copy.Stride = Stride;
            copy.ImageSize = ImageSize;
            copy.BottomUp = BottomUp;
            copy.FramesPerSecond = FramesPerSecond;
            copy.Compression = Compression;
            return copy;
        }
    }

    public sealed class CameraCapture : IDisposable
    {
        private readonly object stateLock = new object();

        private D.IFilterGraph2 graph;
        private D.IBaseFilter sourceFilter;
        private D.IBaseFilter sampleGrabberFilter;
        private D.IBaseFilter nullRenderer;
        private D.ISampleGrabber sampleGrabber;
        private D.IMediaControl mediaControl;

        private CameraFrameFormat frameFormat;
        private volatile bool connected;
        private string deviceName;

        public bool IsConnected
        {
            get
            {
                lock (stateLock)
                {
                    return connected;
                }
            }
        }

        public string DeviceName
        {
            get
            {
                lock (stateLock)
                {
                    return deviceName;
                }
            }
        }

        public CameraFrameFormat CurrentFormat
        {
            get
            {
                lock (stateLock)
                {
                    return frameFormat == null ? null : frameFormat.Clone();
                }
            }
        }

        public static List<CameraDeviceInfo> GetDevices()
        {
            List<CameraDeviceInfo> result = new List<CameraDeviceInfo>();
            D.DsDevice[] devices = null;
            try
            {
                devices = D.DsDevice.GetDevicesOfCat(D.FilterCategory.VideoInputDevice);
                if (devices == null)
                {
                    return result;
                }

                foreach (D.DsDevice device in devices)
                {
                    try
                    {
                        if (string.IsNullOrWhiteSpace(device.Name))
                        {
                            continue;
                        }

                        CameraDeviceInfo item = new CameraDeviceInfo();
                        item.Name = device.Name.Trim();
                        item.DevicePath = device.DevicePath == null
                            ? string.Empty
                            : device.DevicePath.Trim();
                        result.Add(item);
                    }
                    catch (Exception ex)
                    {
                        AppLog.Error("读取摄像头属性失败", ex);
                    }
                    finally
                    {
                        device.Dispose();
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("枚举 DirectShow 摄像头失败", ex);
            }

            return result
                .GroupBy(delegate(CameraDeviceInfo item)
                {
                    return (item.DevicePath ?? string.Empty) + "|" + item.Name;
                })
                .Select(delegate(IGrouping<string, CameraDeviceInfo> group)
                {
                    return group.First();
                })
                .ToList();
        }

        public CameraConnectionInfo Connect(CameraDeviceInfo device)
        {
            if (device == null)
            {
                throw new ArgumentNullException("device");
            }

            Stop();

            D.IFilterGraph2 newGraph = null;
            D.ICaptureGraphBuilder2 captureBuilder = null;
            D.IBaseFilter newSourceFilter = null;
            D.IBaseFilter newSampleGrabberFilter = null;
            D.IBaseFilter newNullRenderer = null;
            D.ISampleGrabber newSampleGrabber = null;
            D.IMediaControl newMediaControl = null;
            object streamConfigObject = null;

            try
            {
                newSourceFilter = BindSourceFilter(device);
                newGraph = (D.IFilterGraph2)new D.FilterGraph();
                captureBuilder =
                    (D.ICaptureGraphBuilder2)new D.CaptureGraphBuilder2();

                CheckHr(captureBuilder.SetFiltergraph(newGraph), "设置 DirectShow 图表");
                CheckHr(
                    newGraph.AddFilter(newSourceFilter, "Seewo Camera Source"),
                    "添加摄像头");

                string formatDescription;
                CameraFrameFormat selectedFormat;
                ConfigureMaximumFormat(
                    captureBuilder,
                    newSourceFilter,
                    out streamConfigObject,
                    out formatDescription,
                    out selectedFormat);

                newSampleGrabber = (D.ISampleGrabber)new D.SampleGrabber();
                newSampleGrabberFilter = (D.IBaseFilter)newSampleGrabber;
                newNullRenderer = (D.IBaseFilter)new D.NullRenderer();

                CheckHr(
                    newGraph.AddFilter(newSampleGrabberFilter, "Seewo Frame Grabber"),
                    "添加取帧组件");
                CheckHr(
                    newGraph.AddFilter(newNullRenderer, "Seewo Null Renderer"),
                    "添加无界面输出组件");

                CheckHr(newSampleGrabber.SetOneShot(false), "设置相机单次模式");
                CheckHr(newSampleGrabber.SetBufferSamples(true), "启用相机帧缓冲");

                AppLog.Info("开始连接 DirectShow 滤镜链");
                CheckHr(
                    captureBuilder.RenderStream(
                        D.PinCategory.Capture,
                        D.MediaType.Video,
                        newSourceFilter,
                        newSampleGrabberFilter,
                        newNullRenderer),
                    "连接摄像头数据流");
                AppLog.Info("DirectShow 滤镜链连接完成");

                D.AMMediaType connectedType = new D.AMMediaType();
                AppLog.Info("读取相机实际输出格式");
                CheckHr(
                    newSampleGrabber.GetConnectedMediaType(connectedType),
                    "读取相机输出格式");
                CameraFrameFormat connectedFormat;
                try
                {
                    connectedFormat = ReadFrameFormat(connectedType);
                }
                finally
                {
                    D.DsUtils.FreeAMMediaType(connectedType);
                }
                AppLog.Info(string.Format(
                    "相机实际格式：{0} × {1}，stride={2}，压缩={3}",
                    connectedFormat.Width,
                    connectedFormat.Height,
                    connectedFormat.Stride,
                    connectedFormat.Compression));

                if (connectedFormat.Width <= 0 || connectedFormat.Height <= 0)
                {
                    throw new InvalidOperationException("摄像头没有报告有效的画面尺寸。");
                }

                connectedFormat.Compression = FormatName(connectedFormat.Subtype);
                if (selectedFormat.FramesPerSecond > 0)
                {
                    connectedFormat.FramesPerSecond = selectedFormat.FramesPerSecond;
                }
                connectedFormat.Stride = CalculateStride(connectedFormat);

                newMediaControl = (D.IMediaControl)newGraph;

                AppLog.Info("设置默认参考时钟");
                CheckHr(newGraph.SetDefaultSyncSource(), "设置参考时钟");
                CheckHr(newMediaControl.Run(), "启动摄像头");
                AppLog.Info("DirectShow 图已发出 Run 请求");

                if (!WaitForBufferedFrame(newSampleGrabber, 8000))
                {
                    throw new InvalidOperationException(
                        "摄像头已连接，但 8 秒内没有收到画面。"
                        + "请关闭可能占用摄像头的程序后点击“刷新”。");
                }

                lock (stateLock)
                {
                    graph = newGraph;
                    sourceFilter = newSourceFilter;
                    sampleGrabberFilter = newSampleGrabberFilter;
                    nullRenderer = newNullRenderer;
                    sampleGrabber = newSampleGrabber;
                    mediaControl = newMediaControl;
                    frameFormat = connectedFormat;
                    deviceName = device.Name;
                    connected = true;
                }

                CameraConnectionInfo result = new CameraConnectionInfo();
                result.DeviceName = device.Name;
                result.FormatDescription = string.Format(
                    "{0} × {1}，{2}{3}",
                    connectedFormat.Width,
                    connectedFormat.Height,
                    connectedFormat.Compression,
                    connectedFormat.FramesPerSecond > 0
                        ? string.Format("，{0:0.#} fps", connectedFormat.FramesPerSecond)
                        : string.Empty);
                result.Width = connectedFormat.Width;
                result.Height = connectedFormat.Height;
                result.FramesPerSecond = connectedFormat.FramesPerSecond;
                result.Compression = connectedFormat.Compression;

                AppLog.Info(string.Format(
                    "摄像头已连接：{0}；输出 {1}；选择格式 {2}",
                    device.Name,
                    result.FormatDescription,
                    formatDescription));
                return result;
            }
            catch
            {
                ReleaseComObject(streamConfigObject);
                ReleaseComObject(newMediaControl);
                ReleaseComObject(newSampleGrabber);
                ReleaseComObject(newSampleGrabberFilter);
                ReleaseComObject(newNullRenderer);
                ReleaseComObject(captureBuilder);
                ReleaseComObject(newSourceFilter);
                ReleaseComObject(newGraph);
                throw;
            }
        }

        public CapturedFrame TakeFrame()
        {
            D.ISampleGrabber currentGrabber;
            CameraFrameFormat format;

            lock (stateLock)
            {
                if (!connected)
                {
                    throw new InvalidOperationException("摄像头尚未连接。");
                }
                currentGrabber = sampleGrabber;
                format = frameFormat == null ? null : frameFormat.Clone();
            }

            if (currentGrabber == null || format == null)
            {
                throw new InvalidOperationException("摄像头尚未就绪。");
            }

            int bufferSize = 0;
            int hr = currentGrabber.GetCurrentBuffer(ref bufferSize, IntPtr.Zero);
            if (hr < 0 || bufferSize <= 0 || bufferSize > 256 * 1024 * 1024)
            {
                throw new InvalidOperationException(
                    "尚未收到摄像头画面，请稍候重试。");
            }

            byte[] data = new byte[bufferSize];
            IntPtr nativeBuffer = Marshal.AllocHGlobal(bufferSize);
            try
            {
                hr = currentGrabber.GetCurrentBuffer(ref bufferSize, nativeBuffer);
                CheckHr(hr, "读取摄像头当前画面");
                if (bufferSize <= 0 || bufferSize > data.Length)
                {
                    throw new InvalidOperationException("摄像头返回的画面长度无效。");
                }

                Marshal.Copy(nativeBuffer, data, 0, bufferSize);
                if (bufferSize != data.Length)
                {
                    Array.Resize(ref data, bufferSize);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(nativeBuffer);
            }

            CapturedFrame result = new CapturedFrame();
            result.Data = data;
            result.Format = format;
            result.CapturedAtLocal = NetworkClock.Now;
            return result;
        }

        public void Stop()
        {
            D.IMediaControl oldControl;
            D.ISampleGrabber oldGrabber;
            D.IFilterGraph2 oldGraph;
            D.IBaseFilter oldSource;
            D.IBaseFilter oldGrabberFilter;
            D.IBaseFilter oldNullRenderer;

            lock (stateLock)
            {
                oldControl = mediaControl;
                oldGrabber = sampleGrabber;
                oldGraph = graph;
                oldSource = sourceFilter;
                oldGrabberFilter = sampleGrabberFilter;
                oldNullRenderer = nullRenderer;

                mediaControl = null;
                sampleGrabber = null;
                graph = null;
                sourceFilter = null;
                sampleGrabberFilter = null;
                nullRenderer = null;
                frameFormat = null;
                connected = false;
                deviceName = null;
            }

            if (oldControl != null)
            {
                try
                {
                    oldControl.Stop();
                }
                catch
                {
                }
            }

            ReleaseComObject(oldGrabber);
            ReleaseComObject(oldGrabberFilter);
            ReleaseComObject(oldNullRenderer);
            ReleaseComObject(oldSource);
            ReleaseComObject(oldControl);
            ReleaseComObject(oldGraph);
        }

        public void Dispose()
        {
            Stop();
        }

        private static bool WaitForBufferedFrame(
            D.ISampleGrabber grabber,
            int timeoutMilliseconds)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);
            int lastResult = 0;
            int lastSize = 0;
            while (DateTime.UtcNow < deadline)
            {
                int bufferSize = 0;
                lastResult = grabber.GetCurrentBuffer(ref bufferSize, IntPtr.Zero);
                lastSize = bufferSize;
                if (lastResult >= 0 && bufferSize > 0)
                {
                    return true;
                }
                Thread.Sleep(100);
            }

            AppLog.Info(string.Format(
                "等待相机缓冲超时：GetCurrentBuffer=0x{0:X8}，大小={1}",
                lastResult,
                lastSize));
            return false;
        }

        private static D.IBaseFilter BindSourceFilter(CameraDeviceInfo expected)
        {
            D.DsDevice[] devices = null;
            try
            {
                devices = D.DsDevice.GetDevicesOfCat(D.FilterCategory.VideoInputDevice);
                D.DsDevice selected = null;
                foreach (D.DsDevice device in devices)
                {
                    if (DeviceMatches(expected, device.Name, device.DevicePath))
                    {
                        selected = device;
                        break;
                    }
                }

                if (selected == null)
                {
                    throw new InvalidOperationException(
                        "选中的摄像头当前不可用。请确认 USB 连接后点击“刷新”。");
                }

                object filterObject;
                Guid iid = typeof(D.IBaseFilter).GUID;
                selected.Mon.BindToObject(null, null, ref iid, out filterObject);
                return (D.IBaseFilter)filterObject;
            }
            finally
            {
                if (devices != null)
                {
                    foreach (D.DsDevice device in devices)
                    {
                        device.Dispose();
                    }
                }
            }
        }

        private static bool DeviceMatches(
            CameraDeviceInfo expected,
            string actualName,
            string actualPath)
        {
            if (!string.IsNullOrWhiteSpace(expected.DevicePath)
                && string.Equals(
                    expected.DevicePath,
                    actualPath,
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return string.Equals(
                expected.Name,
                actualName,
                StringComparison.OrdinalIgnoreCase);
        }

        private static void ConfigureMaximumFormat(
            D.ICaptureGraphBuilder2 captureBuilder,
            D.IBaseFilter source,
            out object streamConfigObject,
            out string selectedDescription,
            out CameraFrameFormat selectedFormat)
        {
            streamConfigObject = null;
            List<FormatCandidate> candidates = new List<FormatCandidate>();
            IntPtr streamConfigCaps = IntPtr.Zero;

            try
            {
                object configObject;
                int findResult = captureBuilder.FindInterface(
                    D.PinCategory.Capture,
                    D.MediaType.Video,
                    source,
                    typeof(D.IAMStreamConfig).GUID,
                    out configObject);
                if (findResult < 0 || configObject == null)
                {
                    selectedDescription = "设备默认格式";
                    selectedFormat = new CameraFrameFormat();
                    streamConfigObject = configObject;
                    return;
                }

                streamConfigObject = configObject;
                D.IAMStreamConfig config = (D.IAMStreamConfig)configObject;
                int count;
                int capabilitySize;
                CheckHr(
                    config.GetNumberOfCapabilities(out count, out capabilitySize),
                    "读取相机支持的分辨率");

                if (capabilitySize > 0)
                {
                    streamConfigCaps = Marshal.AllocCoTaskMem(capabilitySize);
                }

                for (int index = 0; index < count; index++)
                {
                    D.AMMediaType mediaType;
                    int result = config.GetStreamCaps(
                        index,
                        out mediaType,
                        streamConfigCaps);
                    if (result < 0 || mediaType.formatPtr == IntPtr.Zero)
                    {
                        if (result >= 0)
                        {
                            D.DsUtils.FreeAMMediaType(mediaType);
                        }
                        continue;
                    }

                    D.VideoInfoHeader videoInfo = (D.VideoInfoHeader)
                        Marshal.PtrToStructure(
                            mediaType.formatPtr,
                            typeof(D.VideoInfoHeader));
                    int width = Math.Abs(videoInfo.BmiHeader.Width);
                    int height = Math.Abs(videoInfo.BmiHeader.Height);
                    if (width <= 0 || height <= 0 || width > 16384 || height > 16384)
                    {
                        D.DsUtils.FreeAMMediaType(mediaType);
                        continue;
                    }

                    FormatCandidate candidate = new FormatCandidate();
                    candidate.MediaType = mediaType;
                    candidate.Subtype = mediaType.subType;
                    candidate.Width = width;
                    candidate.Height = height;
                    candidate.FramesPerSecond = videoInfo.AvgTimePerFrame > 0
                        ? 10000000.0 / videoInfo.AvgTimePerFrame
                        : 0;
                    candidate.CodecName = FormatName(mediaType.subType);
                    candidate.CodecRank = CodecRank(mediaType.subType);
                    candidates.Add(candidate);
                }

                List<FormatCandidate> ordered = candidates
                    .OrderByDescending(delegate(FormatCandidate item)
                    {
                        return (long)item.Width * item.Height;
                    })
                    .ThenByDescending(delegate(FormatCandidate item)
                    {
                        return item.CodecRank;
                    })
                    .ThenByDescending(delegate(FormatCandidate item)
                    {
                        return item.FramesPerSecond;
                    })
                    .ToList();

                foreach (FormatCandidate candidate in ordered)
                {
                    if (config.SetFormat(candidate.MediaType) < 0)
                    {
                        continue;
                    }

                    selectedDescription = string.Format(
                        "{0} × {1} {2}",
                        candidate.Width,
                        candidate.Height,
                        candidate.CodecName);
                    selectedFormat = new CameraFrameFormat();
                    selectedFormat.Subtype = candidate.Subtype;
                    selectedFormat.Width = candidate.Width;
                    selectedFormat.Height = candidate.Height;
                    selectedFormat.FramesPerSecond = candidate.FramesPerSecond;
                    selectedFormat.Compression = candidate.CodecName;
                    AppLog.Info("相机格式已设置：" + selectedDescription);
                    return;
                }

                throw new InvalidOperationException(
                    "摄像头没有可用的视频输出格式。");
            }
            finally
            {
                foreach (FormatCandidate candidate in candidates)
                {
                    D.DsUtils.FreeAMMediaType(candidate.MediaType);
                }
                if (streamConfigCaps != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(streamConfigCaps);
                }
            }
        }

        private static CameraFrameFormat ReadFrameFormat(D.AMMediaType mediaType)
        {
            if (mediaType.formatPtr == IntPtr.Zero)
            {
                throw new InvalidOperationException("摄像头没有返回视频格式信息。");
            }

            D.VideoInfoHeader videoInfo = (D.VideoInfoHeader)
                Marshal.PtrToStructure(
                    mediaType.formatPtr,
                    typeof(D.VideoInfoHeader));
            int width = Math.Abs(videoInfo.BmiHeader.Width);
            int height = Math.Abs(videoInfo.BmiHeader.Height);

            CameraFrameFormat format = new CameraFrameFormat();
            format.Subtype = mediaType.subType;
            format.Width = width;
            format.Height = height;
            format.BitCount = Math.Max(0, (int)videoInfo.BmiHeader.BitCount);
            format.ImageSize = videoInfo.BmiHeader.ImageSize;
            format.BottomUp = videoInfo.BmiHeader.Height > 0;
            format.FramesPerSecond = videoInfo.AvgTimePerFrame > 0
                ? 10000000.0 / videoInfo.AvgTimePerFrame
                : 0;
            format.Compression = FormatName(mediaType.subType);
            format.Stride = CalculateStride(format);
            return format;
        }

        private static int CalculateStride(CameraFrameFormat format)
        {
            if (format.BitCount > 0)
            {
                return ((format.Width * format.BitCount + 31) / 32) * 4;
            }
            return format.Width * 2;
        }

        private static int CodecRank(Guid subtype)
        {
            if (subtype == DirectShowGuids.MediaSubtypeMjpg)
            {
                return 40;
            }
            if (subtype == DirectShowGuids.MediaSubtypeRgb24)
            {
                return 35;
            }
            if (subtype == DirectShowGuids.MediaSubtypeRgb32)
            {
                return 34;
            }
            if (subtype == DirectShowGuids.MediaSubtypeYuy2)
            {
                return 25;
            }
            if (subtype == DirectShowGuids.MediaSubtypeUyvy)
            {
                return 20;
            }
            if (subtype == DirectShowGuids.MediaSubtypeNv12)
            {
                return 18;
            }
            return 10;
        }

        private static string FormatName(Guid subtype)
        {
            if (subtype == DirectShowGuids.MediaSubtypeMjpg)
            {
                return "MJPEG";
            }
            if (subtype == DirectShowGuids.MediaSubtypeRgb24)
            {
                return "RGB24";
            }
            if (subtype == DirectShowGuids.MediaSubtypeRgb32)
            {
                return "RGB32";
            }
            if (subtype == DirectShowGuids.MediaSubtypeYuy2)
            {
                return "YUY2";
            }
            if (subtype == DirectShowGuids.MediaSubtypeUyvy)
            {
                return "UYVY";
            }
            if (subtype == DirectShowGuids.MediaSubtypeNv12)
            {
                return "NV12";
            }
            if (subtype == DirectShowGuids.MediaSubtypeYv12)
            {
                return "YV12";
            }

            byte[] bytes = subtype.ToByteArray();
            if (bytes.Length >= 4
                && bytes[0] >= 32 && bytes[0] <= 126
                && bytes[1] >= 32 && bytes[1] <= 126
                && bytes[2] >= 32 && bytes[2] <= 126
                && bytes[3] >= 32 && bytes[3] <= 126)
            {
                return new string(new[]
                {
                    (char)bytes[0],
                    (char)bytes[1],
                    (char)bytes[2],
                    (char)bytes[3]
                });
            }

            return "视频";
        }

        private static void CheckHr(int hr, string operation)
        {
            if (hr < 0)
            {
                string errorText;
                try
                {
                    errorText = D.DsError.GetErrorText(hr);
                }
                catch
                {
                    errorText = Marshal.GetExceptionForHR(hr).Message;
                }

                throw new InvalidOperationException(string.Format(
                    "{0}失败：0x{1:X8} {2}",
                    operation,
                    hr,
                    errorText));
            }
        }

        private static void ReleaseComObject(object value)
        {
            if (value == null)
            {
                return;
            }

            try
            {
                if (Marshal.IsComObject(value))
                {
                    Marshal.ReleaseComObject(value);
                }
            }
            catch
            {
            }
        }

        private sealed class FormatCandidate
        {
            public D.AMMediaType MediaType;
            public Guid Subtype;
            public int Width;
            public int Height;
            public double FramesPerSecond;
            public int CodecRank;
            public string CodecName;
        }

    }

    internal static class DirectShowGuids
    {
        public static readonly Guid MediaSubtypeMjpg = D.MediaSubType.MJPG;
        public static readonly Guid MediaSubtypeRgb24 = D.MediaSubType.RGB24;
        public static readonly Guid MediaSubtypeRgb32 = D.MediaSubType.RGB32;
        public static readonly Guid MediaSubtypeYuy2 = D.MediaSubType.YUY2;
        public static readonly Guid MediaSubtypeUyvy = D.MediaSubType.UYVY;
        public static readonly Guid MediaSubtypeNv12 = D.MediaSubType.NV12;
        public static readonly Guid MediaSubtypeYv12 = D.MediaSubType.YV12;
    }
}

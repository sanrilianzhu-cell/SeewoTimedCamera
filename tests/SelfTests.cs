using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace SeewoTimedCamera.Tests
{
    internal static class SelfTests
    {
        private static int failures;

        [STAThread]
        private static int Main()
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Console.WriteLine("希沃定时拍照 - 自测");
            Console.WriteLine("====================");

            Run("设置 XML 保存与读取", TestSettings);
            Run("开机启动注册表项", TestAutoStart);
            Run("MJPEG 原生帧保存与时间文件名", TestMjpegSave);
            Run("YUY2 原始帧转 JPEG", TestYuy2Save);
            Run("YUY2 红蓝颜色通道顺序", TestYuy2ColorOrder);
            Run("多摄像头严格绑定策略", TestCameraSelectionPolicy);
            Run("DirectShow 摄像头枚举", TestCameraEnumeration);
            Run("网络时间查询", TestNetworkTime);

            Console.WriteLine("====================");
            if (failures == 0)
            {
                Console.WriteLine("全部非硬件测试通过。");
                return 0;
            }

            Console.WriteLine("{0} 项测试失败。", failures);
            return 1;
        }

        private static void Run(string name, Action test)
        {
            try
            {
                test();
                Console.WriteLine("[PASS] " + name);
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine("[FAIL] " + name);
                Console.WriteLine("       " + ex.Message);
            }
        }

        private static void TestSettings()
        {
            string directory = CreateTestDirectory();
            string settingsPath = Path.Combine(directory, "settings.xml");
            try
            {
                AppSettings expected = new AppSettings();
                expected.CameraName = "测试摄像头";
                expected.CameraPath = @"\\?\usb#test";
                expected.SavePath = Path.Combine(Path.GetTempPath(), "SeewoCameraSavedPhotos");
                expected.IntervalValue = 7;
                expected.IntervalUnit = "小时";
                expected.AutoCaptureOnLaunch = false;
                expected.RunAtWindowsStartup = false;
                expected.StartMinimizedAtWindowsStartup = false;
                SettingsStore.Save(expected, settingsPath);

                AppSettings actual = SettingsStore.Load(settingsPath);
                Assert(actual.CameraName == expected.CameraName, "摄像头名称未正确保存");
                Assert(actual.CameraPath == expected.CameraPath, "摄像头路径未正确保存");
                Assert(actual.SavePath == expected.SavePath, "保存路径未正确保存");
                Assert(actual.IntervalValue == 7, "间隔数值未正确保存");
                Assert(actual.IntervalUnit == "小时", "间隔单位未正确保存");
                Assert(!actual.AutoCaptureOnLaunch, "自动拍照设置未正确保存");
                Assert(actual.GetIntervalSeconds() == 7L * 60L * 60L, "间隔秒数换算错误");
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        private static void TestAutoStart()
        {
            const string runKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
            const string valueName = "SeewoTimedCamera";
            object previous;
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(runKeyPath))
            {
                previous = key.GetValue(valueName);
            }

            try
            {
                string fakeExe = @"C:\Program Files\Seewo Camera\Camera.exe";
                AutoStartManager.Enable(fakeExe);
                Assert(AutoStartManager.IsEnabled(), "启动项没有创建");
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(runKeyPath))
                {
                    string command = key.GetValue(valueName) as string;
                    Assert(
                        command == "\"" + fakeExe + "\" --autostart",
                        "启动命令格式错误：" + command);
                }
            }
            finally
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(runKeyPath))
                {
                    if (previous == null)
                    {
                        key.DeleteValue(valueName, false);
                    }
                    else
                    {
                        key.SetValue(valueName, previous, RegistryValueKind.String);
                    }
                }
            }
        }

        private static void TestMjpegSave()
        {
            string directory = CreateTestDirectory();
            try
            {
                byte[] jpeg;
                using (Bitmap bitmap = new Bitmap(48, 32))
                using (MemoryStream stream = new MemoryStream())
                {
                    using (Graphics graphics = Graphics.FromImage(bitmap))
                    {
                        graphics.Clear(Color.Teal);
                    }
                    bitmap.Save(stream, ImageFormat.Jpeg);
                    jpeg = stream.ToArray();
                }

                CameraFrameFormat format = new CameraFrameFormat();
                format.Subtype = DirectShowGuids.MediaSubtypeMjpg;
                format.Width = 48;
                format.Height = 32;
                format.Compression = "MJPEG";

                CapturedFrame frame = new CapturedFrame();
                frame.Data = jpeg;
                frame.Format = format;
                string path = SnapshotWriter.Save(frame, directory);
                Assert(File.Exists(path), "MJPEG 照片没有保存");
                Assert(
                    Regex.IsMatch(
                        Path.GetFileName(path),
                        @"^\d{14}(_\d+)?\.jpg$"),
                    "文件名不符合 yyyyMMddHHmmss 规则：" + Path.GetFileName(path));
                AssertTimestampFileName(path);

                using (Image image = Image.FromFile(path))
                {
                    Assert(image.Width == 48 && image.Height == 32, "MJPEG 尺寸发生变化");
                }
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        private static void TestYuy2Save()
        {
            string directory = CreateTestDirectory();
            try
            {
                int width = 32;
                int height = 24;
                int stride = width * 2;
                byte[] data = new byte[stride * height];
                for (int index = 0; index < data.Length; index += 4)
                {
                    data[index] = 128;
                    data[index + 1] = 128;
                    data[index + 2] = 128;
                    data[index + 3] = 128;
                }

                CameraFrameFormat format = new CameraFrameFormat();
                format.Subtype = DirectShowGuids.MediaSubtypeYuy2;
                format.Width = width;
                format.Height = height;
                format.Stride = stride;
                format.BitCount = 16;
                format.BottomUp = true;
                format.Compression = "YUY2";

                CapturedFrame frame = new CapturedFrame();
                frame.Data = data;
                frame.Format = format;
                string path = SnapshotWriter.Save(frame, directory);

                using (Image image = Image.FromFile(path))
                {
                    Assert(
                        image.Width == width && image.Height == height,
                        "YUY2 转换后的尺寸错误");
                }
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        private static void TestCameraEnumeration()
        {
            var devices = CameraCapture.GetDevices();
            Assert(devices != null, "摄像头枚举返回 null");
            Console.WriteLine(
                "       当前检测到 {0} 个 DirectShow 摄像头",
                devices.Count);
            foreach (CameraDeviceInfo device in devices)
            {
                Console.WriteLine("       - " + device.Name);
            }
        }

        private static void TestCameraSelectionPolicy()
        {
            CameraDeviceInfo topCamera = new CameraDeviceInfo();
            topCamera.Name = "顶置摄像头";
            topCamera.DevicePath = @"@device:pnp:\\?\usb#top";

            CameraDeviceInfo projectionCamera = new CameraDeviceInfo();
            projectionCamera.Name = "投影展台摄像头";
            projectionCamera.DevicePath = @"@device:pnp:\\?\usb#projection";

            List<CameraDeviceInfo> cameras = new List<CameraDeviceInfo>();
            cameras.Add(topCamera);
            cameras.Add(projectionCamera);

            CameraDeviceInfo selected = CameraSelectionPolicy.Select(
                cameras,
                topCamera.DevicePath,
                "");
            Assert(object.ReferenceEquals(selected, topCamera), "未按硬件路径选中已配置摄像头");

            selected = CameraSelectionPolicy.Select(
                cameras,
                @"@device:pnp:\\?\usb#disconnected",
                "");
            Assert(selected == null, "原摄像头缺失时错误切换到了另一台摄像头");

            selected = CameraSelectionPolicy.Select(
                cameras,
                "",
                projectionCamera.Name);
            Assert(
                object.ReferenceEquals(selected, projectionCamera),
                "旧设置中的唯一设备名称未正确匹配");

            CameraDeviceInfo duplicateName = new CameraDeviceInfo();
            duplicateName.Name = projectionCamera.Name;
            duplicateName.DevicePath = @"@device:pnp:\\?\usb#duplicate";
            cameras.Add(duplicateName);
            selected = CameraSelectionPolicy.Select(cameras, "", projectionCamera.Name);
            Assert(selected == null, "同名摄像头产生歧义时不应自动选择");

            selected = CameraSelectionPolicy.Select(cameras, "", "");
            Assert(selected == null, "多摄像头首次运行时不应自动猜测");
        }

        private static void TestYuy2ColorOrder()
        {
            string directory = CreateTestDirectory();
            try
            {
                int width = 2;
                int height = 2;
                int stride = 4;
                byte[] data = new byte[stride * height];
                for (int row = 0; row < height; row++)
                {
                    int offset = row * stride;
                    // Limited-range BT.601 red: Y=76, U=85, V=255.
                    data[offset] = 76;
                    data[offset + 1] = 85;
                    data[offset + 2] = 76;
                    data[offset + 3] = 255;
                }

                CameraFrameFormat format = new CameraFrameFormat();
                format.Subtype = DirectShowGuids.MediaSubtypeYuy2;
                format.Width = width;
                format.Height = height;
                format.Stride = stride;
                format.BitCount = 16;
                format.Compression = "YUY2";

                CapturedFrame frame = new CapturedFrame();
                frame.Data = data;
                frame.Format = format;
                string path = SnapshotWriter.Save(frame, directory);

                using (Bitmap image = new Bitmap(path))
                {
                    Color color = image.GetPixel(0, 0);
                    Assert(color.R > 200, "红色通道未正确恢复");
                    Assert(color.G < 35, "红色像素绿色分量异常");
                    Assert(color.B < 35, "红色像素蓝色分量异常");
                }
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        private static void TestNetworkTime()
        {
            TimeSyncResult result = NetworkTimeSync.Synchronize();
            Assert(result != null, "校时没有返回结果");
            Assert(!string.IsNullOrWhiteSpace(result.Message), "校时没有返回状态说明");
            Console.WriteLine("       " + result.Message);
            if (!result.Verified)
            {
                Console.WriteLine("       [WARN] 当前网络无法完成校时，但降级逻辑正常。");
            }
        }

        private static void AssertTimestampFileName(string path)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            if (name.Length > 14)
            {
                name = name.Substring(0, 14);
            }

            DateTime captured;
            bool parsed = DateTime.TryParseExact(
                name,
                "yyyyMMddHHmmss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out captured);
            Assert(parsed, "时间文件名无法解析");
            TimeSpan delta = (DateTime.Now - captured).Duration();
            Assert(delta < TimeSpan.FromMinutes(5), "时间文件名与本机时间偏差过大");
        }

        private static string CreateTestDirectory()
        {
            string path = Path.Combine(
                Path.GetTempPath(),
                "SeewoCameraTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }
    }
}

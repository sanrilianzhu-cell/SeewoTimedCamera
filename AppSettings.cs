using System;
using System.IO;
using System.Xml.Serialization;

namespace SeewoTimedCamera
{
    [XmlRoot("SeewoTimedCameraSettings")]
    public sealed class AppSettings
    {
        public string CameraName { get; set; }
        public string CameraPath { get; set; }
        public string SavePath { get; set; }
        public int IntervalValue { get; set; }
        public string IntervalUnit { get; set; }
        public bool AutoCaptureOnLaunch { get; set; }
        public bool RunAtWindowsStartup { get; set; }
        public bool StartMinimizedAtWindowsStartup { get; set; }

        public AppSettings()
        {
            CameraName = string.Empty;
            CameraPath = string.Empty;
            SavePath = AppPaths.DefaultPhotoDirectory;
            IntervalValue = 10;
            IntervalUnit = "分钟";
            AutoCaptureOnLaunch = true;
            RunAtWindowsStartup = true;
            StartMinimizedAtWindowsStartup = true;
        }

        public void Normalize()
        {
            if (string.IsNullOrWhiteSpace(SavePath))
            {
                SavePath = AppPaths.DefaultPhotoDirectory;
            }

            if (IntervalValue < 1)
            {
                IntervalValue = 10;
            }

            if (!IsKnownUnit(IntervalUnit))
            {
                IntervalUnit = "分钟";
            }

            long seconds = GetIntervalSeconds();
            if (seconds < 1)
            {
                IntervalValue = 1;
                IntervalUnit = "秒";
            }
            else if (seconds > 365L * 24L * 60L * 60L)
            {
                IntervalValue = 1;
                IntervalUnit = "天";
            }

            if (CameraName == null)
            {
                CameraName = string.Empty;
            }

            if (CameraPath == null)
            {
                CameraPath = string.Empty;
            }
        }

        public long GetIntervalSeconds()
        {
            long multiplier;
            switch (IntervalUnit)
            {
                case "秒":
                    multiplier = 1L;
                    break;
                case "小时":
                    multiplier = 60L * 60L;
                    break;
                case "天":
                    multiplier = 24L * 60L * 60L;
                    break;
                default:
                    multiplier = 60L;
                    break;
            }

            try
            {
                return checked((long)IntervalValue * multiplier);
            }
            catch (OverflowException)
            {
                return long.MaxValue;
            }
        }

        public string GetIntervalDescription()
        {
            return string.Format("每 {0} {1}", IntervalValue, IntervalUnit);
        }

        private static bool IsKnownUnit(string unit)
        {
            return unit == "秒" || unit == "分钟" || unit == "小时" || unit == "天";
        }
    }

    public static class SettingsStore
    {
        public static AppSettings Load()
        {
            return Load(AppPaths.SettingsFile);
        }

        public static AppSettings Load(string filePath)
        {
            try
            {
                if (!File.Exists(filePath))
                {
                    return new AppSettings();
                }

                using (FileStream stream = File.OpenRead(filePath))
                {
                    XmlSerializer serializer = new XmlSerializer(typeof(AppSettings));
                    AppSettings settings = serializer.Deserialize(stream) as AppSettings;
                    if (settings == null)
                    {
                        return new AppSettings();
                    }

                    settings.Normalize();
                    return settings;
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("读取设置失败，将使用默认设置", ex);
                return new AppSettings();
            }
        }

        public static void Save(AppSettings settings)
        {
            Save(settings, AppPaths.SettingsFile);
        }

        public static void Save(AppSettings settings, string filePath)
        {
            if (settings == null)
            {
                throw new ArgumentNullException("settings");
            }
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("设置文件路径不能为空。", "filePath");
            }

            settings.Normalize();
            string directory = Path.GetDirectoryName(Path.GetFullPath(filePath));
            Directory.CreateDirectory(directory);

            string temporaryFile = filePath + ".tmp";
            string backupFile = filePath + ".bak";

            try
            {
                using (FileStream stream = new FileStream(
                    temporaryFile,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None))
                {
                    XmlSerializer serializer = new XmlSerializer(typeof(AppSettings));
                    serializer.Serialize(stream, settings);
                    stream.Flush(true);
                }

                if (File.Exists(filePath))
                {
                    File.Replace(temporaryFile, filePath, backupFile, true);
                }
                else
                {
                    File.Move(temporaryFile, filePath);
                }
            }
            finally
            {
                if (File.Exists(temporaryFile))
                {
                    try
                    {
                        File.Delete(temporaryFile);
                    }
                    catch
                    {
                    }
                }
            }
        }
    }
}

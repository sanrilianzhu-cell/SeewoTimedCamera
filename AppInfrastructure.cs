using System;
using System.IO;

namespace SeewoTimedCamera
{
    internal static class AppPaths
    {
        public static string DataDirectory
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "SeewoTimedCamera");
            }
        }

        public static string SettingsFile
        {
            get { return Path.Combine(DataDirectory, "settings.xml"); }
        }

        public static string LogFile
        {
            get { return Path.Combine(DataDirectory, "camera.log"); }
        }

        public static string DefaultPhotoDirectory
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                    "希沃定时拍照");
            }
        }
    }

    internal static class AppLog
    {
        private static readonly object LogLock = new object();

        public static void Info(string message)
        {
            Write("INFO", message, null);
        }

        public static void Error(string message, Exception exception)
        {
            Write("ERROR", message, exception);
        }

        private static void Write(string level, string message, Exception exception)
        {
            try
            {
                lock (LogLock)
                {
                    Directory.CreateDirectory(AppPaths.DataDirectory);
                    FileInfo log = new FileInfo(AppPaths.LogFile);
                    if (log.Exists && log.Length > 2 * 1024 * 1024)
                    {
                        string oldLog = AppPaths.LogFile + ".old";
                        if (File.Exists(oldLog))
                        {
                            File.Delete(oldLog);
                        }
                        File.Move(AppPaths.LogFile, oldLog);
                    }

                    using (StreamWriter writer = new StreamWriter(
                        AppPaths.LogFile,
                        true,
                        new System.Text.UTF8Encoding(false)))
                    {
                        writer.WriteLine(
                            "{0:yyyy-MM-dd HH:mm:ss.fff} [{1}] {2}",
                            DateTime.Now,
                            level,
                            message);
                        if (exception != null)
                        {
                            writer.WriteLine(exception);
                        }
                    }
                }
            }
            catch
            {
                // Logging must never terminate the camera application.
            }
        }
    }
}

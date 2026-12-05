using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading.Tasks;

namespace SeewoTimedCamera
{
    public sealed class TimeSyncResult
    {
        public bool Verified { get; set; }
        public TimeSpan Offset { get; set; }
        public string Server { get; set; }
        public string Message { get; set; }
        public double RoundTripMilliseconds { get; set; }
        public bool SystemClockChanged { get; set; }
        public DateTime CheckedAtUtc { get; set; }
    }

    public static class NetworkClock
    {
        private static readonly object ClockLock = new object();
        private static bool verified;
        private static TimeSpan offset;
        private static string server;
        private static DateTime lastVerifiedUtc;

        public static bool IsVerified
        {
            get
            {
                lock (ClockLock)
                {
                    return verified;
                }
            }
        }

        public static string Server
        {
            get
            {
                lock (ClockLock)
                {
                    return server;
                }
            }
        }

        public static DateTime LastVerifiedLocal
        {
            get
            {
                lock (ClockLock)
                {
                    if (!verified)
                    {
                        return DateTime.MinValue;
                    }

                    return TimeZoneInfo.ConvertTimeFromUtc(
                        DateTime.SpecifyKind(lastVerifiedUtc, DateTimeKind.Utc),
                        TimeZoneInfo.Local);
                }
            }
        }

        public static DateTime UtcNow
        {
            get
            {
                lock (ClockLock)
                {
                    DateTime current = DateTime.UtcNow;
                    if (!verified)
                    {
                        return current;
                    }

                    return DateTime.SpecifyKind(current.Add(offset), DateTimeKind.Utc);
                }
            }
        }

        public static DateTime Now
        {
            get
            {
                DateTime utc = UtcNow;
                return TimeZoneInfo.ConvertTimeFromUtc(utc, TimeZoneInfo.Local);
            }
        }

        public static void Apply(TimeSyncResult result)
        {
            if (result == null || !result.Verified)
            {
                return;
            }

            lock (ClockLock)
            {
                verified = true;
                offset = result.Offset;
                server = result.Server;
                lastVerifiedUtc = result.CheckedAtUtc;
            }
        }

        public static string DescribeCurrentTime()
        {
            string suffix = IsVerified ? "（网络时间）" : "（本机时间）";
            return NetworkClock.Now.ToString("yyyy年MM月dd日 HH:mm:ss", CultureInfo.InvariantCulture)
                + suffix;
        }
    }

    public static class NetworkTimeSync
    {
        private const double ChangeThresholdSeconds = 2.0;
        private static readonly string[] NtpServers =
        {
            "ntp.aliyun.com",
            "time.windows.com",
            "cn.pool.ntp.org",
            "time.cloudflare.com"
        };

        private static readonly string[] HttpTimeEndpoints =
        {
            "http://www.msftconnecttest.com/connecttest.txt",
            "http://www.baidu.com"
        };

        public static Task<TimeSyncResult> SynchronizeAsync()
        {
            return Task.Run(delegate
            {
                return Synchronize();
            });
        }

        public static TimeSyncResult Synchronize()
        {
            TimeSyncAttempt best = QueryNtpServers();
            if (best == null)
            {
                best = QueryHttpEndpoints();
            }

            if (best == null)
            {
                TimeSyncResult failed = new TimeSyncResult();
                failed.Verified = false;
                failed.CheckedAtUtc = DateTime.UtcNow;
                failed.Message = "联网校时失败，将继续使用 Windows 本机时间。请检查网络或防火墙是否允许 NTP（UDP 123）及 HTTP。";
                AppLog.Info("联网校时失败");
                return failed;
            }

            TimeSyncResult result = new TimeSyncResult();
            result.Verified = true;
            result.Offset = best.Offset;
            result.Server = best.Server;
            result.RoundTripMilliseconds = best.RoundTripMilliseconds;
            result.CheckedAtUtc = DateTime.UtcNow;

            bool canChangeSystemTime = IsAdministrator();
            if (canChangeSystemTime && Math.Abs(result.Offset.TotalSeconds) > ChangeThresholdSeconds)
            {
                DateTime correctedUtc = DateTime.SpecifyKind(
                    DateTime.UtcNow.Add(result.Offset),
                    DateTimeKind.Utc);
                string error;
                if (TrySetSystemTime(correctedUtc, out error))
                {
                    result.Offset = correctedUtc - DateTime.UtcNow;
                    result.SystemClockChanged = true;
                }
                else
                {
                    AppLog.Info("Windows 时间同步失败：" + error);
                }
            }

            NetworkClock.Apply(result);

            if (result.SystemClockChanged)
            {
                result.Message = string.Format(
                    "校时成功，已同步 Windows 时间；偏差 {0:0.0} 秒，服务器 {1}。",
                    best.Offset.TotalSeconds,
                    result.Server);
            }
            else if (Math.Abs(result.Offset.TotalSeconds) <= ChangeThresholdSeconds)
            {
                result.Message = string.Format(
                    "校时成功，本机时间准确；偏差 {0:0.00} 秒，服务器 {1}。",
                    result.Offset.TotalSeconds,
                    result.Server);
            }
            else
            {
                result.Message = string.Format(
                    "已使用网络时间校正照片文件名；Windows 时间偏差 {0:0.0} 秒，未修改系统时间。",
                    result.Offset.TotalSeconds);
            }

            AppLog.Info(result.Message);
            return result;
        }

        private static TimeSyncAttempt QueryNtpServers()
        {
            List<Task<TimeSyncAttempt>> tasks = new List<Task<TimeSyncAttempt>>();
            foreach (string server in NtpServers)
            {
                string capturedServer = server;
                tasks.Add(Task.Run(delegate
                {
                    return TryNtp(capturedServer);
                }));
            }

            try
            {
                Task.WaitAll(tasks.ToArray(), 3800);
            }
            catch (AggregateException ex)
            {
                AppLog.Error("并行 NTP 校时出现异常", ex.Flatten());
            }

            List<TimeSyncAttempt> successes = new List<TimeSyncAttempt>();
            foreach (Task<TimeSyncAttempt> task in tasks)
            {
                if (task.Status != TaskStatus.RanToCompletion || task.Result == null)
                {
                    continue;
                }

                successes.Add(task.Result);
            }

            if (successes.Count == 0)
            {
                return null;
            }

            return successes
                .OrderBy(delegate(TimeSyncAttempt item)
                {
                    return item.RoundTripMilliseconds;
                })
                .First();
        }

        private static TimeSyncAttempt QueryHttpEndpoints()
        {
            List<Task<TimeSyncAttempt>> tasks = new List<Task<TimeSyncAttempt>>();
            foreach (string endpoint in HttpTimeEndpoints)
            {
                string capturedEndpoint = endpoint;
                tasks.Add(Task.Run(delegate
                {
                    return TryHttp(capturedEndpoint);
                }));
            }

            try
            {
                Task.WaitAll(tasks.ToArray(), 3200);
            }
            catch (AggregateException ex)
            {
                AppLog.Error("并行 HTTP 校时出现异常", ex.Flatten());
            }

            foreach (Task<TimeSyncAttempt> task in tasks)
            {
                if (task.Status == TaskStatus.RanToCompletion && task.Result != null)
                {
                    return task.Result;
                }
            }

            return null;
        }

        private static TimeSyncAttempt TryNtp(string server)
        {
            try
            {
                byte[] request = new byte[48];
                request[0] = 0x1B; // LI = 0, version = 3, mode = client.
                DateTime t1 = DateTime.UtcNow;
                WriteNtpTimestamp(request, 40, t1);

                using (UdpClient client = new UdpClient())
                {
                    client.Client.ReceiveTimeout = 2300;
                    client.Client.SendTimeout = 2300;
                    client.Connect(server, 123);
                    client.Send(request, request.Length);

                    IPEndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                    byte[] response = client.Receive(ref remote);
                    DateTime t4 = DateTime.UtcNow;

                    if (response == null || response.Length < 48)
                    {
                        return null;
                    }

                    int mode = response[0] & 0x07;
                    int stratum = response[1];
                    if (mode != 4 || stratum == 0 || stratum > 15)
                    {
                        return null;
                    }

                    DateTime t2 = ReadNtpTimestamp(response, 32);
                    DateTime t3 = ReadNtpTimestamp(response, 40);
                    DateTime echoedT1 = ReadNtpTimestamp(response, 24);

                    if (t2.Year < 2000 || t3.Year < 2000)
                    {
                        return null;
                    }

                    if (Math.Abs((echoedT1 - t1).TotalSeconds) > 1.5)
                    {
                        return null;
                    }

                    TimeSpan offset = TimeSpan.FromTicks(
                        ((t2.Ticks - t1.Ticks) + (t3.Ticks - t4.Ticks)) / 2);
                    TimeSpan roundTrip = (t4 - t1) - (t3 - t2);

                    TimeSyncAttempt attempt = new TimeSyncAttempt();
                    attempt.Server = server + " (NTP)";
                    attempt.Offset = offset;
                    attempt.RoundTripMilliseconds = Math.Max(0, roundTrip.TotalMilliseconds);
                    return attempt;
                }
            }
            catch (Exception ex)
            {
                AppLog.Info("NTP 服务器 " + server + " 校时失败：" + ex.Message);
                return null;
            }
        }

        private static TimeSyncAttempt TryHttp(string endpoint)
        {
            try
            {
                DateTime t1 = DateTime.UtcNow;
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(endpoint);
                request.Method = "HEAD";
                request.Timeout = 2400;
                request.ReadWriteTimeout = 2400;
                request.AllowAutoRedirect = true;
                request.UserAgent = "SeewoTimedCamera/1.0";

                using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                {
                    DateTime t4 = DateTime.UtcNow;
                    string dateHeader = response.Headers["Date"];
                    if (string.IsNullOrWhiteSpace(dateHeader))
                    {
                        return null;
                    }

                    DateTimeOffset serverDate;
                    if (!DateTimeOffset.TryParse(
                        dateHeader,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal,
                        out serverDate))
                    {
                        return null;
                    }

                    TimeSyncAttempt attempt = new TimeSyncAttempt();
                    attempt.Server = endpoint + " (HTTP Date)";
                    attempt.Offset = serverDate.UtcDateTime.Add(
                        TimeSpan.FromTicks((t4 - t1).Ticks / 2)) - t4;
                    attempt.RoundTripMilliseconds = Math.Max(0, (t4 - t1).TotalMilliseconds);
                    return attempt;
                }
            }
            catch (Exception ex)
            {
                AppLog.Info("HTTP 时间服务器 " + endpoint + " 校时失败：" + ex.Message);
                return null;
            }
        }

        private static void WriteNtpTimestamp(byte[] buffer, int offset, DateTime utc)
        {
            DateTime epoch = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            TimeSpan elapsed = utc.ToUniversalTime() - epoch;
            ulong seconds = (ulong)elapsed.TotalSeconds;
            ulong fraction = (ulong)(
                (elapsed.Ticks % TimeSpan.TicksPerSecond)
                * 4294967296.0
                / TimeSpan.TicksPerSecond);

            WriteBigEndianUInt32(buffer, offset, (uint)seconds);
            WriteBigEndianUInt32(buffer, offset + 4, (uint)fraction);
        }

        private static DateTime ReadNtpTimestamp(byte[] buffer, int offset)
        {
            uint secondsField = ReadBigEndianUInt32(buffer, offset);
            uint fraction = ReadBigEndianUInt32(buffer, offset + 4);
            long seconds = secondsField;

            // NTP uses 32-bit seconds and enters a new era in 2036.
            if ((secondsField & 0x80000000U) == 0)
            {
                seconds += 4294967296L;
            }

            long ticks = checked(
                seconds * TimeSpan.TicksPerSecond
                + ((long)fraction * TimeSpan.TicksPerSecond >> 32));
            DateTime epoch = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            try
            {
                return epoch.AddTicks(ticks);
            }
            catch (ArgumentOutOfRangeException)
            {
                return DateTime.MinValue;
            }
        }

        private static uint ReadBigEndianUInt32(byte[] buffer, int offset)
        {
            return ((uint)buffer[offset] << 24)
                | ((uint)buffer[offset + 1] << 16)
                | ((uint)buffer[offset + 2] << 8)
                | buffer[offset + 3];
        }

        private static void WriteBigEndianUInt32(byte[] buffer, int offset, uint value)
        {
            buffer[offset] = (byte)(value >> 24);
            buffer[offset + 1] = (byte)(value >> 16);
            buffer[offset + 2] = (byte)(value >> 8);
            buffer[offset + 3] = (byte)value;
        }

        private static bool IsAdministrator()
        {
            try
            {
                using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                {
                    WindowsPrincipal principal = new WindowsPrincipal(identity);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool TrySetSystemTime(DateTime utc, out string error)
        {
            error = null;
            IntPtr token = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(
                    GetCurrentProcess(),
                    TokenAdjustPrivileges | TokenQuery,
                    out token))
                {
                    error = "OpenProcessToken 失败，错误码 " + Marshal.GetLastWin32Error();
                    return false;
                }

                Luid luid;
                if (!LookupPrivilegeValue(null, "SeSystemtimePrivilege", out luid))
                {
                    error = "LookupPrivilegeValue 失败，错误码 " + Marshal.GetLastWin32Error();
                    return false;
                }

                TokenPrivileges privileges = new TokenPrivileges();
                privileges.PrivilegeCount = 1;
                privileges.Luid = luid;
                privileges.Attributes = SePrivilegeEnabled;

                if (!AdjustTokenPrivileges(
                    token,
                    false,
                    ref privileges,
                    0,
                    IntPtr.Zero,
                    IntPtr.Zero)
                    || Marshal.GetLastWin32Error() != 0)
                {
                    error = "启用系统时间权限失败，错误码 " + Marshal.GetLastWin32Error();
                    return false;
                }

                SystemTime systemTime = new SystemTime();
                systemTime.Year = (ushort)utc.Year;
                systemTime.Month = (ushort)utc.Month;
                systemTime.DayOfWeek = (ushort)utc.DayOfWeek;
                systemTime.Day = (ushort)utc.Day;
                systemTime.Hour = (ushort)utc.Hour;
                systemTime.Minute = (ushort)utc.Minute;
                systemTime.Second = (ushort)utc.Second;
                systemTime.Milliseconds = (ushort)utc.Millisecond;

                if (!SetSystemTime(ref systemTime))
                {
                    error = "SetSystemTime 失败，错误码 " + Marshal.GetLastWin32Error();
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (token != IntPtr.Zero)
                {
                    CloseHandle(token);
                }
            }
        }

        private sealed class TimeSyncAttempt
        {
            public string Server { get; set; }
            public TimeSpan Offset { get; set; }
            public double RoundTripMilliseconds { get; set; }
        }

        private const int TokenAdjustPrivileges = 0x0020;
        private const int TokenQuery = 0x0008;
        private const uint SePrivilegeEnabled = 0x00000002;

        [StructLayout(LayoutKind.Sequential)]
        private struct Luid
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TokenPrivileges
        {
            public uint PrivilegeCount;
            public Luid Luid;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SystemTime
        {
            public ushort Year;
            public ushort Month;
            public ushort DayOfWeek;
            public ushort Day;
            public ushort Hour;
            public ushort Minute;
            public ushort Second;
            public ushort Milliseconds;
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenProcessToken(
            IntPtr processHandle,
            int desiredAccess,
            out IntPtr tokenHandle);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool LookupPrivilegeValue(
            string systemName,
            string name,
            out Luid luid);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AdjustTokenPrivileges(
            IntPtr tokenHandle,
            [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
            ref TokenPrivileges newState,
            int bufferLength,
            IntPtr previousState,
            IntPtr returnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetSystemTime(ref SystemTime systemTime);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}

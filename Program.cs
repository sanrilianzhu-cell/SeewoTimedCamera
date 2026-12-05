using System;
using System.Threading;
using System.Windows.Forms;

namespace SeewoTimedCamera
{
    internal static class Program
    {
        private const string SingleInstanceName = "SeewoTimedCamera.SingleInstance";

        [STAThread]
        private static void Main(string[] args)
        {
            bool launchedByWindows = HasArgument(args, "--autostart");
            bool createdNew;
            using (Mutex instanceMutex = new Mutex(true, SingleInstanceName, out createdNew))
            {
                if (!createdNew)
                {
                    if (!launchedByWindows)
                    {
                        MessageBox.Show(
                            "希沃定时拍照已经在运行。",
                            "希沃定时拍照",
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Information);
                    }
                    return;
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
                {
                    AppLog.Error("界面线程发生未处理异常", e.Exception);
                    if (!launchedByWindows)
                    {
                        MessageBox.Show(
                            "程序遇到错误，错误信息已写入日志。\r\n\r\n" + e.Exception.Message,
                            "希沃定时拍照",
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Error);
                    }
                };
                AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
                {
                    AppLog.Error("后台线程发生未处理异常", e.ExceptionObject as Exception);
                };

                AppSettings settings = SettingsStore.Load();

                try
                {
                    if (settings.RunAtWindowsStartup)
                    {
                        AutoStartManager.Enable(Application.ExecutablePath);
                    }
                    else
                    {
                        AutoStartManager.Disable();
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Error("更新开机自启动设置失败", ex);
                }

                MainForm mainForm = new MainForm(settings, launchedByWindows);
                if (launchedByWindows && settings.StartMinimizedAtWindowsStartup)
                {
                    Application.Run(new TrayApplicationContext(mainForm));
                }
                else
                {
                    Application.Run(mainForm);
                }
            }
        }

        private static bool HasArgument(string[] args, string expected)
        {
            if (args == null)
            {
                return false;
            }

            foreach (string arg in args)
            {
                if (string.Equals(arg, expected, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }

    internal sealed class TrayApplicationContext : ApplicationContext
    {
        private readonly MainForm mainForm;
        private bool closing;

        public TrayApplicationContext(MainForm mainForm)
        {
            this.mainForm = mainForm;
            MainForm = mainForm;
            mainForm.FormClosed += MainForm_FormClosed;
            mainForm.BeginHiddenStartup();
        }

        private void MainForm_FormClosed(object sender, FormClosedEventArgs e)
        {
            if (closing)
            {
                return;
            }

            closing = true;
            mainForm.FormClosed -= MainForm_FormClosed;
            ExitThread();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !mainForm.IsDisposed && !closing)
            {
                closing = true;
                mainForm.FormClosed -= MainForm_FormClosed;
                mainForm.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

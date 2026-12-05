using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SeewoTimedCamera
{
    public sealed class MainForm : Form
    {
        private const string ApplicationTitle = "希沃定时拍照";

        private readonly AppSettings settings;
        private readonly bool launchedByWindows;
        private readonly bool silentStartup;
        private readonly object scheduleLock = new object();
        private readonly SemaphoreSlim captureGate = new SemaphoreSlim(1, 1);
        private readonly SemaphoreSlim cameraGate = new SemaphoreSlim(1, 1);

        private readonly CameraCapture camera = new CameraCapture();
        private readonly System.Windows.Forms.Timer clockTimer =
            new System.Windows.Forms.Timer();
        private readonly System.Threading.Timer scheduleTimer;

        private List<CameraDeviceInfo> devices = new List<CameraDeviceInfo>();
        private CameraDeviceInfo selectedDevice;
        private bool uiLoading;
        private bool cameraBusy;
        private bool manualCaptureBusy;
        private bool syncInProgress;
        private bool closing;
        private bool startupCompleted;
        private bool initializationStarted;
        private bool exitRequested;
        private volatile bool scheduleRunning;
        private int scheduleGeneration;
        private DateTime nextScheduleUtc;
        private long scheduledIntervalSeconds = 600;
        private string scheduledFolder;
        private string lastPhotoPath;

        private Icon applicationIcon;
        private NotifyIcon notifyIcon;
        private System.Windows.Forms.Timer hiddenStartupTimer;

        private PictureBox photoPreview;
        private Label lastFileLabel;
        private ComboBox cameraComboBox;
        private Button refreshCameraButton;
        private Label resolutionValueLabel;
        private TextBox savePathTextBox;
        private Button browseButton;
        private Button openFolderButton;
        private NumericUpDown intervalValueInput;
        private ComboBox intervalUnitComboBox;
        private CheckBox autoCaptureCheckBox;
        private CheckBox windowsStartupCheckBox;
        private CheckBox minimizedStartupCheckBox;
        private Label nextCaptureLabel;
        private Label currentTimeLabel;
        private Label cameraStatusLabel;
        private Label syncStatusLabel;
        private Label operationStatusLabel;
        private LinkLabel resyncLink;
        private Button captureNowButton;
        private Button startButton;
        private Button stopButton;
        private Button saveSettingsButton;

        public MainForm(AppSettings settings, bool launchedByWindows)
        {
            this.settings = settings ?? new AppSettings();
            this.settings.Normalize();
            this.launchedByWindows = launchedByWindows;
            silentStartup = launchedByWindows
                && this.settings.StartMinimizedAtWindowsStartup;

            scheduleTimer = new System.Threading.Timer(
                OnScheduleTimer,
                null,
                Timeout.Infinite,
                Timeout.Infinite);

            BuildInterface();
            ApplySettingsToInterface();
            BuildTrayIcon();

            clockTimer.Interval = 500;
            clockTimer.Tick += ClockTimer_Tick;
            clockTimer.Start();

            Shown += MainForm_Shown;
            FormClosing += MainForm_FormClosing;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            using (LinearGradientBrush brush = new LinearGradientBrush(
                ClientRectangle,
                Color.FromArgb(244, 248, 248),
                Color.FromArgb(232, 240, 240),
                LinearGradientMode.Vertical))
            {
                e.Graphics.FillRectangle(brush, ClientRectangle);
            }
        }

        private async void MainForm_Shown(object sender, EventArgs e)
        {
            await InitializeApplicationAsync();
        }

        public void BeginHiddenStartup()
        {
            if (initializationStarted || IsDisposed)
            {
                return;
            }

            ShowInTaskbar = false;
            CreateControl();
            hiddenStartupTimer = new System.Windows.Forms.Timer();
            hiddenStartupTimer.Interval = 20;
            hiddenStartupTimer.Tick += async delegate
            {
                hiddenStartupTimer.Stop();
                hiddenStartupTimer.Dispose();
                hiddenStartupTimer = null;
                await InitializeApplicationAsync();
            };
            hiddenStartupTimer.Start();
        }

        private async Task InitializeApplicationAsync()
        {
            if (initializationStarted || IsDisposed)
            {
                return;
            }

            initializationStarted = true;
            bool captureStarted = false;
            try
            {
                Task<TimeSyncResult> syncTask = NetworkTimeSync.SynchronizeAsync();
                bool cameraReady = await LoadCamerasAsync();
                TimeSyncResult syncResult = await syncTask;
                UpdateTimeSyncStatus(syncResult);

                if (cameraReady && settings.AutoCaptureOnLaunch)
                {
                    captureStarted = await StartSchedulingAsync();
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("程序启动初始化失败", ex);
                syncStatusLabel.Text = "初始化失败";
                cameraStatusLabel.Text = ex.Message;
            }

            startupCompleted = true;

            if (silentStartup)
            {
                if (notifyIcon != null)
                {
                    notifyIcon.Text = captureStarted
                        ? "希沃定时拍照 - 正在定时"
                        : "希沃定时拍照 - 等待配置摄像头";
                }
                if (!captureStarted)
                {
                    AppLog.Error(
                        "静默自启动未开始拍摄，程序保持隐藏",
                        new InvalidOperationException(cameraStatusLabel.Text));
                }
            }
        }

        private void BuildInterface()
        {
            SuspendLayout();
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96F, 96F);
            Text = ApplicationTitle;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(1080, 740);
            MinimumSize = new Size(940, 680);
            BackColor = Color.FromArgb(244, 248, 248);
            Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Regular);
            DoubleBuffered = true;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw,
                true);

            applicationIcon = CreateApplicationIcon();
            Icon = applicationIcon;

            Panel header = BuildHeader();
            Panel footer = BuildFooter();
            TableLayoutPanel content = new TableLayoutPanel();
            content.Dock = DockStyle.Fill;
            content.Padding = new Padding(18, 16, 18, 12);
            content.ColumnCount = 2;
            content.RowCount = 1;
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 57F));
            content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 43F));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

            Control photoCard = BuildPhotoCard();
            photoCard.Margin = new Padding(0, 0, 10, 0);
            Control settingsPanel = BuildSettingsPanel();
            settingsPanel.Margin = new Padding(10, 0, 0, 0);

            content.Controls.Add(photoCard, 0, 0);
            content.Controls.Add(settingsPanel, 1, 0);

            Controls.Add(content);
            Controls.Add(footer);
            Controls.Add(header);

            ResumeLayout(true);
        }

        private Panel BuildHeader()
        {
            Panel header = new Panel();
            header.Dock = DockStyle.Top;
            header.Height = 88;
            header.BackColor = Color.FromArgb(15, 118, 110);
            header.Padding = new Padding(24, 12, 24, 10);

            TableLayoutPanel layout = new TableLayoutPanel();
            layout.Dock = DockStyle.Fill;
            layout.ColumnCount = 2;
            layout.RowCount = 1;
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 230F));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

            TableLayoutPanel titles = new TableLayoutPanel();
            titles.Dock = DockStyle.Fill;
            titles.RowCount = 2;
            titles.ColumnCount = 1;
            titles.RowStyles.Add(new RowStyle(SizeType.Percent, 62F));
            titles.RowStyles.Add(new RowStyle(SizeType.Percent, 38F));

            Label title = new Label();
            title.Text = ApplicationTitle;
            title.ForeColor = Color.White;
            title.Font = new Font("Microsoft YaHei UI", 20F, FontStyle.Bold);
            title.Dock = DockStyle.Fill;
            title.TextAlign = ContentAlignment.BottomLeft;
            title.Margin = new Padding(0);

            Label subtitle = new Label();
            subtitle.Text = "最大原生分辨率  ·  网络校时文件名  ·  Windows 开机自启动";
            subtitle.ForeColor = Color.FromArgb(214, 244, 240);
            subtitle.Dock = DockStyle.Fill;
            subtitle.TextAlign = ContentAlignment.TopLeft;
            subtitle.Margin = new Padding(1, 1, 0, 0);

            titles.Controls.Add(title, 0, 0);
            titles.Controls.Add(subtitle, 0, 1);

            Panel syncPanel = new Panel();
            syncPanel.Dock = DockStyle.Fill;
            syncPanel.BackColor = Color.FromArgb(20, 132, 123);
            syncPanel.Margin = new Padding(14, 7, 0, 7);
            syncPanel.Padding = new Padding(12, 6, 12, 6);

            syncStatusLabel = new Label();
            syncStatusLabel.Dock = DockStyle.Fill;
            syncStatusLabel.ForeColor = Color.White;
            syncStatusLabel.Text = "正在联网校时…";
            syncStatusLabel.TextAlign = ContentAlignment.MiddleLeft;
            syncStatusLabel.AutoEllipsis = true;

            resyncLink = new LinkLabel();
            resyncLink.Text = "重新校时";
            resyncLink.Dock = DockStyle.Bottom;
            resyncLink.Height = 22;
            resyncLink.LinkColor = Color.FromArgb(220, 255, 251);
            resyncLink.ActiveLinkColor = Color.White;
            resyncLink.VisitedLinkColor = Color.FromArgb(220, 255, 251);
            resyncLink.LinkBehavior = LinkBehavior.HoverUnderline;
            resyncLink.LinkClicked += ResyncLink_LinkClicked;

            syncPanel.Controls.Add(syncStatusLabel);
            syncPanel.Controls.Add(resyncLink);

            layout.Controls.Add(titles, 0, 0);
            layout.Controls.Add(syncPanel, 1, 0);
            header.Controls.Add(layout);
            return header;
        }

        private Panel BuildFooter()
        {
            Panel footer = new Panel();
            footer.Dock = DockStyle.Bottom;
            footer.Height = 78;
            footer.Padding = new Padding(20, 11, 20, 12);
            footer.BackColor = Color.FromArgb(236, 243, 243);

            TableLayoutPanel layout = new TableLayoutPanel();
            layout.Dock = DockStyle.Fill;
            layout.ColumnCount = 2;
            layout.RowCount = 1;
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            TableLayoutPanel statusLayout = new TableLayoutPanel();
            statusLayout.Dock = DockStyle.Fill;
            statusLayout.RowCount = 2;
            statusLayout.ColumnCount = 1;
            statusLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 50F));
            statusLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 50F));

            currentTimeLabel = new Label();
            currentTimeLabel.Dock = DockStyle.Fill;
            currentTimeLabel.TextAlign = ContentAlignment.BottomLeft;
            currentTimeLabel.ForeColor = Color.FromArgb(45, 65, 68);
            currentTimeLabel.Margin = new Padding(0);

            nextCaptureLabel = new Label();
            nextCaptureLabel.Dock = DockStyle.Fill;
            nextCaptureLabel.TextAlign = ContentAlignment.TopLeft;
            nextCaptureLabel.ForeColor = Color.FromArgb(87, 108, 111);
            nextCaptureLabel.Margin = new Padding(0);

            statusLayout.Controls.Add(currentTimeLabel, 0, 0);
            statusLayout.Controls.Add(nextCaptureLabel, 0, 1);

            FlowLayoutPanel buttons = new FlowLayoutPanel();
            buttons.Dock = DockStyle.Fill;
            buttons.FlowDirection = FlowDirection.LeftToRight;
            buttons.WrapContents = false;
            buttons.AutoSize = true;
            buttons.Padding = new Padding(0, 4, 0, 0);

            saveSettingsButton = MakeButton("保存设置", false);
            saveSettingsButton.Click += SaveSettingsButton_Click;
            captureNowButton = MakeButton("立即拍照", false);
            captureNowButton.Click += CaptureNowButton_Click;
            stopButton = MakeButton("停止定时", false);
            stopButton.Click += StopButton_Click;
            startButton = MakeButton("开始定时拍照", true);
            startButton.Click += StartButton_Click;

            buttons.Controls.Add(saveSettingsButton);
            buttons.Controls.Add(captureNowButton);
            buttons.Controls.Add(stopButton);
            buttons.Controls.Add(startButton);

            layout.Controls.Add(statusLayout, 0, 0);
            layout.Controls.Add(buttons, 1, 0);
            footer.Controls.Add(layout);
            return footer;
        }

        private Control BuildPhotoCard()
        {
            GroupBox group = new GroupBox();
            group.Text = "最近一张照片";
            group.Dock = DockStyle.Fill;
            group.Padding = new Padding(12, 22, 12, 12);
            group.BackColor = Color.White;

            TableLayoutPanel layout = new TableLayoutPanel();
            layout.Dock = DockStyle.Fill;
            layout.RowCount = 3;
            layout.ColumnCount = 1;
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 28F));

            PictureBox preview = new PictureBox();
            preview.Dock = DockStyle.Fill;
            preview.BackColor = Color.FromArgb(23, 28, 32);
            preview.SizeMode = PictureBoxSizeMode.Zoom;
            preview.Paint += PhotoPreview_Paint;
            photoPreview = preview;

            Panel operationPanel = new Panel();
            operationPanel.Dock = DockStyle.Fill;
            operationPanel.Padding = new Padding(2, 7, 2, 3);

            cameraStatusLabel = new Label();
            cameraStatusLabel.Dock = DockStyle.Fill;
            cameraStatusLabel.Text = "正在查找摄像头…";
            cameraStatusLabel.TextAlign = ContentAlignment.MiddleLeft;
            cameraStatusLabel.ForeColor = Color.FromArgb(41, 64, 66);
            cameraStatusLabel.AutoEllipsis = true;

            operationStatusLabel = new Label();
            operationStatusLabel.Text = "就绪";
            operationStatusLabel.AutoSize = true;
            operationStatusLabel.Dock = DockStyle.Right;
            operationStatusLabel.TextAlign = ContentAlignment.MiddleRight;
            operationStatusLabel.ForeColor = Color.FromArgb(15, 118, 110);
            operationStatusLabel.Padding = new Padding(8, 0, 0, 0);

            operationPanel.Controls.Add(cameraStatusLabel);
            operationPanel.Controls.Add(operationStatusLabel);

            lastFileLabel = new Label();
            lastFileLabel.Dock = DockStyle.Fill;
            lastFileLabel.AutoEllipsis = true;
            lastFileLabel.Text = "尚无已保存照片";
            lastFileLabel.ForeColor = Color.FromArgb(103, 121, 123);
            lastFileLabel.TextAlign = ContentAlignment.MiddleLeft;

            layout.Controls.Add(photoPreview, 0, 0);
            layout.Controls.Add(operationPanel, 0, 1);
            layout.Controls.Add(lastFileLabel, 0, 2);
            group.Controls.Add(layout);
            return group;
        }

        private Control BuildSettingsPanel()
        {
            TableLayoutPanel layout = new TableLayoutPanel();
            layout.Dock = DockStyle.Fill;
            layout.ColumnCount = 1;
            layout.RowCount = 4;
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 150F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 145F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 130F));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

            layout.Controls.Add(BuildCameraGroup(), 0, 0);
            layout.Controls.Add(BuildStorageGroup(), 0, 1);
            layout.Controls.Add(BuildIntervalGroup(), 0, 2);
            layout.Controls.Add(BuildStartupGroup(), 0, 3);
            return layout;
        }

        private Control BuildCameraGroup()
        {
            GroupBox group = MakeGroupBox("摄像头");
            TableLayoutPanel table = MakeFieldTable(2);
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, 40F));
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, 42F));

            Panel cameraPanel = new Panel();
            cameraPanel.Dock = DockStyle.Fill;
            cameraPanel.Padding = new Padding(0, 5, 0, 4);

            cameraComboBox = new ComboBox();
            cameraComboBox.Dock = DockStyle.Fill;
            cameraComboBox.DropDownStyle = ComboBoxStyle.DropDownList;
            cameraComboBox.Margin = new Padding(0);
            cameraComboBox.SelectedIndexChanged += CameraComboBox_SelectedIndexChanged;

            refreshCameraButton = MakeButton("刷新", false);
            refreshCameraButton.Dock = DockStyle.Right;
            refreshCameraButton.Width = 72;
            refreshCameraButton.Click += RefreshCameraButton_Click;

            cameraPanel.Controls.Add(cameraComboBox);
            cameraPanel.Controls.Add(refreshCameraButton);

            resolutionValueLabel = new Label();
            resolutionValueLabel.Dock = DockStyle.Fill;
            resolutionValueLabel.Text = "等待连接";
            resolutionValueLabel.ForeColor = Color.FromArgb(66, 87, 89);
            resolutionValueLabel.TextAlign = ContentAlignment.MiddleLeft;

            AddFieldRow(table, 0, "设备", cameraPanel);
            AddFieldRow(table, 1, "分辨率", resolutionValueLabel);
            group.Controls.Add(table);
            return group;
        }

        private Control BuildStorageGroup()
        {
            GroupBox group = MakeGroupBox("保存位置");
            TableLayoutPanel table = MakeFieldTable(2);
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, 42F));
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, 40F));

            Panel pathPanel = new Panel();
            pathPanel.Dock = DockStyle.Fill;
            pathPanel.Padding = new Padding(0, 5, 0, 5);

            savePathTextBox = new TextBox();
            savePathTextBox.Dock = DockStyle.Fill;
            savePathTextBox.Margin = new Padding(0);
            savePathTextBox.TextChanged += delegate
            {
                if (!uiLoading)
                {
                    settings.SavePath = savePathTextBox.Text.Trim();
                }
            };

            browseButton = MakeButton("更改…", false);
            browseButton.Dock = DockStyle.Right;
            browseButton.Width = 72;
            browseButton.Click += BrowseButton_Click;

            pathPanel.Controls.Add(savePathTextBox);
            pathPanel.Controls.Add(browseButton);

            Panel openPanel = new Panel();
            openPanel.Dock = DockStyle.Fill;

            Label hint = new Label();
            hint.Text = "文件名：年月日时分秒.jpg";
            hint.Dock = DockStyle.Fill;
            hint.TextAlign = ContentAlignment.MiddleLeft;
            hint.ForeColor = Color.FromArgb(92, 112, 114);

            openFolderButton = MakeButton("打开文件夹", false);
            openFolderButton.Dock = DockStyle.Right;
            openFolderButton.Width = 96;
            openFolderButton.Click += OpenFolderButton_Click;

            openPanel.Controls.Add(hint);
            openPanel.Controls.Add(openFolderButton);

            AddFieldRow(table, 0, "文件夹", pathPanel);
            AddFieldRow(table, 1, "", openPanel);
            group.Controls.Add(table);
            return group;
        }

        private Control BuildIntervalGroup()
        {
            GroupBox group = MakeGroupBox("拍摄间隔");
            TableLayoutPanel outer = new TableLayoutPanel();
            outer.Dock = DockStyle.Fill;
            outer.ColumnCount = 1;
            outer.RowCount = 2;
            outer.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            outer.RowStyles.Add(new RowStyle(SizeType.Absolute, 34F));

            TableLayoutPanel table = MakeFieldTable(1);
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, 44F));

            Panel intervalPanel = new Panel();
            intervalPanel.Dock = DockStyle.Fill;
            intervalPanel.Padding = new Padding(0, 5, 0, 5);

            intervalValueInput = new NumericUpDown();
            intervalValueInput.Minimum = 1;
            intervalValueInput.Maximum = 1000000;
            intervalValueInput.ThousandsSeparator = true;
            intervalValueInput.Dock = DockStyle.Left;
            intervalValueInput.Width = 116;

            intervalUnitComboBox = new ComboBox();
            intervalUnitComboBox.DropDownStyle = ComboBoxStyle.DropDownList;
            intervalUnitComboBox.Dock = DockStyle.Left;
            intervalUnitComboBox.Width = 92;
            intervalUnitComboBox.Items.AddRange(new object[] { "秒", "分钟", "小时", "天" });
            intervalUnitComboBox.Margin = new Padding(8, 0, 0, 0);

            Label note = new Label();
            note.Text = "到点自动拍摄一次";
            note.AutoSize = false;
            note.Dock = DockStyle.Fill;
            note.Padding = new Padding(12, 0, 0, 0);
            note.TextAlign = ContentAlignment.MiddleLeft;
            note.ForeColor = Color.FromArgb(92, 112, 114);

            intervalPanel.Controls.Add(note);
            intervalPanel.Controls.Add(intervalUnitComboBox);
            intervalPanel.Controls.Add(intervalValueInput);
            AddFieldRow(table, 0, "间隔", intervalPanel);

            Label modeNote = new Label();
            modeNote.Dock = DockStyle.Fill;
            modeNote.Text = "运行期间保持摄像头连接；照片按相机最大原生尺寸保存。";
            modeNote.ForeColor = Color.FromArgb(92, 112, 114);
            modeNote.TextAlign = ContentAlignment.MiddleLeft;

            outer.Controls.Add(table, 0, 0);
            outer.Controls.Add(modeNote, 0, 1);
            group.Controls.Add(outer);
            return group;
        }

        private Control BuildStartupGroup()
        {
            GroupBox group = MakeGroupBox("启动选项");
            group.Padding = new Padding(14, 24, 14, 10);

            TableLayoutPanel layout = new TableLayoutPanel();
            layout.Dock = DockStyle.Fill;
            layout.RowCount = 3;
            layout.ColumnCount = 1;

            autoCaptureCheckBox = MakeCheckBox("程序启动后自动开始定时拍照");
            windowsStartupCheckBox = MakeCheckBox("登录 Windows 后自动启动本程序");
            minimizedStartupCheckBox = MakeCheckBox("开机自启动后最小化到系统托盘");
            minimizedStartupCheckBox.Margin = new Padding(3, 0, 3, 3);

            autoCaptureCheckBox.CheckedChanged += SettingsCheckBox_CheckedChanged;
            windowsStartupCheckBox.CheckedChanged += SettingsCheckBox_CheckedChanged;
            minimizedStartupCheckBox.CheckedChanged += SettingsCheckBox_CheckedChanged;

            layout.Controls.Add(autoCaptureCheckBox, 0, 0);
            layout.Controls.Add(windowsStartupCheckBox, 0, 1);
            layout.Controls.Add(minimizedStartupCheckBox, 0, 2);
            group.Controls.Add(layout);
            return group;
        }

        private void ApplySettingsToInterface()
        {
            uiLoading = true;
            try
            {
                savePathTextBox.Text = settings.SavePath;
                intervalValueInput.Value = Math.Max(
                    intervalValueInput.Minimum,
                    Math.Min(intervalValueInput.Maximum, settings.IntervalValue));
                intervalUnitComboBox.SelectedItem = settings.IntervalUnit;
                if (intervalUnitComboBox.SelectedIndex < 0)
                {
                    intervalUnitComboBox.SelectedItem = "分钟";
                }
                autoCaptureCheckBox.Checked = settings.AutoCaptureOnLaunch;
                windowsStartupCheckBox.Checked = settings.RunAtWindowsStartup;
                minimizedStartupCheckBox.Checked = settings.StartMinimizedAtWindowsStartup;
                UpdateRunningInterface(false);
            }
            finally
            {
                uiLoading = false;
            }
        }

        private async void CameraComboBox_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (uiLoading)
            {
                return;
            }

            CameraDeviceInfo device = cameraComboBox.SelectedItem as CameraDeviceInfo;
            if (device == null)
            {
                return;
            }

            selectedDevice = device;
            settings.CameraName = device.Name;
            settings.CameraPath = device.DevicePath;
            SaveSettingsQuietly();

            if (!scheduleRunning && startupCompleted)
            {
                await ConnectCameraAsync(device);
            }
        }

        private async void RefreshCameraButton_Click(object sender, EventArgs e)
        {
            if (scheduleRunning || cameraBusy)
            {
                return;
            }

            await cameraGate.WaitAsync();
            try
            {
                await Task.Run(delegate
                {
                    camera.Stop();
                });
            }
            finally
            {
                cameraGate.Release();
            }

            await LoadCamerasAsync();
        }

        private void BrowseButton_Click(object sender, EventArgs e)
        {
            if (scheduleRunning)
            {
                return;
            }

            using (FolderBrowserDialog dialog = new FolderBrowserDialog())
            {
                dialog.Description = "请选择照片保存文件夹";
                dialog.ShowNewFolderButton = true;
                dialog.SelectedPath = Directory.Exists(savePathTextBox.Text)
                    ? savePathTextBox.Text
                    : AppPaths.DefaultPhotoDirectory;

                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    savePathTextBox.Text = dialog.SelectedPath;
                }
            }
        }

        private void OpenFolderButton_Click(object sender, EventArgs e)
        {
            string folder = savePathTextBox.Text.Trim();
            try
            {
                Directory.CreateDirectory(folder);
                System.Diagnostics.Process.Start("explorer.exe", "\"" + folder + "\"");
            }
            catch (Exception ex)
            {
                AppLog.Error("打开照片文件夹失败", ex);
                MessageBox.Show(
                    this,
                    "无法打开文件夹：\r\n" + ex.Message,
                    ApplicationTitle,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }

        private async void StartButton_Click(object sender, EventArgs e)
        {
            await StartSchedulingAsync();
        }

        private void StopButton_Click(object sender, EventArgs e)
        {
            StopScheduling();
        }

        private async void CaptureNowButton_Click(object sender, EventArgs e)
        {
            await CaptureNowAsync();
        }

        private void SaveSettingsButton_Click(object sender, EventArgs e)
        {
            if (!ReadSettingsFromInterface())
            {
                return;
            }

            try
            {
                SaveSettingsAndStartup();
                if (scheduleRunning)
                {
                    UpdateScheduledOptions();
                    PostToUi(delegate
                    {
                        operationStatusLabel.Text = "设置已保存";
                        operationStatusLabel.ForeColor = Color.FromArgb(15, 118, 110);
                    });
                }

            }
            catch (Exception ex)
            {
                AppLog.Error("保存设置失败", ex);
                MessageBox.Show(
                    this,
                    "保存设置失败：\r\n" + ex.Message,
                    ApplicationTitle,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }

        private async void ResyncLink_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            if (syncInProgress)
            {
                return;
            }

            syncInProgress = true;
            resyncLink.Enabled = false;
            syncStatusLabel.Text = "正在重新校时…";
            await ResyncAsync();
        }

        private async Task ResyncAsync()
        {
            try
            {
                TimeSyncResult result = await NetworkTimeSync.SynchronizeAsync();
                PostToUi(delegate
                {
                    UpdateTimeSyncStatus(result);
                });
            }
            catch (Exception ex)
            {
                AppLog.Error("手动校时失败", ex);
                PostToUi(delegate
                {
                    syncStatusLabel.Text = "重新校时失败，使用本机时间";
                    syncStatusLabel.ForeColor = Color.FromArgb(255, 235, 178);
                });
            }
            finally
            {
                PostToUi(delegate
                {
                    syncInProgress = false;
                    resyncLink.Enabled = true;
                });
            }
        }

        private void SettingsCheckBox_CheckedChanged(object sender, EventArgs e)
        {
            if (uiLoading)
            {
                return;
            }

            ReadSettingsFromInterface();
            try
            {
                SaveSettingsAndStartup();
            }
            catch (Exception ex)
            {
                AppLog.Error("应用启动选项失败", ex);
            }
        }

        private async Task<bool> LoadCamerasAsync()
        {
            if (cameraBusy)
            {
                return camera.IsConnected;
            }

            SetCameraBusy(true);
            cameraStatusLabel.Text = "正在查找摄像头…";
            resolutionValueLabel.Text = "等待连接";

            try
            {
                List<CameraDeviceInfo> found = await Task.Run(delegate
                {
                    return CameraCapture.GetDevices();
                });
                devices = found;

                uiLoading = true;
                try
                {
                    cameraComboBox.Items.Clear();
                    foreach (CameraDeviceInfo device in devices)
                    {
                        cameraComboBox.Items.Add(device);
                    }

                    cameraComboBox.SelectedIndex = -1;
                    CameraDeviceInfo preferred = FindPreferredDevice();
                    if (preferred != null)
                    {
                        cameraComboBox.SelectedItem = preferred;
                        selectedDevice = preferred;
                    }
                    else
                    {
                        selectedDevice = null;
                    }
                }
                finally
                {
                    uiLoading = false;
                }

                if (devices.Count == 0)
                {
                    selectedDevice = null;
                    cameraStatusLabel.Text = "未找到摄像头，请检查 USB 连接";
                    resolutionValueLabel.Text = "无可用设备";
                    operationStatusLabel.Text = "等待摄像头";
                    operationStatusLabel.ForeColor = Color.FromArgb(180, 83, 9);
                    return false;
                }

                if (selectedDevice == null)
                {
                    cameraStatusLabel.Text = string.IsNullOrWhiteSpace(settings.CameraPath)
                        ? "请选择要使用的摄像头"
                        : "未找到已配置的摄像头，未切换到其他设备";
                    resolutionValueLabel.Text = "未连接";
                    operationStatusLabel.Text = "等待原摄像头";
                    operationStatusLabel.ForeColor = Color.FromArgb(180, 83, 9);
                    return false;
                }

                cameraStatusLabel.Text = string.Format(
                    "已发现 {0} 个摄像头，正在连接…",
                    devices.Count);
                return await ConnectCameraAsync(selectedDevice);
            }
            catch (Exception ex)
            {
                AppLog.Error("加载摄像头列表失败", ex);
                cameraStatusLabel.Text = "摄像头加载失败";
                resolutionValueLabel.Text = "等待设备";
                operationStatusLabel.Text = "错误";
                operationStatusLabel.ForeColor = Color.FromArgb(185, 28, 28);
                return false;
            }
            finally
            {
                SetCameraBusy(false);
            }
        }

        private CameraDeviceInfo FindPreferredDevice()
        {
            return CameraSelectionPolicy.Select(
                devices,
                settings.CameraPath,
                settings.CameraName);
        }

        private async Task<bool> ConnectCameraAsync(CameraDeviceInfo device)
        {
            if (device == null)
            {
                return false;
            }

            await cameraGate.WaitAsync();
            try
            {
                SetCameraBusy(true);
                cameraStatusLabel.Text = "正在连接 " + device.Name + "…";
                operationStatusLabel.Text = "连接中";
                operationStatusLabel.ForeColor = Color.FromArgb(37, 99, 108);

                CameraConnectionInfo info = await Task.Run(delegate
                {
                    return camera.Connect(device);
                });

                selectedDevice = device;
                resolutionValueLabel.Text = info.FormatDescription;
                cameraStatusLabel.Text = info.DeviceName + " 已就绪";
                operationStatusLabel.Text = "就绪";
                operationStatusLabel.ForeColor = Color.FromArgb(15, 118, 110);
                settings.CameraName = device.Name;
                settings.CameraPath = device.DevicePath;
                SaveSettingsQuietly();
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Error("连接摄像头失败", ex);
                resolutionValueLabel.Text = "连接失败";
                cameraStatusLabel.Text = "无法连接摄像头：" + ex.Message;
                operationStatusLabel.Text = "设备错误";
                operationStatusLabel.ForeColor = Color.FromArgb(185, 28, 28);
                return false;
            }
            finally
            {
                SetCameraBusy(false);
                cameraGate.Release();
            }
        }

        private async Task<bool> EnsureCameraReadyAsync(string folder)
        {
            if (camera.IsConnected)
            {
                return true;
            }

            CameraDeviceInfo device = selectedDevice;
            if (device == null)
            {
                List<CameraDeviceInfo> found = await Task.Run(delegate
                {
                    return CameraCapture.GetDevices();
                });
                devices = found;
                device = FindPreferredDevice();
                selectedDevice = device;
            }

            if (device == null)
            {
                return false;
            }

            Directory.CreateDirectory(folder);
            return await ConnectCameraAsync(device);
        }

        private async Task<string> CaptureOnceWithRecoveryAsync(string folder)
        {
            bool ready = await EnsureCameraReadyAsync(folder);
            if (!ready)
            {
                throw new InvalidOperationException("没有可用的摄像头。请检查 USB 连接后点击“刷新”。");
            }

            InvalidOperationException firstError = null;
            try
            {
                return await Task.Run(delegate
                {
                    CapturedFrame frame = camera.TakeFrame();
                    return SnapshotWriter.Save(frame, folder);
                });
            }
            catch (InvalidOperationException ex)
            {
                firstError = ex;
            }

            AppLog.Error("取帧失败，尝试重新连接摄像头", firstError);
            if (selectedDevice == null || !await ConnectCameraAsync(selectedDevice))
            {
                throw new InvalidOperationException(firstError.Message, firstError);
            }

            return await Task.Run(delegate
            {
                CapturedFrame frame = camera.TakeFrame();
                return SnapshotWriter.Save(frame, folder);
            });
        }

        private async Task<bool> StartSchedulingAsync()
        {
            if (scheduleRunning)
            {
                return true;
            }

            bool suppressDialogs = silentStartup && !startupCompleted;
            if (!ReadSettingsFromInterface(!suppressDialogs))
            {
                return false;
            }

            string folder;
            try
            {
                folder = Path.GetFullPath(settings.SavePath);
                Directory.CreateDirectory(folder);
                SaveSettingsAndStartup();
            }
            catch (Exception ex)
            {
                AppLog.Error("定时拍照无法使用保存路径", ex);
                if (!suppressDialogs)
                {
                    MessageBox.Show(
                        this,
                        "无法使用当前保存路径：\r\n" + ex.Message,
                        ApplicationTitle,
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
                return false;
            }

            bool ready = await EnsureCameraReadyAsync(folder);
            if (!ready)
            {
                if (suppressDialogs)
                {
                    cameraStatusLabel.Text = "已配置的摄像头不可用，程序保持隐藏";
                    operationStatusLabel.Text = "等待原摄像头";
                    if (notifyIcon != null)
                    {
                        notifyIcon.Text = "希沃定时拍照 - 等待配置摄像头";
                    }
                    AppLog.Error(
                        "静默启动未找到已配置摄像头",
                        new InvalidOperationException(settings.CameraName));
                }
                else
                {
                    MessageBox.Show(
                        this,
                        "无法启动定时拍照，因为没有可用的摄像头。\r\n\r\n"
                        + "请检查摄像头 USB 连接，然后点击“刷新”。",
                        ApplicationTitle,
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
                return false;
            }

            lock (scheduleLock)
            {
                scheduleGeneration++;
                scheduledIntervalSeconds = settings.GetIntervalSeconds();
                scheduledFolder = folder;
                nextScheduleUtc = DateTime.UtcNow.AddSeconds(scheduledIntervalSeconds);
                scheduleRunning = true;
                ScheduleTimerLocked();
            }

            UpdateRunningInterface(true);
            lastFileLabel.Text = "定时拍照已启动；下一张会按当前间隔自动拍摄";
            operationStatusLabel.Text = "定时中";
            operationStatusLabel.ForeColor = Color.FromArgb(15, 118, 110);
            AppLog.Info("启动定时拍照：" + settings.GetIntervalDescription());
            return true;
        }

        private void StopScheduling()
        {
            lock (scheduleLock)
            {
                scheduleRunning = false;
                scheduleGeneration++;
                scheduleTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }

            UpdateRunningInterface(false);
            operationStatusLabel.Text = "已停止";
            operationStatusLabel.ForeColor = Color.FromArgb(87, 108, 111);
            AppLog.Info("停止定时拍照");
        }

        private async Task CaptureNowAsync()
        {
            if (manualCaptureBusy)
            {
                return;
            }

            if (!ReadSettingsFromInterface())
            {
                return;
            }

            manualCaptureBusy = true;
            captureNowButton.Enabled = false;
            operationStatusLabel.Text = "正在拍照";
            operationStatusLabel.ForeColor = Color.FromArgb(37, 99, 108);

            bool acquired = false;
            try
            {
                await captureGate.WaitAsync();
                acquired = true;
                string folder = Path.GetFullPath(settings.SavePath);
                Directory.CreateDirectory(folder);
                string path = await CaptureOnceWithRecoveryAsync(folder);
                ApplyCapturedPhoto(path);
                operationStatusLabel.Text = "拍照成功";
                operationStatusLabel.ForeColor = Color.FromArgb(15, 118, 110);
            }
            catch (Exception ex)
            {
                AppLog.Error("手动拍照失败", ex);
                operationStatusLabel.Text = "拍照失败";
                operationStatusLabel.ForeColor = Color.FromArgb(185, 28, 28);
                MessageBox.Show(
                    this,
                    "拍照失败：\r\n" + ex.Message,
                    ApplicationTitle,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
            finally
            {
                if (acquired)
                {
                    captureGate.Release();
                }
                manualCaptureBusy = false;
                captureNowButton.Enabled = true;
            }
        }

        private void OnScheduleTimer(object state)
        {
            int generation;
            string folder;
            lock (scheduleLock)
            {
                if (!scheduleRunning)
                {
                    return;
                }

                if (DateTime.UtcNow < nextScheduleUtc)
                {
                    ScheduleTimerLocked();
                    return;
                }

                generation = scheduleGeneration;
                folder = scheduledFolder;
                scheduleTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }

            Task ignored = CaptureScheduledAsync(generation, folder);
        }

        private async Task CaptureScheduledAsync(int generation, string folder)
        {
            bool acquired = false;
            string capturedPath = null;
            Exception capturedError = null;

            try
            {
                await captureGate.WaitAsync();
                acquired = true;

                if (!IsCurrentSchedule(generation))
                {
                    return;
                }

                capturedPath = await CaptureOnceWithRecoveryAsync(folder);
            }
            catch (Exception ex)
            {
                capturedError = ex;
                AppLog.Error("定时拍照失败", ex);
            }
            finally
            {
                if (acquired)
                {
                    captureGate.Release();
                }
            }

            if (capturedPath != null)
            {
                PostToUi(delegate
                {
                    ApplyCapturedPhoto(capturedPath);
                    operationStatusLabel.Text = "已定时拍照";
                    operationStatusLabel.ForeColor = Color.FromArgb(15, 118, 110);
                });
            }
            else if (capturedError != null)
            {
                PostToUi(delegate
                {
                    operationStatusLabel.Text = "定时拍照失败";
                    operationStatusLabel.ForeColor = Color.FromArgb(185, 28, 28);
                    lastFileLabel.Text = capturedError.Message;
                });
            }

            lock (scheduleLock)
            {
                if (scheduleRunning && scheduleGeneration == generation)
                {
                    DateTime now = DateTime.UtcNow;
                    DateTime next = nextScheduleUtc.AddSeconds(scheduledIntervalSeconds);
                    if (next <= now)
                    {
                        next = now.AddSeconds(scheduledIntervalSeconds);
                    }
                    nextScheduleUtc = next;
                    ScheduleTimerLocked();
                }
            }
        }

        private void ScheduleTimerLocked()
        {
            double milliseconds = (nextScheduleUtc - DateTime.UtcNow).TotalMilliseconds;
            int dueTime = (int)Math.Max(20, Math.Min(int.MaxValue, milliseconds));
            scheduleTimer.Change(dueTime, Timeout.Infinite);
        }

        private bool IsCurrentSchedule(int generation)
        {
            lock (scheduleLock)
            {
                return scheduleRunning && scheduleGeneration == generation;
            }
        }

        private void UpdateScheduledOptions()
        {
            lock (scheduleLock)
            {
                scheduledIntervalSeconds = settings.GetIntervalSeconds();
                scheduledFolder = Path.GetFullPath(settings.SavePath);
                DateTime now = DateTime.UtcNow;
                nextScheduleUtc = now.AddSeconds(scheduledIntervalSeconds);
                scheduleGeneration++;
                ScheduleTimerLocked();
            }
            operationStatusLabel.Text = "新间隔已应用";
        }

        private bool ReadSettingsFromInterface(bool showErrors = true)
        {
            string path = savePathTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(path))
            {
                if (showErrors)
                {
                    MessageBox.Show(
                        this,
                        "请选择照片保存文件夹。",
                        ApplicationTitle,
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
                return false;
            }

            try
            {
                path = Path.GetFullPath(path);
            }
            catch (Exception ex)
            {
                AppLog.Error("保存路径无效", ex);
                if (showErrors)
                {
                    MessageBox.Show(
                        this,
                        "保存路径无效：\r\n" + ex.Message,
                        ApplicationTitle,
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
                return false;
            }

            settings.SavePath = path;
            settings.IntervalValue = (int)intervalValueInput.Value;
            settings.IntervalUnit = intervalUnitComboBox.SelectedItem as string ?? "分钟";
            settings.AutoCaptureOnLaunch = autoCaptureCheckBox.Checked;
            settings.RunAtWindowsStartup = windowsStartupCheckBox.Checked;
            settings.StartMinimizedAtWindowsStartup = minimizedStartupCheckBox.Checked;
            if (selectedDevice != null)
            {
                settings.CameraName = selectedDevice.Name;
                settings.CameraPath = selectedDevice.DevicePath;
            }
            settings.Normalize();

            long seconds = settings.GetIntervalSeconds();
            if (seconds > 365L * 24L * 60L * 60L)
            {
                if (showErrors)
                {
                    MessageBox.Show(
                        this,
                        "拍摄间隔最长允许 365 天。",
                        ApplicationTitle,
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }
                return false;
            }

            return true;
        }

        private void SaveSettingsAndStartup()
        {
            SettingsStore.Save(settings);
            if (settings.RunAtWindowsStartup)
            {
                AutoStartManager.Enable(Application.ExecutablePath);
            }
            else
            {
                AutoStartManager.Disable();
            }
        }

        private void SaveSettingsQuietly()
        {
            try
            {
                SettingsStore.Save(settings);
            }
            catch (Exception ex)
            {
                AppLog.Error("静默保存设置失败", ex);
            }
        }

        private void UpdateRunningInterface(bool running)
        {
            bool allowEditing = !running && !cameraBusy;
            cameraComboBox.Enabled = allowEditing;
            refreshCameraButton.Enabled = allowEditing;
            savePathTextBox.Enabled = allowEditing;
            browseButton.Enabled = allowEditing;
            intervalValueInput.Enabled = allowEditing;
            intervalUnitComboBox.Enabled = allowEditing;
            startButton.Enabled = !running;
            stopButton.Enabled = running;
            captureNowButton.Enabled = !manualCaptureBusy;
            saveSettingsButton.Enabled = !cameraBusy;
        }

        private void SetCameraBusy(bool busy)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<bool>(SetCameraBusy), busy);
                return;
            }

            cameraBusy = busy;
            UpdateRunningInterface(scheduleRunning);
            Cursor = busy ? Cursors.WaitCursor : Cursors.Default;
        }

        private void ApplyCapturedPhoto(string path)
        {
            lastPhotoPath = path;
            FileInfo info = new FileInfo(path);
            lastFileLabel.Text = string.Format(
                "{0}    {1:0.0} MB",
                path,
                info.Length / 1024.0 / 1024.0);

            try
            {
                int targetWidth = Math.Max(320, photoPreview.ClientSize.Width);
                int targetHeight = Math.Max(240, photoPreview.ClientSize.Height);
                Image thumbnail = SnapshotWriter.LoadThumbnail(
                    path,
                    targetWidth,
                    targetHeight);
                Image oldImage = photoPreview.Image;
                photoPreview.Image = thumbnail;
                photoPreview.Invalidate();
                if (oldImage != null)
                {
                    oldImage.Dispose();
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("加载照片预览失败", ex);
            }
        }

        private void ClockTimer_Tick(object sender, EventArgs e)
        {
            currentTimeLabel.Text = NetworkClock.DescribeCurrentTime();

            if (scheduleRunning)
            {
                TimeSpan remaining;
                lock (scheduleLock)
                {
                    remaining = nextScheduleUtc - DateTime.UtcNow;
                }

                if (remaining < TimeSpan.Zero)
                {
                    remaining = TimeSpan.Zero;
                }

                DateTime nextWallClock = TimeZoneInfo.ConvertTimeFromUtc(
                    NetworkClock.UtcNow.Add(remaining),
                    TimeZoneInfo.Local);
                nextCaptureLabel.Text = string.Format(
                    "下一次拍摄：{0:HH:mm:ss}（剩余 {1:00}:{2:00}:{3:00}）",
                    nextWallClock,
                    (int)remaining.TotalHours,
                    remaining.Minutes,
                    remaining.Seconds);
            }
            else if (scheduleGeneration > 0)
            {
                nextCaptureLabel.Text = "定时拍照已停止";
            }
            else
            {
                nextCaptureLabel.Text = "定时拍照尚未启动";
            }
        }

        private void UpdateTimeSyncStatus(TimeSyncResult result)
        {
            if (result == null || !result.Verified)
            {
                syncStatusLabel.Text = "联网校时失败，使用本机时间";
                syncStatusLabel.ForeColor = Color.FromArgb(255, 235, 178);
                return;
            }

            string serverText = result.Server;
            if (serverText != null && serverText.Length > 24)
            {
                serverText = serverText.Substring(0, 24) + "…";
            }
            syncStatusLabel.Text = "网络校时成功\n" + serverText;
            syncStatusLabel.ForeColor = Color.White;
            syncStatusLabel.Tag = result.Message;
        }

        private void PhotoPreview_Paint(object sender, PaintEventArgs e)
        {
            PictureBox preview = (PictureBox)sender;
            if (preview.Image != null)
            {
                return;
            }

            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            int centerX = preview.ClientSize.Width / 2;
            int centerY = preview.ClientSize.Height / 2 - 18;

            using (Pen pen = new Pen(Color.FromArgb(119, 144, 145), 3F))
            using (SolidBrush brush = new SolidBrush(Color.FromArgb(202, 217, 217)))
            using (Font font = new Font("Microsoft YaHei UI", 11F))
            {
                Rectangle cameraBody = new Rectangle(centerX - 43, centerY - 22, 86, 56);
                e.Graphics.DrawRoundedRectangle(pen, cameraBody, 8F);
                e.Graphics.DrawEllipse(
                    pen,
                    centerX - 20,
                    centerY - 5,
                    40,
                    40);
                e.Graphics.FillEllipse(
                    brush,
                    centerX - 12,
                    centerY + 3,
                    24,
                    24);
                e.Graphics.DrawLine(
                    pen,
                    centerX - 18,
                    centerY - 22,
                    centerX - 8,
                    centerY - 34);
                e.Graphics.DrawLine(
                    pen,
                    centerX - 8,
                    centerY - 34,
                    centerX + 17,
                    centerY - 34);
                e.Graphics.DrawLine(
                    pen,
                    centerX + 17,
                    centerY - 34,
                    centerX + 27,
                    centerY - 22);

                TextRenderer.DrawText(
                    e.Graphics,
                    "拍摄成功后在此显示最近照片",
                    font,
                    new Rectangle(10, centerY + 50, preview.ClientSize.Width - 20, 32),
                    Color.FromArgb(170, 192, 192),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
        }

        private void BuildTrayIcon()
        {
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Items.Add("显示主界面", null, delegate
            {
                ShowFromTray();
            });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("立即拍照", null, async delegate
            {
                ShowFromTray();
                await CaptureNowAsync();
            });
            menu.Items.Add("打开照片文件夹", null, delegate
            {
                OpenFolderButton_Click(null, EventArgs.Empty);
            });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出程序", null, delegate
            {
                exitRequested = true;
                Close();
            });

            notifyIcon = new NotifyIcon();
            notifyIcon.Icon = applicationIcon;
            notifyIcon.Text = ApplicationTitle;
            notifyIcon.ContextMenuStrip = menu;
            notifyIcon.Visible = true;
            notifyIcon.DoubleClick += delegate
            {
                ShowFromTray();
            };
        }

        private void HideToTray()
        {
            if (!Visible)
            {
                return;
            }

            Hide();
            ShowInTaskbar = false;
        }

        private void ShowFromTray()
        {
            ShowInTaskbar = true;
            if (!Visible)
            {
                Show();
            }
            WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
        }

        private void PostToUi(Action action)
        {
            if (closing || IsDisposed)
            {
                return;
            }

            try
            {
                if (InvokeRequired)
                {
                    BeginInvoke(action);
                }
                else
                {
                    action();
                }
            }
            catch (InvalidOperationException)
            {
            }
        }

        private void MainForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (!exitRequested && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }

            if (exitRequested && scheduleRunning)
            {
                DialogResult answer = MessageBox.Show(
                    this,
                    "定时拍照正在运行，确定退出程序吗？",
                    ApplicationTitle,
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);
                if (answer != DialogResult.Yes)
                {
                    e.Cancel = true;
                    exitRequested = false;
                    return;
                }
            }

            closing = true;
            clockTimer.Stop();
            lock (scheduleLock)
            {
                scheduleRunning = false;
                scheduleGeneration++;
            }
            scheduleTimer.Change(Timeout.Infinite, Timeout.Infinite);

            try
            {
                ReadSettingsFromInterfaceWithoutPrompt();
                SaveSettingsAndStartup();
            }
            catch (Exception ex)
            {
                AppLog.Error("退出时保存设置失败", ex);
            }

            camera.Dispose();
            scheduleTimer.Dispose();
            captureGate.Dispose();
            cameraGate.Dispose();

            if (notifyIcon != null)
            {
                notifyIcon.Visible = false;
                notifyIcon.Dispose();
                notifyIcon = null;
            }

            if (photoPreview != null && photoPreview.Image != null)
            {
                photoPreview.Image.Dispose();
                photoPreview.Image = null;
            }

            if (applicationIcon != null)
            {
                applicationIcon.Dispose();
                applicationIcon = null;
            }
        }

        private void ReadSettingsFromInterfaceWithoutPrompt()
        {
            if (!string.IsNullOrWhiteSpace(savePathTextBox.Text))
            {
                settings.SavePath = savePathTextBox.Text.Trim();
            }
            settings.IntervalValue = (int)intervalValueInput.Value;
            settings.IntervalUnit = intervalUnitComboBox.SelectedItem as string ?? "分钟";
            settings.AutoCaptureOnLaunch = autoCaptureCheckBox.Checked;
            settings.RunAtWindowsStartup = windowsStartupCheckBox.Checked;
            settings.StartMinimizedAtWindowsStartup = minimizedStartupCheckBox.Checked;
            if (selectedDevice != null)
            {
                settings.CameraName = selectedDevice.Name;
                settings.CameraPath = selectedDevice.DevicePath;
            }
            settings.Normalize();
        }

        private static GroupBox MakeGroupBox(string title)
        {
            GroupBox group = new GroupBox();
            group.Text = title;
            group.Dock = DockStyle.Fill;
            group.BackColor = Color.White;
            group.Padding = new Padding(12, 24, 12, 10);
            group.Margin = new Padding(0, 0, 0, 10);
            return group;
        }

        private static TableLayoutPanel MakeFieldTable(int rowCount)
        {
            TableLayoutPanel table = new TableLayoutPanel();
            table.Dock = DockStyle.Fill;
            table.ColumnCount = 2;
            table.RowCount = rowCount;
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 76F));
            table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            return table;
        }

        private static void AddFieldRow(
            TableLayoutPanel table,
            int row,
            string labelText,
            Control field)
        {
            Label label = new Label();
            label.Text = labelText;
            label.Dock = DockStyle.Fill;
            label.TextAlign = ContentAlignment.MiddleLeft;
            label.ForeColor = Color.FromArgb(67, 87, 89);
            label.Margin = new Padding(0);

            field.Dock = DockStyle.Fill;
            field.Margin = new Padding(0);
            table.Controls.Add(label, 0, row);
            table.Controls.Add(field, 1, row);
        }

        private static CheckBox MakeCheckBox(string text)
        {
            CheckBox checkBox = new CheckBox();
            checkBox.Text = text;
            checkBox.Dock = DockStyle.Fill;
            checkBox.ForeColor = Color.FromArgb(45, 65, 68);
            checkBox.Margin = new Padding(3, 3, 3, 3);
            checkBox.FlatStyle = FlatStyle.System;
            return checkBox;
        }

        private static Button MakeButton(string text, bool primary)
        {
            Button button = new Button();
            button.Text = text;
            button.AutoSize = true;
            button.MinimumSize = new Size(88, 34);
            button.Height = 36;
            button.Margin = new Padding(5, 0, 5, 0);
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = primary ? 0 : 1;
            button.BackColor = primary
                ? Color.FromArgb(15, 118, 110)
                : Color.White;
            button.ForeColor = primary ? Color.White : Color.FromArgb(45, 65, 68);
            button.Cursor = Cursors.Hand;
            button.UseVisualStyleBackColor = false;
            return button;
        }

        private static Icon CreateApplicationIcon()
        {
            using (Bitmap bitmap = new Bitmap(64, 64))
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;
                graphics.Clear(Color.Transparent);
                using (SolidBrush background = new SolidBrush(Color.FromArgb(15, 118, 110)))
                using (Pen whitePen = new Pen(Color.White, 4F))
                {
                    graphics.FillEllipse(background, 1, 1, 62, 62);
                    graphics.DrawRectangle(whitePen, 15, 24, 34, 24);
                    graphics.FillEllipse(new SolidBrush(Color.White), 24, 28, 16, 16);
                    graphics.FillEllipse(
                        new SolidBrush(Color.FromArgb(15, 118, 110)),
                        28,
                        32,
                        8,
                        8);
                    graphics.DrawLine(whitePen, 22, 24, 26, 18);
                    graphics.DrawLine(whitePen, 26, 18, 39, 18);
                    graphics.DrawLine(whitePen, 39, 18, 43, 24);
                }

                IntPtr iconHandle = bitmap.GetHicon();
                try
                {
                    using (Icon temporary = Icon.FromHandle(iconHandle))
                    {
                        return (Icon)temporary.Clone();
                    }
                }
                finally
                {
                    DestroyIcon(iconHandle);
                }
            }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr iconHandle);
    }

    internal static class GraphicsExtensions
    {
        public static void DrawRoundedRectangle(
            this Graphics graphics,
            Pen pen,
            Rectangle bounds,
            float radius)
        {
            float diameter = radius * 2F;
            using (GraphicsPath path = new GraphicsPath())
            {
                path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
                path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
                path.AddArc(
                    bounds.Right - diameter,
                    bounds.Bottom - diameter,
                    diameter,
                    diameter,
                    0,
                    90);
                path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
                path.CloseFigure();
                graphics.DrawPath(pen, path);
            }
        }
    }
}

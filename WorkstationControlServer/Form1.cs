using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using WorkstationControlServer.Audio;
using WorkstationControlServer.Communication;
using WorkstationControlServer.Core;
using WorkstationControlServer.Models;
using WorkstationControlServer.ProcessManagement;
using WorkstationControlServer.Sensors;
using WorkstationControlServer.Statistics;
using WorkstationControlServer.StressTest;
using WorkstationControlServer.SystemActions;
using WorkstationControlServer.UI;

namespace WorkstationControlServer
{
    public partial class Form1 : Form
    {
        private ServerCore _core;

        private ListView _lvTasks = null!;
        private TextBox _txtNetwork = null!;
        private Button _btnStart = null!;

        private TrackBar _tbBrightness = null!;
        private TrackBar _tbVolume = null!;
        private Label _lblBrightnessVal = null!;
        private Label _lblVolumeVal = null!;
        private CheckBox _chkMute = null!;
        private CheckBox _chkMicMute = null!;

        private FlowLayoutPanel _pnlApps = null!;
        private readonly Dictionary<string, Panel> _appPanels;

        private Label _lblTrackTitle = null!;
        private Label _lblTrackArtist = null!;
        private PictureBox _picAlbumArt = null!;

        private SerialManager _serial = null!;
        private DeviceBridge _bridge = null!;
        private ComboBox _cmbPort = null!;
        private Button _btnConnect = null!;
        private Label _lblSerialStatus = null!;
        private Panel _statusDot = null!;
        private Button _btnResetSession = null!;
        private TabControl _tabs = null!;

        private Label _lblCpuTemp = null!;
        private Label _lblGpuTemp = null!;
        private Label _lblRamUsage = null!;
        private Label _lblCpuLoad = null!;
        private Label _lblGpuLoad = null!;
        private Label _lblRamDetail = null!;
        private Label _lblCpuExtra = null!;
        private Label _lblGpuExtra = null!;
        private Label _lblRamExtra = null!;
        private SleekBar _barCpuLoad = null!;
        private SleekBar _barGpuLoad = null!;
        private SleekBar _barRamLoad = null!;

        private Button _btnStressCpu = null!;
        private Button _btnStressGpu = null!;
        private Button _btnStressRam = null!;
        private Button _btnStressAll = null!;
        private Button _btnStressStop = null!;
        private Label _lblStressLiveInfo = null!;
        private System.Windows.Forms.Timer _stressUiTimer = null!;

        private LineChartControl _tempChart = null!;
        private LineChartControl _loadChart = null!;
        private Label _lblTempCpuStat = null!;
        private Label _lblTempGpuStat = null!;
        private Label _lblLoadCpuStat = null!;
        private Label _lblLoadGpuStat = null!;
        private Label _lblLoadRamStat = null!;

        private Label _lblSessionTime = null!;
        private Label _lblSessionPeakCpu = null!;
        private Label _lblSessionPeakGpu = null!;
        private Label _lblSessionAvgCpuLoad = null!;
        private Label _lblSessionAvgGpuLoad = null!;
        private Label _lblSessionAvgRamLoad = null!;
        private Label _lblSessionPeakRam = null!;
        private Label _lblSessionSamples = null!;
        private Button _btnSaveReport = null!;

        private RichTextBox _rtbEspLog = null!;
        private Button _btnLogPause = null!;
        private TextBox _txtManual = null!;

        private NotifyIcon? _trayIcon;
        private ContextMenuStrip? _trayMenu;
        private ToolStripMenuItem? _trayPortMenu;
        private ToolStripMenuItem? _trayAutostartItem;
        private bool _reallyExit;
        private bool _trayHintShown;

        private Button _btnRefreshProcs = null!;

        private bool _isUpdatingFromSystem = false;
        private bool _isMonitoring = false;
        private bool _espLogPaused = false;

        private const int EspLogMaxLines = 200;

        private static readonly Color BgCanvas = Color.FromArgb(243, 244, 246);
        private static readonly Color BgCard = Color.White;
        private static readonly Color BgSubtle = Color.FromArgb(248, 249, 251);
        private static readonly Color BorderHairline = Color.FromArgb(220, 224, 230);
        private static readonly Color TextPrimary = Color.FromArgb(24, 27, 32);
        private static readonly Color TextSecondary = Color.FromArgb(95, 103, 115);
        private static readonly Color AccentBlue = Color.FromArgb(37, 99, 235);
        private static readonly Color DangerRed = Color.FromArgb(210, 45, 45);

        private static readonly Color ColorSeriesCpu = Color.OrangeRed;
        private static readonly Color ColorSeriesGpu = Color.DodgerBlue;
        private static readonly Color ColorSeriesRam = Color.MediumSeaGreen;

        private string _lastPingStr = "Очікування мережевої активності...";
        private double _downloadMBps;
        private double _uploadMBps;

        public Form1()
        {
            _appPanels = new Dictionary<string, Panel>(StringComparer.OrdinalIgnoreCase);

            SetupUI();

            _core = new ServerCore();
            _core.TelemetryUpdated += Core_TelemetryUpdated;
            _core.TrafficUpdated += Core_TrafficUpdated;
            _core.NetworkUpdated += Core_NetworkUpdated;
            _core.MasterAudioChanged += Core_MasterAudioChanged;
            _core.MicChanged += Core_MicChanged;
            _core.AppAudioChanged += Core_AppAudioChanged;
            _core.TrackChanged += Core_TrackChanged;
            _core.ProcessesUpdated += Core_ProcessesUpdated;

            _serial = new SerialManager();
            _serial.ConnectionChanged += Serial_ConnectionChanged;
            _serial.LineReceived += Serial_LineReceived;
            _serial.LineSent += Serial_LineSent;

            _bridge = new DeviceBridge(_core, _serial);

            SetupTray();

            this.Shown += Form1_Shown;
            this.Resize += Form1_Resize;
        }

        private void Form1_Resize(object? sender, EventArgs e)
        {
            if (WindowState == FormWindowState.Minimized && _core.Config.CloseToTray)
            {
                HideToTray();
            }
        }

        private void SetupTray()
        {
            _trayPortMenu = new ToolStripMenuItem("Порт");
            _trayAutostartItem = new ToolStripMenuItem("Автозапуск із Windows")
            {
                CheckOnClick = false
            };
            _trayAutostartItem.Click += TrayAutostart_Click;

            ToolStripMenuItem showItem = new ToolStripMenuItem("Показати");
            showItem.Font = new Font(showItem.Font, FontStyle.Bold);
            showItem.Click += TrayShow_Click;

            ToolStripMenuItem exitItem = new ToolStripMenuItem("Вихід");
            exitItem.Click += TrayExit_Click;

            _trayMenu = new ContextMenuStrip();
            _trayMenu.Opening += TrayMenu_Opening;
            _trayMenu.Items.Add(showItem);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(_trayPortMenu);
            _trayMenu.Items.Add(_trayAutostartItem);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(exitItem);

            _trayIcon = new NotifyIcon
            {
                Icon = SystemIcons.Application,
                Text = "Workstation Control Server",
                ContextMenuStrip = _trayMenu,
                Visible = true
            };
            _trayIcon.DoubleClick += TrayShow_Click;

            RefreshTrayPortMenu();
        }

        private void RefreshTrayPortMenu()
        {
            if (_trayPortMenu == null)
            {
                return;
            }

            _trayPortMenu.DropDownItems.Clear();

            ToolStripMenuItem autoItem = new ToolStripMenuItem("Авто (CH340)")
            {
                Tag = string.Empty,
                Checked = (_cmbPort != null && _cmbPort.SelectedIndex <= 0)
            };
            autoItem.Click += TrayPort_Click;
            _trayPortMenu.DropDownItems.Add(autoItem);

            string[] ports = SerialManager.GetPortNames();
            for (int i = 0; i < ports.Length; i++)
            {
                ToolStripMenuItem item = new ToolStripMenuItem(ports[i])
                {
                    Tag = ports[i],
                    Checked = (_cmbPort != null && _cmbPort.SelectedIndex > 0 &&
                        string.Equals(_cmbPort.SelectedItem as string, ports[i], StringComparison.OrdinalIgnoreCase))
                };
                item.Click += TrayPort_Click;
                _trayPortMenu.DropDownItems.Add(item);
            }

            _trayPortMenu.Enabled = _cmbPort != null;
        }

        private void TrayMenu_Opening(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            RefreshTrayPortMenu();
        }

        private void TrayPort_Click(object? sender, EventArgs e)
        {
            if (sender is not ToolStripMenuItem item || _cmbPort == null)
            {
                return;
            }

            string port = (item.Tag as string) ?? string.Empty;

            bool wasRunning = _serial.IsRunning;
            if (wasRunning)
            {
                _serial.Stop();
                _btnConnect.Text = "Підключити";
            }

            RefreshPorts(port);
            SetPort(port);

            if (wasRunning)
            {
                StartSerialFromSelection();
            }

            RefreshTrayPortMenu();
        }

        private void TrayAutostart_Click(object? sender, EventArgs e)
        {
            bool enabled = AutostartManager.IsEnabled();
            string message;

            bool ok = enabled
                ? AutostartManager.Disable(out message)
                : AutostartManager.Enable(out message);

            if (!ok)
            {
                AppendEspLog("--- Автозапуск: " + message, DangerRed);
                Log.Info("автозапуск: " + message);
                MessageBox.Show(message, "Автозапуск", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            else
            {
                AppendEspLog("--- Автозапуск: " + message, Color.Gray);
                Log.Info("автозапуск: " + message);
            }

            RefreshTrayAutostartState();
        }

        private void RefreshTrayAutostartState()
        {
            if (_trayAutostartItem == null)
            {
                return;
            }

            bool enabled = AutostartManager.IsEnabled();
            _trayAutostartItem.Checked = enabled;
            _trayAutostartItem.Text = enabled
                ? "Автозапуск із Windows (увімкнено)"
                : "Автозапуск із Windows (вимкнено)";
        }

        private void TrayShow_Click(object? sender, EventArgs e)
        {
            RestoreWindow();
        }

        private void TrayExit_Click(object? sender, EventArgs e)
        {
            _reallyExit = true;
            Close();
        }

        private void RestoreWindow()
        {
            Show();
            if (WindowState == FormWindowState.Minimized)
            {
                WindowState = FormWindowState.Normal;
            }

            _core.UiHidden = false;
            _core.RequestUiRefresh();

            Activate();
            BringToFront();
        }

        private void HideToTray()
        {
            _picAlbumArt.Image?.Dispose();
            _picAlbumArt.Image = null;
            _rtbEspLog.Clear();

            _core.UiHidden = true;
            Hide();

            if (!_trayHintShown && _trayIcon != null)
            {
                _trayHintShown = true;
                _trayIcon.ShowBalloonTip(
                    3000,
                    "Workstation Control Server",
                    "Програма працює у треї. Вихід — через меню значка.",
                    ToolTipIcon.Info);
            }

            ReleaseMemory();
        }

        private static void ReleaseMemory()
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, false);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, false);

            try
            {
                using (Process process = Process.GetCurrentProcess())
                {
                    SetProcessWorkingSetSize(process.Handle, -1, -1);
                }
            }
            catch (Exception ex)
            {
                Log.Error("зменшення робочого набору", ex);
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessWorkingSetSize(IntPtr process, IntPtr minimumWorkingSetSize, IntPtr maximumWorkingSetSize);

        // =========================================================================
        //                         ПОБУДОВА ІНТЕРФЕЙСУ (UI)
        // =========================================================================

        private void SetupUI()
        {
            this.AutoScaleMode = AutoScaleMode.Dpi;
            this.Font = new Font("Segoe UI", 9.5F, FontStyle.Regular);
            this.BackColor = BgCanvas;
            this.ForeColor = TextPrimary;
            this.Text = "Workstation Control Server";
            this.FormBorderStyle = FormBorderStyle.Sizable;
            this.MaximizeBox = true;
            this.StartPosition = FormStartPosition.CenterScreen;

            Rectangle workingArea = Screen.FromPoint(Cursor.Position).WorkingArea;
            int minW = Math.Min(820, Math.Max(680, workingArea.Width - 20));
            int minH = Math.Min(540, Math.Max(460, workingArea.Height - 20));
            this.MinimumSize = new Size(minW, minH);

            int targetW = Math.Min(1060, Math.Max(minW, workingArea.Width - 48));
            int targetH = Math.Min(690, Math.Max(minH, workingArea.Height - 48));
            this.ClientSize = new Size(targetW, targetH);

            TableLayoutPanel root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                Padding = new Padding(12, 10, 12, 12),
                BackColor = BgCanvas
            };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            this.Controls.Add(root);

            root.Controls.Add(BuildTopConnectionBar(), 0, 0);

            _tabs = new TabControl
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 8, 0, 0),
                Padding = new Point(12, 5)
            };
            root.Controls.Add(_tabs, 0, 1);

            _tabs.TabPages.Add(BuildMonitorTab());
            _tabs.TabPages.Add(BuildMediaAudioTab());
            _tabs.TabPages.Add(BuildGraphsTab());
            _tabs.TabPages.Add(BuildStressAndSessionTab());
            _tabs.TabPages.Add(BuildConsoleTab());
            _tabs.SelectedIndexChanged += Tabs_SelectedIndexChanged;

            _stressUiTimer = new System.Windows.Forms.Timer
            {
                Interval = 500
            };
            _stressUiTimer.Tick += StressUiTimer_Tick;
        }

        private Control BuildTopConnectionBar()
        {
            Panel barCard = CreateAutoCard();
            barCard.Margin = new Padding(0);
            barCard.Padding = new Padding(12, 7, 12, 7);

            TableLayoutPanel topBar = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 6,
                RowCount = 1,
                Margin = new Padding(0)
            };
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 230F));
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 22F));
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            barCard.Controls.Add(topBar);

            Label lblPort = new Label
            {
                Text = "Порт:",
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Font = new Font(this.Font, FontStyle.Bold),
                ForeColor = TextSecondary,
                Margin = new Padding(0, 0, 8, 0)
            };
            topBar.Controls.Add(lblPort, 0, 0);

            _cmbPort = new ComboBox
            {
                Anchor = AnchorStyles.Left | AnchorStyles.Right,
                DropDownStyle = ComboBoxStyle.DropDownList,
                FlatStyle = FlatStyle.System,
                Margin = new Padding(0, 2, 8, 2)
            };
            _cmbPort.SelectionChangeCommitted += CmbPort_SelectionChangeCommitted;
            topBar.Controls.Add(_cmbPort, 1, 0);

            _btnConnect = CreatePrimaryButton("Підключити", AccentBlue);
            _btnConnect.Margin = new Padding(0, 0, 10, 0);
            _btnConnect.Click += BtnConnect_Click;
            topBar.Controls.Add(_btnConnect, 2, 0);

            _statusDot = new Panel
            {
                Size = new Size(10, 10),
                BackColor = DangerRed,
                Anchor = AnchorStyles.None
            };
            topBar.Controls.Add(_statusDot, 3, 0);

            _lblSerialStatus = new Label
            {
                Text = "Порт не підключено",
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft,
                Dock = DockStyle.Fill,
                ForeColor = DangerRed,
                Margin = new Padding(2, 0, 10, 0)
            };
            topBar.Controls.Add(_lblSerialStatus, 4, 0);

            _btnResetSession = CreateSecondaryButton("Скинути сеанс");
            _btnResetSession.Click += BtnResetSession_Click;
            topBar.Controls.Add(_btnResetSession, 5, 0);

            return barCard;
        }

        // =========================================================================
        // ВКЛАДКА 1: МОНІТОРИНГ
        // =========================================================================

        private TabPage BuildMonitorTab()
        {
            TabPage tab = new TabPage("Моніторинг")
            {
                BackColor = BgCanvas,
                Padding = new Padding(8)
            };

            TableLayoutPanel mainGrid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                BackColor = BgCanvas
            };
            mainGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            mainGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            tab.Controls.Add(mainGrid);

            TableLayoutPanel cardsGrid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 3,
                RowCount = 1,
                Margin = new Padding(0, 0, 0, 8)
            };
            cardsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33F));
            cardsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33F));
            cardsGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34F));
            cardsGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            mainGrid.Controls.Add(cardsGrid, 0, 0);

            cardsGrid.Controls.Add(CreateMetricCard("CPU", out _lblCpuTemp, out _barCpuLoad, out _lblCpuLoad, out _lblCpuExtra), 0, 0);
            cardsGrid.Controls.Add(CreateMetricCard("GPU", out _lblGpuTemp, out _barGpuLoad, out _lblGpuLoad, out _lblGpuExtra), 1, 0);
            cardsGrid.Controls.Add(CreateMetricCard("RAM", out _lblRamUsage, out _barRamLoad, out _lblRamDetail, out _lblRamExtra), 2, 0);

            TableLayoutPanel bodyColumns = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Margin = new Padding(0)
            };
            bodyColumns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            bodyColumns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            bodyColumns.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            mainGrid.Controls.Add(bodyColumns, 0, 1);

            bodyColumns.Controls.Add(BuildMonitorLeftColumn(), 0, 0);
            bodyColumns.Controls.Add(BuildMonitorRightColumn(), 1, 0);

            return tab;
        }

        private Control BuildMonitorLeftColumn()
        {
            TableLayoutPanel col = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3,
                Margin = new Padding(0, 0, 5, 0)
            };
            col.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            col.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            col.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

            _btnStart = CreatePrimaryButton("Почати моніторинг заліза", AccentBlue);
            _btnStart.Dock = DockStyle.Fill;
            _btnStart.Padding = new Padding(12, 8, 12, 8);
            _btnStart.Margin = new Padding(0, 0, 0, 8);
            _btnStart.Click += BtnStart_Click;
            col.Controls.Add(_btnStart, 0, 0);

            Panel netCard = CreateAutoCard();
            netCard.Margin = new Padding(0, 0, 0, 8);
            netCard.Padding = new Padding(12, 10, 12, 10);

            TableLayoutPanel netLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 1,
                RowCount = 2
            };
            netLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            netLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            netCard.Controls.Add(netLayout);

            Label lblNetTitle = CreateSectionTitle("Мережа та ігровий сервер");
            netLayout.Controls.Add(lblNetTitle, 0, 0);

            _txtNetwork = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                BorderStyle = BorderStyle.None,
                BackColor = BgCard,
                ForeColor = TextPrimary,
                Dock = DockStyle.Fill,
                Height = 42,
                Margin = new Padding(0),
                Text = "Очікування мережевої активності..."
            };
            netLayout.Controls.Add(_txtNetwork, 0, 1);
            col.Controls.Add(netCard, 0, 1);

            Panel powerCard = CreateFillCard();
            powerCard.Margin = new Padding(0);
            powerCard.Padding = new Padding(12, 10, 12, 10);

            TableLayoutPanel powerWrapper = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2
            };
            powerWrapper.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            powerWrapper.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            powerCard.Controls.Add(powerWrapper);

            Label lblPowerTitle = CreateSectionTitle("Керування живленням ПК");
            powerWrapper.Controls.Add(lblPowerTitle, 0, 0);

            TableLayoutPanel powerGrid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 2,
                Margin = new Padding(0)
            };
            powerGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            powerGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            powerGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 50F));
            powerGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 50F));

            Button btnLock = CreatePowerGridButton("Блокувати");
            btnLock.Click += BtnLock_Click;
            powerGrid.Controls.Add(btnLock, 0, 0);

            Button btnScreenOff = CreatePowerGridButton("Вимк. екран");
            btnScreenOff.Click += BtnScreenOff_Click;
            powerGrid.Controls.Add(btnScreenOff, 1, 0);

            Button btnSleep = CreatePowerGridButton("Сон");
            btnSleep.Click += BtnSleep_Click;
            powerGrid.Controls.Add(btnSleep, 0, 1);

            Button btnShutdown = CreatePowerGridButton("Вимкнути");
            btnShutdown.ForeColor = DangerRed;
            btnShutdown.Click += BtnShutdown_Click;
            powerGrid.Controls.Add(btnShutdown, 1, 1);

            powerWrapper.Controls.Add(powerGrid, 0, 1);
            col.Controls.Add(powerCard, 0, 2);

            return col;
        }

        private Control BuildMonitorRightColumn()
        {
            Panel procCard = CreateFillCard();
            procCard.Margin = new Padding(5, 0, 0, 0);
            procCard.Padding = new Padding(12, 10, 12, 10);

            TableLayoutPanel procLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2
            };
            procLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            procLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            procCard.Controls.Add(procLayout);

            TableLayoutPanel procHeaderRow = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 2,
                RowCount = 1,
                Margin = new Padding(0, 0, 0, 8)
            };
            procHeaderRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            procHeaderRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            Label lblProcTitle = new Label
            {
                Text = "Топ-5 процесів (ОЗП)",
                Font = new Font(this.Font, FontStyle.Bold),
                ForeColor = TextSecondary,
                AutoSize = true,
                Anchor = AnchorStyles.Left
            };
            procHeaderRow.Controls.Add(lblProcTitle, 0, 0);

            _btnRefreshProcs = CreateSecondaryButton("Оновити");
            _btnRefreshProcs.Padding = new Padding(10, 4, 10, 4);
            _btnRefreshProcs.Click += BtnRefreshProcs_Click;
            procHeaderRow.Controls.Add(_btnRefreshProcs, 1, 0);

            procLayout.Controls.Add(procHeaderRow, 0, 0);

            _lvTasks = new ListView
            {
                View = View.Details,
                HeaderStyle = ColumnHeaderStyle.None,
                FullRowSelect = false,
                GridLines = false,
                BorderStyle = BorderStyle.None,
                BackColor = BgSubtle,
                ForeColor = TextPrimary,
                Dock = DockStyle.Fill,
                Scrollable = false,
                Font = new Font("Segoe UI", 9.5F, FontStyle.Regular)
            };
            _lvTasks.Columns.Add("#", 26, HorizontalAlignment.Left);
            _lvTasks.Columns.Add("Процес", 220, HorizontalAlignment.Left);
            _lvTasks.Columns.Add("ОЗП", 88, HorizontalAlignment.Right);
            _lvTasks.Resize += LvTasks_Resize;

            SetTasksPlaceholder("Натисніть «Оновити» для перегляду процесів.");
            procLayout.Controls.Add(_lvTasks, 0, 1);

            return procCard;
        }

        private void LvTasks_Resize(object? sender, EventArgs e)
        {
            if (_lvTasks.Columns.Count < 3)
            {
                return;
            }

            int avail = _lvTasks.ClientSize.Width - _lvTasks.Columns[0].Width - _lvTasks.Columns[2].Width - 4;
            if (avail > 60)
            {
                _lvTasks.Columns[1].Width = avail;
            }
        }

        private void SetTasksPlaceholder(string text)
        {
            _lvTasks.BeginUpdate();
            _lvTasks.Items.Clear();
            ListViewItem item = new ListViewItem(string.Empty);
            item.SubItems.Add(text);
            item.SubItems.Add(string.Empty);
            _lvTasks.Items.Add(item);
            _lvTasks.EndUpdate();
        }

        // =========================================================================
        // ВКЛАДКА 2: ЗВУК І МЕДІА
        // =========================================================================

        private TabPage BuildMediaAudioTab()
        {
            TabPage tab = new TabPage("Звук і медіа")
            {
                BackColor = BgCanvas,
                Padding = new Padding(8)
            };

            TableLayoutPanel layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2
            };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            tab.Controls.Add(layout);

            TableLayoutPanel topRow = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 2,
                RowCount = 1,
                Margin = new Padding(0, 0, 0, 8)
            };
            topRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            topRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            topRow.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(topRow, 0, 0);

            Panel mediaCard = CreateAutoCard();
            mediaCard.Margin = new Padding(0, 0, 5, 0);
            mediaCard.Padding = new Padding(12, 10, 12, 10);

            TableLayoutPanel mediaLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 2,
                RowCount = 3
            };
            mediaLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 72F));
            mediaLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            mediaLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            mediaLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            mediaLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38F));
            mediaCard.Controls.Add(mediaLayout);

            Label lblMediaHeader = CreateSectionTitle("Мультимедіа");
            mediaLayout.Controls.Add(lblMediaHeader, 0, 0);
            mediaLayout.SetColumnSpan(lblMediaHeader, 2);

            _picAlbumArt = new PictureBox
            {
                Size = new Size(60, 60),
                SizeMode = PictureBoxSizeMode.Zoom,
                BorderStyle = BorderStyle.None,
                BackColor = BgSubtle,
                Margin = new Padding(0, 0, 10, 8)
            };
            mediaLayout.Controls.Add(_picAlbumArt, 0, 1);

            TableLayoutPanel trackTextPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 1,
                RowCount = 2,
                Margin = new Padding(0, 4, 0, 0)
            };
            trackTextPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            trackTextPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            _lblTrackTitle = new Label
            {
                Text = "Трек не відтворюється",
                Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                AutoEllipsis = true,
                Dock = DockStyle.Fill,
                Height = 22,
                Margin = new Padding(0, 0, 0, 2)
            };
            trackTextPanel.Controls.Add(_lblTrackTitle, 0, 0);

            _lblTrackArtist = new Label
            {
                Text = "Немає активного медіа",
                ForeColor = TextSecondary,
                AutoEllipsis = true,
                Dock = DockStyle.Fill,
                Height = 20,
                Margin = new Padding(0)
            };
            trackTextPanel.Controls.Add(_lblTrackArtist, 0, 1);

            mediaLayout.Controls.Add(trackTextPanel, 1, 1);

            TableLayoutPanel mediaBtns = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 3,
                RowCount = 1,
                Margin = new Padding(0, 2, 0, 0)
            };
            mediaBtns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33F));
            mediaBtns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34F));
            mediaBtns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33F));
            mediaBtns.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            mediaLayout.SetColumnSpan(mediaBtns, 2);

            Button btnPrev = CreateCompactGridButton("⏮ Назад");
            btnPrev.Click += BtnPrev_Click;
            mediaBtns.Controls.Add(btnPrev, 0, 0);

            Button btnPlay = CreateCompactGridButton("⏯ Пауза");
            btnPlay.Click += BtnPlay_Click;
            mediaBtns.Controls.Add(btnPlay, 1, 0);

            Button btnNext = CreateCompactGridButton("Далі ⏭");
            btnNext.Click += BtnNext_Click;
            mediaBtns.Controls.Add(btnNext, 2, 0);

            mediaLayout.Controls.Add(mediaBtns, 0, 2);
            topRow.Controls.Add(mediaCard, 0, 0);

            Panel slidersCard = CreateAutoCard();
            slidersCard.Margin = new Padding(5, 0, 0, 0);
            slidersCard.Padding = new Padding(12, 10, 12, 10);

            TableLayoutPanel slidersWrapper = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 1,
                RowCount = 2
            };
            slidersWrapper.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            slidersWrapper.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            slidersCard.Controls.Add(slidersWrapper);

            Label lblSlidersHeader = CreateSectionTitle("Екран і головний звук");
            slidersWrapper.Controls.Add(lblSlidersHeader, 0, 0);

            TableLayoutPanel slidersGrid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 3,
                RowCount = 3
            };
            slidersGrid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            slidersGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            slidersGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 46F));
            slidersGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 34F));
            slidersGrid.RowStyles.Add(new RowStyle(SizeType.Absolute, 34F));
            slidersGrid.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            Label lblBright = new Label
            {
                Text = "Яскравість:",
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 0, 10, 4)
            };
            slidersGrid.Controls.Add(lblBright, 0, 0);

            _tbBrightness = new TrackBar
            {
                Minimum = 0,
                Maximum = 100,
                TickFrequency = 10,
                TickStyle = TickStyle.None,
                AutoSize = false,
                Height = 28,
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 4, 4, 0)
            };
            _tbBrightness.Scroll += TbBrightness_Scroll;
            slidersGrid.Controls.Add(_tbBrightness, 1, 0);

            _lblBrightnessVal = new Label
            {
                Text = "—",
                AutoSize = true,
                Anchor = AnchorStyles.Right,
                ForeColor = TextSecondary,
                Margin = new Padding(0, 0, 0, 4)
            };
            slidersGrid.Controls.Add(_lblBrightnessVal, 2, 0);

            Label lblVol = new Label
            {
                Text = "Гучність:",
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 0, 10, 4)
            };
            slidersGrid.Controls.Add(lblVol, 0, 1);

            _tbVolume = new TrackBar
            {
                Minimum = 0,
                Maximum = 100,
                TickFrequency = 10,
                TickStyle = TickStyle.None,
                AutoSize = false,
                Height = 28,
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 4, 4, 0)
            };
            _tbVolume.Scroll += TbVolume_Scroll;
            slidersGrid.Controls.Add(_tbVolume, 1, 1);

            _lblVolumeVal = new Label
            {
                Text = "—",
                AutoSize = true,
                Anchor = AnchorStyles.Right,
                ForeColor = TextSecondary,
                Margin = new Padding(0, 0, 0, 4)
            };
            slidersGrid.Controls.Add(_lblVolumeVal, 2, 1);

            FlowLayoutPanel muteRow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                Margin = new Padding(0, 8, 0, 0)
            };
            slidersGrid.SetColumnSpan(muteRow, 3);

            _chkMute = new CheckBox
            {
                Text = "Вимкнути звук",
                AutoSize = true,
                Margin = new Padding(0, 0, 20, 0)
            };
            _chkMute.CheckedChanged += ChkMute_CheckedChanged;
            muteRow.Controls.Add(_chkMute);

            _chkMicMute = new CheckBox
            {
                Text = "Вимкнути мікрофон",
                AutoSize = true,
                Margin = new Padding(0)
            };
            _chkMicMute.CheckedChanged += ChkMicMute_CheckedChanged;
            muteRow.Controls.Add(_chkMicMute);

            slidersGrid.Controls.Add(muteRow, 0, 2);
            slidersWrapper.Controls.Add(slidersGrid, 0, 1);
            topRow.Controls.Add(slidersCard, 1, 0);

            Panel appsCard = CreateFillCard();
            appsCard.Margin = new Padding(0);
            appsCard.Padding = new Padding(12, 10, 12, 10);

            TableLayoutPanel appsLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2
            };
            appsLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            appsLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            appsCard.Controls.Add(appsLayout);

            Label lblAppsHeader = CreateSectionTitle("Гучність запущених програм");
            appsLayout.Controls.Add(lblAppsHeader, 0, 0);

            _pnlApps = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoScroll = true,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                BackColor = BgSubtle,
                Padding = new Padding(6)
            };
            _pnlApps.Resize += PnlApps_Resize;
            appsLayout.Controls.Add(_pnlApps, 0, 1);

            layout.Controls.Add(appsCard, 0, 1);
            return tab;
        }

        // =========================================================================
        // ВКЛАДКА 3: ГРАФІКИ
        // =========================================================================

        private TabPage BuildGraphsTab()
        {
            TabPage tabGraphs = new TabPage("Графіки")
            {
                BackColor = BgCanvas,
                Padding = new Padding(8)
            };

            TableLayoutPanel chartLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2
            };
            chartLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 50F));
            chartLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 50F));
            tabGraphs.Controls.Add(chartLayout);

            Panel tempCard = CreateFillCard();
            tempCard.Margin = new Padding(0, 0, 0, 6);
            tempCard.Padding = new Padding(10, 8, 10, 8);

            TableLayoutPanel tempBox = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2
            };
            tempBox.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            tempBox.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            tempCard.Controls.Add(tempBox);

            tempBox.Controls.Add(BuildTempChartHeader(), 0, 0);

            _tempChart = new LineChartControl
            {
                Dock = DockStyle.Fill,
                Title = string.Empty,
                UnitSuffix = " °C",
                YMin = 0,
                YMax = 100,
                YStep = 20,
                Capacity = SessionStats.DefaultHistoryCapacity
            };
            _tempChart.AddSeries("CPU", ColorSeriesCpu, true);
            _tempChart.AddSeries("GPU", ColorSeriesGpu, true);
            tempBox.Controls.Add(_tempChart, 0, 1);
            chartLayout.Controls.Add(tempCard, 0, 0);

            Panel loadCard = CreateFillCard();
            loadCard.Margin = new Padding(0);
            loadCard.Padding = new Padding(10, 8, 10, 8);

            TableLayoutPanel loadBox = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2
            };
            loadBox.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            loadBox.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            loadCard.Controls.Add(loadBox);

            loadBox.Controls.Add(BuildLoadChartHeader(), 0, 0);

            _loadChart = new LineChartControl
            {
                Dock = DockStyle.Fill,
                Title = string.Empty,
                UnitSuffix = "%",
                YMin = 0,
                YMax = 100,
                YStep = 20,
                Capacity = SessionStats.DefaultHistoryCapacity
            };
            _loadChart.AddSeries("CPU", ColorSeriesCpu, true);
            _loadChart.AddSeries("GPU", ColorSeriesGpu, true);
            _loadChart.AddSeries("RAM", ColorSeriesRam, true);
            loadBox.Controls.Add(_loadChart, 0, 1);
            chartLayout.Controls.Add(loadCard, 0, 1);

            return tabGraphs;
        }

        private Control BuildTempChartHeader()
        {
            TableLayoutPanel header = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 2,
                RowCount = 1,
                Margin = new Padding(0, 0, 0, 4)
            };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));

            Label lblTitle = new Label
            {
                Text = "Температура CPU і GPU",
                Font = new Font(this.Font, FontStyle.Bold),
                ForeColor = TextSecondary,
                AutoSize = true,
                Anchor = AnchorStyles.Left
            };
            header.Controls.Add(lblTitle, 0, 0);

            FlowLayoutPanel statsRow = new FlowLayoutPanel
            {
                AutoSize = true,
                Anchor = AnchorStyles.Right,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(0)
            };

            _lblTempCpuStat = CreateColoredStatLabel("CPU: —", ColorSeriesCpu);
            _lblTempGpuStat = CreateColoredStatLabel("GPU: —", ColorSeriesGpu);

            statsRow.Controls.Add(_lblTempCpuStat);
            statsRow.Controls.Add(CreateStatSeparator());
            statsRow.Controls.Add(_lblTempGpuStat);

            header.Controls.Add(statsRow, 1, 0);
            return header;
        }

        private Control BuildLoadChartHeader()
        {
            TableLayoutPanel header = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 2,
                RowCount = 1,
                Margin = new Padding(0, 0, 0, 4)
            };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));

            Label lblTitle = new Label
            {
                Text = "Навантаження CPU, GPU і RAM",
                Font = new Font(this.Font, FontStyle.Bold),
                ForeColor = TextSecondary,
                AutoSize = true,
                Anchor = AnchorStyles.Left
            };
            header.Controls.Add(lblTitle, 0, 0);

            FlowLayoutPanel statsRow = new FlowLayoutPanel
            {
                AutoSize = true,
                Anchor = AnchorStyles.Right,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                Margin = new Padding(0)
            };

            _lblLoadCpuStat = CreateColoredStatLabel("CPU: —", ColorSeriesCpu);
            _lblLoadGpuStat = CreateColoredStatLabel("GPU: —", ColorSeriesGpu);
            _lblLoadRamStat = CreateColoredStatLabel("RAM: —", ColorSeriesRam);

            statsRow.Controls.Add(_lblLoadCpuStat);
            statsRow.Controls.Add(CreateStatSeparator());
            statsRow.Controls.Add(_lblLoadGpuStat);
            statsRow.Controls.Add(CreateStatSeparator());
            statsRow.Controls.Add(_lblLoadRamStat);

            header.Controls.Add(statsRow, 1, 0);
            return header;
        }

        private Label CreateColoredStatLabel(string text, Color color)
        {
            return new Label
            {
                Text = text,
                Font = new Font(this.Font, FontStyle.Bold),
                ForeColor = color,
                AutoSize = true,
                Margin = new Padding(0)
            };
        }

        private Label CreateStatSeparator()
        {
            return new Label
            {
                Text = "  •  ",
                Font = new Font(this.Font, FontStyle.Bold),
                ForeColor = TextSecondary,
                AutoSize = true,
                Margin = new Padding(0)
            };
        }

        // =========================================================================
        // ВКЛАДКА 4: СТРЕС-ТЕСТ І ЗВЕДЕННЯ СЕАНСУ
        // =========================================================================

        private TabPage BuildStressAndSessionTab()
        {
            TabPage tab = new TabPage("Стрес-тест і сеанс")
            {
                BackColor = BgCanvas,
                Padding = new Padding(8)
            };

            TableLayoutPanel layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2
            };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            tab.Controls.Add(layout);

            Panel stressCard = CreateAutoCard();
            stressCard.Margin = new Padding(0, 0, 0, 8);
            stressCard.Padding = new Padding(12, 10, 12, 10);

            TableLayoutPanel stressWrapper = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 1,
                RowCount = 3
            };
            stressWrapper.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            stressWrapper.RowStyles.Add(new RowStyle(SizeType.Absolute, 100F));
            stressWrapper.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            stressCard.Controls.Add(stressWrapper);

            Label lblStressHeader = CreateSectionTitle("Навантажувальне тестування");
            stressWrapper.Controls.Add(lblStressHeader, 0, 0);

            TableLayoutPanel stressButtons = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 6,
                RowCount = 2,
                Margin = new Padding(0)
            };
            for (int i = 0; i < 6; i++)
            {
                stressButtons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 16.67F));
            }
            stressButtons.RowStyles.Add(new RowStyle(SizeType.Absolute, 50F));
            stressButtons.RowStyles.Add(new RowStyle(SizeType.Absolute, 50F));

            _btnStressCpu = CreateStressButton("Тест CPU", Color.MediumSeaGreen);
            _btnStressCpu.Click += BtnStressCpu_Click;
            stressButtons.Controls.Add(_btnStressCpu, 0, 0);
            stressButtons.SetColumnSpan(_btnStressCpu, 2);

            _btnStressGpu = CreateStressButton("Тест GPU", Color.MediumSeaGreen);
            _btnStressGpu.Click += BtnStressGpu_Click;
            stressButtons.Controls.Add(_btnStressGpu, 2, 0);
            stressButtons.SetColumnSpan(_btnStressGpu, 2);

            _btnStressRam = CreateStressButton("Тест RAM", Color.MediumSeaGreen);
            _btnStressRam.Click += BtnStressRam_Click;
            stressButtons.Controls.Add(_btnStressRam, 4, 0);
            stressButtons.SetColumnSpan(_btnStressRam, 2);

            _btnStressAll = CreateStressButton("Усе одразу", Color.DarkOrange);
            _btnStressAll.Click += BtnStressAll_Click;
            stressButtons.Controls.Add(_btnStressAll, 0, 1);
            stressButtons.SetColumnSpan(_btnStressAll, 3);

            _btnStressStop = CreateStressButton("Зупинити все", DangerRed);
            _btnStressStop.BackColor = DangerRed;
            _btnStressStop.ForeColor = Color.White;
            _btnStressStop.Click += BtnStressStop_Click;
            stressButtons.Controls.Add(_btnStressStop, 3, 1);
            stressButtons.SetColumnSpan(_btnStressStop, 3);

            stressWrapper.Controls.Add(stressButtons, 0, 1);

            _lblStressLiveInfo = new Label
            {
                Text = "Готово до тестування · Повторне натискання вимикає тест",
                AutoEllipsis = true,
                Dock = DockStyle.Fill,
                Height = 20,
                ForeColor = TextSecondary,
                Margin = new Padding(4, 6, 4, 0)
            };
            stressWrapper.Controls.Add(_lblStressLiveInfo, 0, 2);

            layout.Controls.Add(stressCard, 0, 0);

            Panel summaryCard = CreateFillCard();
            summaryCard.Margin = new Padding(0);
            summaryCard.Padding = new Padding(12, 10, 12, 10);

            TableLayoutPanel summaryWrapper = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3
            };
            summaryWrapper.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            summaryWrapper.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            summaryWrapper.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            summaryCard.Controls.Add(summaryWrapper);

            Label lblSummaryTitle = CreateSectionTitle("Показники поточного сеансу");
            summaryWrapper.Controls.Add(lblSummaryTitle, 0, 0);

            TableLayoutPanel summaryGrid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 8
            };
            summaryGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 65F));
            summaryGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35F));
            for (int i = 0; i < 8; i++)
            {
                summaryGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 12.5F));
            }
            summaryWrapper.Controls.Add(summaryGrid, 0, 1);

            _lblSessionTime = AddSummaryRow(summaryGrid, 0, "Тривалість сеансу");
            _lblSessionPeakCpu = AddSummaryRow(summaryGrid, 1, "Пік температури CPU");
            _lblSessionPeakGpu = AddSummaryRow(summaryGrid, 2, "Пік температури GPU");
            _lblSessionAvgCpuLoad = AddSummaryRow(summaryGrid, 3, "Середнє навантаження CPU");
            _lblSessionAvgGpuLoad = AddSummaryRow(summaryGrid, 4, "Середнє навантаження GPU");
            _lblSessionAvgRamLoad = AddSummaryRow(summaryGrid, 5, "Середнє навантаження RAM");
            _lblSessionPeakRam = AddSummaryRow(summaryGrid, 6, "Пік використання RAM");
            _lblSessionSamples = AddSummaryRow(summaryGrid, 7, "Кількість замірів");

            FlowLayoutPanel footer = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                Margin = new Padding(0, 8, 0, 0)
            };
            summaryWrapper.Controls.Add(footer, 0, 2);

            _btnSaveReport = CreatePrimaryButton("Зберегти звіт (.CSV / .TXT)", AccentBlue);
            _btnSaveReport.Click += BtnSaveReport_Click;
            footer.Controls.Add(_btnSaveReport);

            layout.Controls.Add(summaryCard, 0, 1);
            return tab;
        }

        // =========================================================================
        // ВКЛАДКА 5: КОНСОЛЬ ESP
        // =========================================================================

        private TabPage BuildConsoleTab()
        {
            TabPage tab = new TabPage("Консоль ESP")
            {
                BackColor = BgCanvas,
                Padding = new Padding(8)
            };

            Panel consoleCard = CreateFillCard();
            consoleCard.Padding = new Padding(12, 10, 12, 10);
            tab.Controls.Add(consoleCard);

            TableLayoutPanel layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 3
            };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            consoleCard.Controls.Add(layout);

            Label lblHeader = CreateSectionTitle("Журнал обміну даними з ESP (UART / Serial)");
            layout.Controls.Add(lblHeader, 0, 0);

            _rtbEspLog = new RichTextBox
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                BackColor = Color.FromArgb(24, 26, 31),
                ForeColor = Color.White,
                BorderStyle = BorderStyle.None,
                Font = new Font("Consolas", 9.5F, FontStyle.Regular),
                WordWrap = false,
                HideSelection = false
            };
            layout.Controls.Add(_rtbEspLog, 0, 1);

            TableLayoutPanel controlsBar = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 3,
                RowCount = 1,
                Margin = new Padding(0, 8, 0, 0)
            };
            controlsBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            controlsBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            controlsBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));

            _btnLogPause = CreateSecondaryButton("Пауза");
            _btnLogPause.Margin = new Padding(0, 0, 6, 0);
            _btnLogPause.Click += BtnLogPause_Click;
            controlsBar.Controls.Add(_btnLogPause, 0, 0);

            Button btnLogClear = CreateSecondaryButton("Очистити");
            btnLogClear.Margin = new Padding(0, 0, 8, 0);
            btnLogClear.Click += BtnLogClear_Click;
            controlsBar.Controls.Add(btnLogClear, 1, 0);

            _txtManual = new TextBox
            {
                Dock = DockStyle.Fill,
                PlaceholderText = "Введіть команду для ESP та натисніть Enter...",
                Margin = new Padding(0, 3, 0, 3)
            };
            _txtManual.KeyDown += TxtManual_KeyDown;
            controlsBar.Controls.Add(_txtManual, 2, 0);

            layout.Controls.Add(controlsBar, 0, 2);
            return tab;
        }

        private void TxtManual_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                SendManualCommand();
            }
        }

        private void SendManualCommand()
        {
            string line = _txtManual.Text.Trim();
            if (line.Length == 0)
            {
                return;
            }

            if (!_serial.IsRunning)
            {
                AppendEspLog("--- Порт не запущено", DangerRed);
                return;
            }

            _serial.SendLine(line, SendPriority.High);
            _txtManual.Clear();
        }

        // =========================================================================
        // ДОПОМІЖНІ ФАБРИКИ ЕЛЕМЕНТІВ
        // =========================================================================

        private static Panel CreateAutoCard()
        {
            return new HairlinePanel
            {
                BackColor = BgCard,
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink
            };
        }

        private static Panel CreateFillCard()
        {
            return new HairlinePanel
            {
                BackColor = BgCard,
                Dock = DockStyle.Fill
            };
        }

        private Label CreateSectionTitle(string text)
        {
            return new Label
            {
                Text = text,
                Font = new Font(this.Font, FontStyle.Bold),
                ForeColor = TextSecondary,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 6)
            };
        }

        private Button CreatePrimaryButton(string text, Color accent)
        {
            Button btn = new Button
            {
                Text = text,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Anchor = AnchorStyles.Left | AnchorStyles.Right,
                Padding = new Padding(12, 6, 12, 6),
                FlatStyle = FlatStyle.Flat,
                BackColor = accent,
                ForeColor = Color.White,
                Font = new Font(this.Font, FontStyle.Bold),
                UseVisualStyleBackColor = false,
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = 1;
            btn.FlatAppearance.BorderColor = accent;
            return btn;
        }

        private Button CreateSecondaryButton(string text)
        {
            Button btn = new Button
            {
                Text = text,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Anchor = AnchorStyles.Left | AnchorStyles.Right,
                Padding = new Padding(11, 5, 11, 5),
                FlatStyle = FlatStyle.Flat,
                BackColor = BgSubtle,
                ForeColor = TextPrimary,
                Font = new Font(this.Font, FontStyle.Regular),
                UseVisualStyleBackColor = false,
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = 1;
            btn.FlatAppearance.BorderColor = BorderHairline;
            return btn;
        }

        private Button CreateCompactGridButton(string text)
        {
            Button btn = new Button
            {
                Text = text,
                Dock = DockStyle.Fill,
                Margin = new Padding(3),
                Padding = new Padding(6, 4, 6, 4),
                FlatStyle = FlatStyle.Flat,
                BackColor = BgSubtle,
                ForeColor = TextPrimary,
                Font = new Font(this.Font, FontStyle.Regular),
                UseVisualStyleBackColor = false,
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = 1;
            btn.FlatAppearance.BorderColor = BorderHairline;
            return btn;
        }

        private Button CreatePowerGridButton(string text)
        {
            Button btn = new Button
            {
                Text = text,
                Dock = DockStyle.Fill,
                Margin = new Padding(4),
                Padding = new Padding(8, 6, 8, 6),
                FlatStyle = FlatStyle.Flat,
                BackColor = BgSubtle,
                ForeColor = TextPrimary,
                Font = new Font(this.Font.FontFamily, 10.5F, FontStyle.Regular),
                UseVisualStyleBackColor = false,
                Cursor = Cursors.Hand
            };
            btn.FlatAppearance.BorderSize = 1;
            btn.FlatAppearance.BorderColor = BorderHairline;
            return btn;
        }

        private Panel CreateMetricCard(string title, out Label valueLabel, out SleekBar bar, out Label detailLabel, out Label extraLabel)
        {
            Panel card = CreateAutoCard();
            card.Margin = new Padding(4);

            TableLayoutPanel layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                ColumnCount = 2,
                RowCount = 4,
                Padding = new Padding(12, 8, 12, 10)
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 10F));
            card.Controls.Add(layout);

            Label titleLabel = new Label
            {
                Text = title,
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Font = new Font(this.Font, FontStyle.Bold),
                ForeColor = TextSecondary,
                Margin = new Padding(0, 0, 6, 2)
            };
            layout.Controls.Add(titleLabel, 0, 0);

            extraLabel = new Label
            {
                Text = "—",
                AutoSize = true,
                Anchor = AnchorStyles.Right,
                TextAlign = ContentAlignment.MiddleRight,
                AutoEllipsis = true,
                ForeColor = TextSecondary,
                Margin = new Padding(0, 0, 0, 2)
            };
            layout.Controls.Add(extraLabel, 1, 0);

            valueLabel = new Label
            {
                Text = "—",
                AutoSize = true,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Segoe UI", 20F, FontStyle.Bold),
                ForeColor = TextPrimary,
                Margin = new Padding(0, 2, 0, 2)
            };
            layout.Controls.Add(valueLabel, 0, 1);
            layout.SetColumnSpan(valueLabel, 2);

            detailLabel = new Label
            {
                Text = "Навантаження: —",
                AutoSize = true,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true,
                ForeColor = TextSecondary,
                Margin = new Padding(0, 0, 0, 6)
            };
            layout.Controls.Add(detailLabel, 0, 2);
            layout.SetColumnSpan(detailLabel, 2);

            bar = new SleekBar
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 2, 0, 0)
            };
            layout.Controls.Add(bar, 0, 3);
            layout.SetColumnSpan(bar, 2);

            return card;
        }

        private Button CreateStressButton(string text, Color activeColor)
        {
            Button button = new Button
            {
                Text = text,
                Dock = DockStyle.Fill,
                Margin = new Padding(3),
                Padding = new Padding(6, 4, 6, 4),
                Font = new Font(this.Font, FontStyle.Bold),
                FlatStyle = FlatStyle.Flat,
                UseVisualStyleBackColor = false,
                Cursor = Cursors.Hand,
                Tag = activeColor
            };
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.BorderColor = BorderHairline;
            SetStressButtonState(button, false);
            return button;
        }

        private static void SetStressButtonState(Button button, bool active)
        {
            Color activeColor = button.Tag is Color color ? color : Color.MediumSeaGreen;
            button.BackColor = active ? activeColor : BgSubtle;
            button.ForeColor = active ? Color.White : TextPrimary;
        }

        private static bool HasTarget(string status, string target)
        {
            if (string.IsNullOrEmpty(status))
            {
                return false;
            }

            string[] parts = status.Split('+');
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i] == target)
                {
                    return true;
                }
            }

            return false;
        }

        private void StressUiTimer_Tick(object? sender, EventArgs e)
        {
            UpdateStressButtons();
            UpdateSessionSummary();
        }

        private void UpdateStressButtons()
        {
            if (_core == null || _btnStressCpu == null)
            {
                return;
            }

            string status = _core.Stress.GetActiveStatus();
            bool cpu = HasTarget(status, StressManager.TargetCpu);
            bool gpu = HasTarget(status, StressManager.TargetGpu);
            bool ram = HasTarget(status, StressManager.TargetRam);

            SetStressButtonState(_btnStressCpu, cpu);
            SetStressButtonState(_btnStressGpu, gpu);
            SetStressButtonState(_btnStressRam, ram);
            SetStressButtonState(_btnStressAll, cpu && gpu && ram);

            UpdateStressLiveStatus(cpu, gpu, ram);
        }

        private void UpdateStressLiveStatus(bool cpu, bool gpu, bool ram)
        {
            if (_lblStressLiveInfo == null)
            {
                return;
            }

            List<string> parts = new List<string>(3);

            if (cpu)
            {
                parts.Add("CPU: " + _core.Stress.Cpu.ThreadCount + " пот.");
            }

            if (gpu)
            {
                GpuStressor g = _core.Stress.Gpu;
                parts.Add(g.IsFallback ? "GPU: CPU-fallback" : "GPU: FurMark 2");
            }

            if (ram)
            {
                RamStressor r = _core.Stress.Ram;
                double ramGb = r.AllocatedBytes / (1024.0 * 1024.0 * 1024.0);
                double speedGb = r.ThroughputMBps / 1024.0;
                parts.Add(string.Format(
                    CultureInfo.InvariantCulture,
                    "RAM TM5: {0:0.0} ГБ · Цикл {1} · {2} · {3:0.0} ГБ/с · Пом: {4}",
                    ramGb,
                    r.CompletedCycles + 1,
                    r.CurrentPatternName,
                    speedGb,
                    r.ErrorCount));
            }

            string? error = _core.Stress.Gpu.LastError ?? _core.Stress.Ram.LastError ?? _core.Stress.Cpu.LastError;
            bool hasAnyError = _core.Stress.Ram.ErrorCount > 0 || !string.IsNullOrWhiteSpace(error);

            _lblStressLiveInfo.ForeColor = hasAnyError ? DangerRed : (parts.Count > 0 ? TextPrimary : TextSecondary);

            if (parts.Count > 0)
            {
                _lblStressLiveInfo.Text = string.Join("  |  ", parts);
            }
            else if (!string.IsNullOrWhiteSpace(error))
            {
                _lblStressLiveInfo.Text = error;
            }
            else
            {
                _lblStressLiveInfo.Text = "Готово до тестування · Повторне натискання вимикає тест";
            }
        }

        private Label AddSummaryRow(TableLayoutPanel grid, int row, string caption)
        {
            Label name = new Label
            {
                Text = caption,
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font(this.Font, FontStyle.Regular),
                ForeColor = TextPrimary,
                Margin = new Padding(0, 2, 10, 2)
            };
            grid.Controls.Add(name, 0, row);

            Label value = new Label
            {
                Text = "—",
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleRight,
                Font = new Font("Segoe UI", 10.5F, FontStyle.Bold),
                ForeColor = AccentBlue,
                Margin = new Padding(0, 2, 0, 2)
            };
            grid.Controls.Add(value, 1, row);

            return value;
        }

        // =========================================================================
        // ОБРОБНИКИ ПОДІЙ ТА ОНОВЛЕННЯ ДАНИХ
        // =========================================================================

        private void Tabs_SelectedIndexChanged(object? sender, EventArgs e)
        {
            UpdateSessionSummary();
        }

        private void UpdateSessionSummary()
        {
            if (_core == null || _lblSessionTime == null)
            {
                return;
            }

            SessionStats stats = _core.Stats;
            _lblSessionTime.Text = FormatSessionDuration(stats.Elapsed);
            _lblSessionPeakCpu.Text = FormatTemperature(stats.MaxCpuTemperature);
            _lblSessionPeakGpu.Text = FormatTemperature(stats.MaxGpuTemperature);
            _lblSessionAvgCpuLoad.Text = FormatPercent(stats.AvgCpuLoad);
            _lblSessionAvgGpuLoad.Text = FormatPercent(stats.AvgGpuLoad);
            _lblSessionAvgRamLoad.Text = FormatPercent(stats.AvgRamLoad);
            _lblSessionPeakRam.Text = stats.MaxRamUsedGb.ToString("0.0", CultureInfo.InvariantCulture) + " ГБ";
            _lblSessionSamples.Text = stats.SampleCount.ToString(CultureInfo.InvariantCulture);
        }

        private static string FormatSessionDuration(TimeSpan elapsed)
        {
            if (elapsed < TimeSpan.Zero)
            {
                elapsed = TimeSpan.Zero;
            }

            return elapsed.TotalHours >= 1
                ? string.Format(
                    CultureInfo.InvariantCulture,
                    "{0:00}:{1:00}:{2:00}",
                    (int)elapsed.TotalHours,
                    elapsed.Minutes,
                    elapsed.Seconds)
                : string.Format(
                    CultureInfo.InvariantCulture,
                    "{0:00}:{1:00}",
                    elapsed.Minutes,
                    elapsed.Seconds);
        }

        private static string FormatTemperature(int value)
        {
            return value > 0
                ? value.ToString(CultureInfo.InvariantCulture) + " °C"
                : "Н/Д";
        }

        private static string FormatPercent(double value)
        {
            return value.ToString("0.0", CultureInfo.InvariantCulture) + " %";
        }

        private void BtnSaveReport_Click(object? sender, EventArgs e)
        {
            if (_core == null)
            {
                return;
            }

            using (SaveFileDialog dialog = new SaveFileDialog())
            {
                dialog.Title = "Збереження звіту сеансу";
                dialog.Filter = "CSV-файл (*.csv)|*.csv|Текстовий файл (*.txt)|*.txt";
                dialog.FileName = Path.GetFileNameWithoutExtension(
                    SessionReport.SuggestFileName(DateTime.Now));
                dialog.AddExtension = true;
                dialog.OverwritePrompt = true;

                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }

                try
                {
                    DateTime now = DateTime.Now;
                    bool asText = dialog.FilterIndex == 2 ||
                        string.Equals(Path.GetExtension(dialog.FileName), ".txt", StringComparison.OrdinalIgnoreCase);

                    string content = asText
                        ? SessionReport.BuildText(_core.Stats, now)
                        : SessionReport.BuildCsv(_core.Stats, now);

                    File.WriteAllText(dialog.FileName, content, new UTF8Encoding(true));
                    AppendEspLog("--- Звіт збережено: " + dialog.FileName, Color.Gray);

                    MessageBox.Show(
                        this,
                        "Звіт збережено:\r\n" + dialog.FileName,
                        "Звіт сеансу",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(
                        this,
                        "Не вдалося зберегти звіт: " + ex.Message,
                        "Звіт сеансу",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                }
            }
        }

        private void Form1_Shown(object? sender, EventArgs e)
        {
            RefreshPorts();
            _core.UiHidden = UiHidden;
            _core.Start();

            RefreshTrayAutostartState();

            int currentBrightness = _core.GetBrightness();
            if (currentBrightness >= 0 && currentBrightness <= 100)
            {
                _isUpdatingFromSystem = true;
                _tbBrightness.Value = currentBrightness;
                _lblBrightnessVal.Text = currentBrightness + "%";
                _isUpdatingFromSystem = false;
            }

            if (!_isMonitoring)
            {
                BtnStart_Click(this, EventArgs.Empty);
            }

            LvTasks_Resize(this, EventArgs.Empty);
            _stressUiTimer.Start();
            UpdateStressButtons();
            UpdateSessionSummary();
        }

        private void RefreshPorts()
        {
            RefreshPorts(string.Empty);
        }

        private void RefreshPorts(string desiredPort)
        {
            _cmbPort.Items.Clear();
            _cmbPort.Items.Add("Авто (ESP32 / CH340)");

            foreach (string port in SerialManager.GetPortNames())
            {
                _cmbPort.Items.Add(port);
            }

            string preferred = desiredPort;
            if (string.IsNullOrEmpty(preferred))
            {
                preferred = _core.Config.Port;
            }

            if (string.IsNullOrEmpty(preferred))
            {
                preferred = SerialManager.FindCh340Port() ?? string.Empty;
            }

            int index = preferred.Length > 0 ? _cmbPort.Items.IndexOf(preferred) : 0;
            _cmbPort.SelectedIndex = index >= 0 ? index : 0;
        }

        private void SetPort(string port)
        {
            if (_core.Config.Port == port)
            {
                return;
            }

            _core.Config.Port = port;
            _core.Config.Save();
        }

        private void CmbPort_SelectionChangeCommitted(object? sender, EventArgs e)
        {
            SetPort(_cmbPort.SelectedIndex <= 0
                ? string.Empty
                : (_cmbPort.SelectedItem as string ?? string.Empty));
        }

        private void BtnConnect_Click(object? sender, EventArgs e)
        {
            if (_serial.IsRunning)
            {
                _serial.Stop();
                _btnConnect.Text = "Підключити";
                _btnConnect.BackColor = AccentBlue;
                _btnConnect.FlatAppearance.BorderColor = AccentBlue;
                _lblSerialStatus.Text = "Відключено";
                _lblSerialStatus.ForeColor = DangerRed;
                _statusDot.BackColor = DangerRed;
                AppendEspLog("--- Зупинено вручну", Color.Gray);
                return;
            }

            StartSerialFromSelection();
        }

        private void StartSerialFromSelection()
        {
            string port = _cmbPort.SelectedIndex <= 0
                ? string.Empty
                : (_cmbPort.SelectedItem as string ?? string.Empty);

            _serial.Start(port, _core.Config.Baud);
            _btnConnect.Text = "Відключити";
            _btnConnect.BackColor = DangerRed;
            _btnConnect.FlatAppearance.BorderColor = DangerRed;
            _lblSerialStatus.Text = port.Length == 0 ? "Очікування плати..." : "Очікування " + port + "...";
            _lblSerialStatus.ForeColor = Color.DarkOrange;
            _statusDot.BackColor = Color.DarkOrange;
            AppendEspLog(
                "--- Старт, порт: " + (port.Length == 0 ? "авто ESP32/CH340" : port) +
                ", " + _core.Config.Baud,
                Color.Gray);
        }

        private void BtnLogPause_Click(object? sender, EventArgs e)
        {
            _espLogPaused = !_espLogPaused;
            _btnLogPause.Text = _espLogPaused ? "Продовжити" : "Пауза";
        }

        private void BtnLogClear_Click(object? sender, EventArgs e)
        {
            _rtbEspLog.Clear();
        }

        private void Serial_ConnectionChanged(bool isConnected, string portName)
        {
            PostToUi(() =>
            {
                _lblSerialStatus.Text = isConnected
                    ? "Підключено: " + portName
                    : "Немає зв'язку, перепідключення...";
                _lblSerialStatus.ForeColor = isConnected ? Color.Green : DangerRed;
                _statusDot.BackColor = isConnected ? Color.Green : DangerRed;
                AppendEspLog(isConnected ? "--- Підключено " + portName : "--- Відключено " + portName, Color.Gray);
            });
        }

        private void Serial_LineReceived(string line)
        {
            PostToUi(() => AppendEspLog("RX  " + line, Color.LightGreen));
        }

        private void Serial_LineSent(string line)
        {
            PostToUi(() => AppendEspLog("TX  " + line, Color.LightSkyBlue));
        }

        private void AppendEspLog(string text, Color color)
        {
            if (_espLogPaused || _rtbEspLog.IsDisposed)
            {
                return;
            }

            if (!this.Visible || this.WindowState == FormWindowState.Minimized)
            {
                return;
            }

            _rtbEspLog.SelectionStart = _rtbEspLog.TextLength;
            _rtbEspLog.SelectionLength = 0;
            _rtbEspLog.SelectionColor = color;
            _rtbEspLog.AppendText(DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + "  " + text + Environment.NewLine);

            TrimEspLog();

            _rtbEspLog.SelectionStart = _rtbEspLog.TextLength;
            _rtbEspLog.ScrollToCaret();
        }

        private void TrimEspLog()
        {
            int lineCount = _rtbEspLog.Lines.Length;
            if (lineCount <= EspLogMaxLines)
            {
                return;
            }

            int excess = lineCount - EspLogMaxLines;
            int cutIndex = _rtbEspLog.GetFirstCharIndexFromLine(excess);
            if (cutIndex <= 0)
            {
                return;
            }

            _rtbEspLog.SelectionStart = 0;
            _rtbEspLog.SelectionLength = cutIndex;
            _rtbEspLog.SelectedText = string.Empty;

            _rtbEspLog.SelectionStart = _rtbEspLog.TextLength;
            _rtbEspLog.SelectionLength = 0;
        }

        private void BtnStart_Click(object? sender, EventArgs e)
        {
            _isMonitoring = !_isMonitoring;
            _core.SetActivePage(_isMonitoring ? "all" : "none");

            if (_isMonitoring)
            {
                _btnStart.Text = "Зупинити моніторинг заліза";
                _btnStart.BackColor = DangerRed;
                _btnStart.FlatAppearance.BorderColor = DangerRed;
            }
            else
            {
                _btnStart.Text = "Почати моніторинг заліза";
                _btnStart.BackColor = AccentBlue;
                _btnStart.FlatAppearance.BorderColor = AccentBlue;
                SetTasksPlaceholder("Моніторинг процесів на паузі.");
            }
        }

        private void BtnResetSession_Click(object? sender, EventArgs e)
        {
            _core.ResetSession();
            UpdateSessionSummary();
            AppendEspLog("--- Сеанс скинуто", Color.Gray);
        }

        private void BtnStressCpu_Click(object? sender, EventArgs e) => ToggleStress(StressManager.TargetCpu);
        private void BtnStressGpu_Click(object? sender, EventArgs e) => ToggleStress(StressManager.TargetGpu);
        private void BtnStressRam_Click(object? sender, EventArgs e) => ToggleStress(StressManager.TargetRam);
        private void BtnStressAll_Click(object? sender, EventArgs e) => ToggleStress(StressManager.TargetAll);

        private void BtnStressStop_Click(object? sender, EventArgs e)
        {
            SetStressControlsEnabled(false);

            Task.Run(() =>
            {
                try
                {
                    _core.StopStress();
                    _core.Stress.StopAll();
                }
                catch (Exception ex)
                {
                    PostToUi(() => MessageBox.Show(
                        this,
                        "Не вдалося зупинити тести: " + ex.Message,
                        "Стрес-тест",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error));
                }
                finally
                {
                    PostToUi(() =>
                    {
                        SetStressControlsEnabled(true);
                        UpdateStressButtons();
                    });
                }
            });
        }

        private void SetStressControlsEnabled(bool enabled)
        {
            _btnStressCpu.Enabled = enabled;
            _btnStressGpu.Enabled = enabled;
            _btnStressRam.Enabled = enabled;
            _btnStressAll.Enabled = enabled;
            _btnStressStop.Enabled = enabled;
        }

        private void ToggleStress(string target)
        {
            SetStressControlsEnabled(false);

            Task.Run(() =>
            {
                try
                {
                    StressManager stress = _core.Stress;
                    bool shouldStop = target switch
                    {
                        StressManager.TargetCpu => stress.Cpu.IsCpuRunning,
                        StressManager.TargetGpu => stress.Gpu.IsGpuRunning,
                        StressManager.TargetRam => stress.Ram.IsRamRunning,
                        StressManager.TargetAll => stress.Cpu.IsCpuRunning && stress.Gpu.IsGpuRunning && stress.Ram.IsRamRunning,
                        _ => false
                    };

                    if (shouldStop)
                    {
                        if (target == StressManager.TargetAll)
                        {
                            _core.StopStress();
                            stress.StopAll();
                        }
                        else
                        {
                            stress.StopTest(target);
                            if (stress.GetActiveStatus() == StressManager.StatusNone)
                            {
                                _core.StopStress();
                            }
                        }
                    }
                    else
                    {
                        _core.StartStress(target);
                    }
                }
                catch (Exception ex)
                {
                    PostToUi(() => MessageBox.Show(
                        this,
                        "Помилка керування стрес-тестом: " + ex.Message,
                        "Стрес-тест",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error));
                }
                finally
                {
                    PostToUi(() =>
                    {
                        SetStressControlsEnabled(true);
                        UpdateStressButtons();
                    });
                }
            });
        }

        private void BtnPrev_Click(object? sender, EventArgs e) => _core.MediaPrev(CommandSource.Form);
        private void BtnPlay_Click(object? sender, EventArgs e) => _core.MediaPlayPause(CommandSource.Form);
        private void BtnNext_Click(object? sender, EventArgs e) => _core.MediaNext(CommandSource.Form);

        private void TbBrightness_Scroll(object? sender, EventArgs e)
        {
            _lblBrightnessVal.Text = _tbBrightness.Value + "%";
            if (_isUpdatingFromSystem) return;
            _core.SetBrightness(CommandSource.Form, _tbBrightness.Value);
        }

        private void BtnLock_Click(object? sender, EventArgs e) => _core.LockPC(CommandSource.Form);
        private void BtnScreenOff_Click(object? sender, EventArgs e) => _core.TurnOffMonitor(CommandSource.Form);

        private void BtnSleep_Click(object? sender, EventArgs e)
        {
            DialogResult dialogResult = MessageBox.Show("Перевести комп'ютер у сон?", "Підтвердження", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (dialogResult == DialogResult.Yes)
            {
                _core.SleepPC(CommandSource.Form);
            }
        }

        private void BtnShutdown_Click(object? sender, EventArgs e)
        {
            DialogResult dialogResult = MessageBox.Show("Ви дійсно хочете вимкнути комп'ютер?", "Підтвердження", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (dialogResult == DialogResult.Yes)
            {
                _core.ShutdownPC(CommandSource.Form);
            }
        }

        private void TbVolume_Scroll(object? sender, EventArgs e)
        {
            _lblVolumeVal.Text = _tbVolume.Value + "%";
            if (_isUpdatingFromSystem) return;
            _core.SetMasterVolume(CommandSource.Form, _tbVolume.Value);
        }

        private void ChkMute_CheckedChanged(object? sender, EventArgs e)
        {
            if (_isUpdatingFromSystem) return;
            _core.SetMute(CommandSource.Form, _chkMute.Checked);
        }

        private void ChkMicMute_CheckedChanged(object? sender, EventArgs e)
        {
            if (_isUpdatingFromSystem) return;
            _core.SetMicMute(CommandSource.Form, _chkMicMute.Checked);
        }

        private void AppVolume_Scroll(object? sender, EventArgs e)
        {
            if (_isUpdatingFromSystem) return;
            TrackBar tb = (TrackBar)sender;
            string processName = (string)tb.Tag!;
            _core.SetAppVolume(CommandSource.Form, processName, tb.Value);
        }

        private void AppMute_CheckedChanged(object? sender, EventArgs e)
        {
            if (_isUpdatingFromSystem) return;
            CheckBox chk = (CheckBox)sender;
            string processName = (string)chk.Tag!;
            _core.SetAppMute(CommandSource.Form, processName, chk.Checked);
        }

        private void PostToUi(Action action)
        {
            if (IsDisposed || !IsHandleCreated)
            {
                return;
            }

            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke(action);
                }
                catch (InvalidOperationException)
                {
                }
                return;
            }

            action();
        }

        private void Core_TelemetryUpdated(TelemetryData data) => PostToUi(() => RenderTelemetry(data));

        private void Core_TrafficUpdated(double downloadMBps, double uploadMBps)
        {
            PostToUi(() =>
            {
                _downloadMBps = downloadMBps;
                _uploadMBps = uploadMBps;
                RenderNetwork();
            });
        }

        private void Core_NetworkUpdated(string appName, string ip, int ping, string country)
        {
            PostToUi(() =>
            {
                if (appName == NetworkMonitor.NoActiveApp)
                {
                    _lastPingStr = "Очікування ігрової активності...";
                }
                else
                {
                    string pingStr = ping < 0 ? "N/A" : ping + " ms";
                    _lastPingStr = string.Format("[{0}] Сервер: {1} | Ping: {2} | {3}", appName.ToUpper(), ip, pingStr, country);
                }

                RenderNetwork();
            });
        }

        private void Core_MasterAudioChanged(float volume, bool isMuted) => PostToUi(() => RenderMasterAudio(volume, isMuted));
        private void Core_MicChanged(bool isMuted) => PostToUi(() => RenderMic(isMuted));
        private void Core_AppAudioChanged(List<AudioSessionInfo> sessions) => PostToUi(() => RenderApps(sessions));
        private void Core_TrackChanged(TrackState track) => PostToUi(() => RenderTrack(track));
        private void Core_ProcessesUpdated(List<ProcessInfo> processes) => PostToUi(() => RenderProcesses(processes));

        private bool UiHidden => !this.Visible || this.WindowState == FormWindowState.Minimized;

        private void RenderTelemetry(TelemetryData data)
        {
            if (UiHidden)
            {
                return;
            }

            RenderMetricCards(data);
            UpdateCharts(data);
            UpdateSessionSummary();
        }

        private void UpdateCharts(TelemetryData latest)
        {
            if (_core == null || _tempChart == null || _loadChart == null)
            {
                return;
            }

            SessionStats stats = _core.Stats;
            _tempChart.SetValues(0, ToDoubleArray(stats.CpuTemperatureHistory));
            _tempChart.SetValues(1, ToDoubleArray(stats.GpuTemperatureHistory));

            IReadOnlyList<LoadSample> loads = stats.LoadHistory;
            double[] cpuLoads = new double[loads.Count];
            double[] gpuLoads = new double[loads.Count];
            double[] ramLoads = new double[loads.Count];

            for (int i = 0; i < loads.Count; i++)
            {
                cpuLoads[i] = loads[i].CpuLoad;
                gpuLoads[i] = loads[i].GpuLoad;
                ramLoads[i] = loads[i].RamLoad;
            }

            _loadChart.SetValues(0, cpuLoads);
            _loadChart.SetValues(1, gpuLoads);
            _loadChart.SetValues(2, ramLoads);

            string cpuT = latest.CpuTemperature > 0 ? latest.CpuTemperature + " °C" : "N/A";
            string gpuT = latest.GpuTemperature > 0 ? latest.GpuTemperature + " °C" : "N/A";

            _lblTempCpuStat.Text = string.Format(
                CultureInfo.InvariantCulture,
                "CPU: {0} (пік {1})",
                cpuT,
                FormatTemperature(stats.MaxCpuTemperature));

            _lblTempGpuStat.Text = string.Format(
                CultureInfo.InvariantCulture,
                "GPU: {0} (пік {1})",
                gpuT,
                FormatTemperature(stats.MaxGpuTemperature));

            _lblLoadCpuStat.Text = string.Format(
                CultureInfo.InvariantCulture,
                "CPU: {0}%",
                Math.Clamp(latest.CpuLoad, 0, 100));

            _lblLoadGpuStat.Text = string.Format(
                CultureInfo.InvariantCulture,
                "GPU: {0}%",
                Math.Clamp(latest.GpuLoad, 0, 100));

            _lblLoadRamStat.Text = string.Format(
                CultureInfo.InvariantCulture,
                "RAM: {0}%",
                Math.Clamp(latest.RamUsagePercent, 0, 100));
        }

        private static double[] ToDoubleArray(IReadOnlyList<int> values)
        {
            double[] result = new double[values.Count];
            for (int i = 0; i < values.Count; i++)
            {
                result[i] = values[i];
            }

            return result;
        }

        private void RenderMetricCards(TelemetryData data)
        {
            _lblCpuTemp.Text = data.CpuTemperature > 0 ? data.CpuTemperature + " °C" : "N/A";
            _lblGpuTemp.Text = data.GpuTemperature > 0 ? data.GpuTemperature + " °C" : "N/A";
            _lblRamUsage.Text = Math.Clamp(data.RamUsagePercent, 0, 100) + " %";

            int cpuLoad = Math.Clamp(data.CpuLoad, 0, 100);
            int gpuLoad = Math.Clamp(data.GpuLoad, 0, 100);
            int ramLoad = Math.Clamp(data.RamUsagePercent, 0, 100);

            _barCpuLoad.Value = cpuLoad;
            _barGpuLoad.Value = gpuLoad;
            _barRamLoad.Value = ramLoad;

            _lblCpuLoad.Text = "Навантаження: " + cpuLoad + " %";
            _lblGpuLoad.Text = "Навантаження: " + gpuLoad + " %" +
                (data.GpuTempIsEstimated ? " (iGPU)" : string.Empty);
            _lblRamDetail.Text = string.Format(
                CultureInfo.InvariantCulture,
                "{0:0.0} / {1:0.0} ГБ",
                Math.Max(0.0, data.RamUsedGB),
                Math.Max(0.0, data.RamTotalGB));

            _lblCpuExtra.Text = string.Format(
                CultureInfo.InvariantCulture,
                "{0} MHz · {1}",
                Math.Max(0, data.CpuClock),
                FormatPower(data.CpuPowerWatts));
            _lblGpuExtra.Text = string.Format(
                CultureInfo.InvariantCulture,
                "{0} MHz · {1}",
                Math.Max(0, data.GpuClock),
                FormatPower(data.GpuPowerWatts));
            _lblRamExtra.Text = data.RamSpeedMts > 0
                ? data.RamSpeedMts.ToString(CultureInfo.InvariantCulture) + " MT/s"
                : "—";
        }

        private static string FormatPower(int watts)
        {
            return watts >= 0
                ? watts.ToString(CultureInfo.InvariantCulture) + " W"
                : "н/д";
        }

        private void RenderProcesses(List<ProcessInfo> topProcs)
        {
            if (topProcs == null || topProcs.Count == 0)
            {
                SetTasksPlaceholder("Немає активних процесів.");
                return;
            }

            _lvTasks.BeginUpdate();
            _lvTasks.Items.Clear();

            for (int i = 0; i < topProcs.Count; i++)
            {
                ProcessInfo pInfo = topProcs[i];
                long mb = pInfo.RamBytes / 1024 / 1024;

                ListViewItem item = new ListViewItem((i + 1).ToString(CultureInfo.InvariantCulture) + ".");
                item.SubItems.Add(pInfo.Name);
                item.SubItems.Add(mb.ToString(CultureInfo.InvariantCulture) + " MB");
                _lvTasks.Items.Add(item);
            }

            _lvTasks.EndUpdate();
            LvTasks_Resize(this, EventArgs.Empty);
        }

        private void RenderNetwork()
        {
            if (UiHidden)
            {
                return;
            }

            _txtNetwork.Text = _lastPingStr + string.Format("\r\nЗавантаження: {0:0.0} MB/s  |  Віддача: {1:0.0} MB/s", _downloadMBps, _uploadMBps);
        }

        private void RenderMasterAudio(float volume, bool isMuted)
        {
            if (UiHidden)
            {
                return;
            }

            _isUpdatingFromSystem = true;
            int vol = Math.Clamp((int)Math.Round(volume), 0, 100);
            _tbVolume.Value = vol;
            _lblVolumeVal.Text = vol + "%";
            _chkMute.Checked = isMuted;
            _isUpdatingFromSystem = false;
        }

        private void RenderMic(bool isMuted)
        {
            if (UiHidden)
            {
                return;
            }

            _isUpdatingFromSystem = true;
            _chkMicMute.Checked = isMuted;
            _isUpdatingFromSystem = false;
        }

        private void PnlApps_Resize(object? sender, EventArgs e)
        {
            int itemWidth = GetAppItemWidth();
            foreach (Panel panel in _appPanels.Values)
            {
                panel.Width = itemWidth;
            }
        }

        private int GetAppItemWidth()
        {
            return Math.Max(220, _pnlApps.ClientSize.Width - 28);
        }

        private void RenderApps(List<AudioSessionInfo> currentSessions)
        {
            if (UiHidden)
            {
                return;
            }

            List<string> namesToRemove = new List<string>();
            foreach (string existingName in _appPanels.Keys)
            {
                bool found = false;
                foreach (AudioSessionInfo session in currentSessions)
                {
                    if (string.Equals(session.ProcessName, existingName, StringComparison.OrdinalIgnoreCase))
                    {
                        found = true;
                        break;
                    }
                }
                if (!found) namesToRemove.Add(existingName);
            }

            foreach (string name in namesToRemove)
            {
                Panel panel = _appPanels[name];
                _pnlApps.Controls.Remove(panel);
                _appPanels.Remove(name);
                panel.Dispose();
            }

            foreach (AudioSessionInfo session in currentSessions)
            {
                if (_appPanels.TryGetValue(session.ProcessName, out Panel? p))
                {
                    TrackBar? tb = p.Controls.Find("tb_" + session.ProcessName, true).Length > 0
                        ? p.Controls.Find("tb_" + session.ProcessName, true)[0] as TrackBar
                        : null;
                    CheckBox? chk = p.Controls.Find("chk_" + session.ProcessName, true).Length > 0
                        ? p.Controls.Find("chk_" + session.ProcessName, true)[0] as CheckBox
                        : null;

                    if (tb != null && chk != null)
                    {
                        int volume = (int)Math.Round(session.Volume);
                        if (tb.Value != volume || chk.Checked != session.IsMuted)
                        {
                            _isUpdatingFromSystem = true;
                            if (tb.Value != volume) tb.Value = volume;
                            if (chk.Checked != session.IsMuted) chk.Checked = session.IsMuted;
                            _isUpdatingFromSystem = false;
                        }
                    }
                }
                else
                {
                    Panel newPanel = CreateAppControlPanel(session);
                    _appPanels.Add(session.ProcessName, newPanel);
                    _pnlApps.Controls.Add(newPanel);
                }
            }
        }

        private void BtnRefreshProcs_Click(object? sender, EventArgs e)
        {
            SetTasksPlaceholder("Оновлення списку процесів...");
            _core.RefreshProcesses();
        }

        private Panel CreateAppControlPanel(AudioSessionInfo info)
        {
            Panel card = CreateFillCard();
            card.Name = "pnl_" + info.ProcessName;
            card.Width = GetAppItemWidth();
            card.Height = 60;
            card.Margin = new Padding(0, 0, 0, 6);
            card.Padding = new Padding(10, 5, 10, 5);

            TableLayoutPanel grid = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 2
            };
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            card.Controls.Add(grid);

            Label lbl = new Label
            {
                Text = info.ProcessName,
                Font = new Font(this.Font, FontStyle.Bold),
                AutoEllipsis = true,
                Dock = DockStyle.Fill,
                Margin = new Padding(0)
            };
            grid.Controls.Add(lbl, 0, 0);
            grid.SetColumnSpan(lbl, 2);

            TrackBar tb = new TrackBar
            {
                Name = "tb_" + info.ProcessName,
                Tag = info.ProcessName,
                Minimum = 0,
                Maximum = 100,
                TickFrequency = 10,
                TickStyle = TickStyle.None,
                Value = (int)Math.Round(info.Volume),
                Dock = DockStyle.Fill,
                Height = 26,
                Margin = new Padding(0, 2, 0, 0)
            };
            tb.Scroll += AppVolume_Scroll;
            grid.Controls.Add(tb, 0, 1);

            CheckBox chk = new CheckBox
            {
                Name = "chk_" + info.ProcessName,
                Tag = info.ProcessName,
                Text = "Mute",
                AutoSize = true,
                Anchor = AnchorStyles.Right,
                Checked = info.IsMuted,
                Margin = new Padding(10, 2, 0, 0)
            };
            chk.CheckedChanged += AppMute_CheckedChanged;
            grid.Controls.Add(chk, 1, 1);

            return card;
        }

        private void RenderTrack(TrackState track)
        {
            if (UiHidden)
            {
                return;
            }

            _lblTrackTitle.Text = string.IsNullOrWhiteSpace(track.Title)
                ? "Трек не відтворюється"
                : track.Title;

            _lblTrackArtist.Text = string.IsNullOrWhiteSpace(track.Artist)
                ? "Немає активного медіа"
                : track.Artist;

            Image? newImage = null;

            if (track.AlbumArt != null && track.AlbumArt.Length > 0)
            {
                try
                {
                    using (MemoryStream stream = new MemoryStream(track.AlbumArt))
                    using (Image image = Image.FromStream(stream))
                    {
                        newImage = new Bitmap(image);
                    }
                }
                catch
                {
                }
            }

            Image? oldImage = _picAlbumArt.Image;
            _picAlbumArt.Image = newImage;
            oldImage?.Dispose();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_reallyExit && e.CloseReason == CloseReason.UserClosing)
            {
                Settings settings = _core.Config;
                if (settings.CloseToTray)
                {
                    e.Cancel = true;
                    HideToTray();
                    return;
                }
            }

            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
            }

            _stressUiTimer?.Stop();
            _stressUiTimer?.Dispose();

            try
            {
                _core?.StopStress();
                _core?.Stress.StopAll();
            }
            catch (Exception ex)
            {
                Log.Info("Помилка зупинки стрес-тестів під час виходу: " + ex.Message);
            }

            try
            {
                _bridge?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Info("Помилка зупинки мосту пристрою: " + ex.Message);
            }

            try
            {
                _serial?.Stop();
                _serial?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Info("Помилка зупинки COM-порту: " + ex.Message);
            }

            try
            {
                _core?.Dispose();
            }
            catch (Exception ex)
            {
                Log.Info("Помилка зупинки ядра сервера: " + ex.Message);
            }

            _picAlbumArt?.Image?.Dispose();
            _trayIcon?.Dispose();
            _trayMenu?.Dispose();
            base.OnFormClosing(e);
        }

        private sealed class HairlinePanel : Panel
        {
            public HairlinePanel()
            {
                SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer, true);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                using (Pen pen = new Pen(BorderHairline, 1F))
                {
                    e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
                }
            }
        }

        private sealed class SleekBar : Control
        {
            private int _value;

            public SleekBar()
            {
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                Height = 6;
            }

            public int Value
            {
                get => _value;
                set
                {
                    int clamped = Math.Clamp(value, 0, 100);
                    if (_value != clamped)
                    {
                        _value = clamped;
                        Invalidate();
                    }
                }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
                int barHeight = 6;
                int y = (Height - barHeight) / 2;

                using (SolidBrush trackBrush = new SolidBrush(Color.FromArgb(228, 231, 236)))
                {
                    e.Graphics.FillRectangle(trackBrush, 0, y, Width, barHeight);
                }

                if (_value > 0 && Width > 0)
                {
                    int fillWidth = (int)Math.Round(Width * (_value / 100.0));
                    Color fillColor = _value >= 90
                        ? Color.FromArgb(220, 38, 38)
                        : _value >= 75
                            ? Color.FromArgb(217, 119, 6)
                            : Color.FromArgb(37, 99, 235);

                    using (SolidBrush fillBrush = new SolidBrush(fillColor))
                    {
                        e.Graphics.FillRectangle(fillBrush, 0, y, Math.Max(2, fillWidth), barHeight);
                    }
                }
            }
        }
    }
}
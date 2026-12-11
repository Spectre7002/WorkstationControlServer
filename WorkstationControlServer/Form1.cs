using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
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
using System.IO;
using System.Text;

namespace WorkstationControlServer
{
    public partial class Form1 : Form
    {
        private ServerCore _core;

        private TextBox _txtTasks;
        private TextBox _txtNetwork;
        private Button _btnStart;

        private TrackBar _tbBrightness;
        private TrackBar _tbVolume;
        private CheckBox _chkMute;
        private CheckBox _chkMicMute;

        private FlowLayoutPanel _pnlApps;
        private Dictionary<string, Panel> _appPanels;

        private Label _lblTrackTitle;
        private Label _lblTrackArtist;
        private PictureBox _picAlbumArt;

        private SerialManager _serial = null!;
        private DeviceBridge _bridge = null!;
        private ComboBox _cmbPort = null!;
        private Button _btnConnect = null!;
        private Label _lblSerialStatus = null!;
        private Panel _statusDot = null!;
        private Button _btnResetSession = null!;
        private TabControl _tabs = null!;
        private Panel _monitorContent = null!;
        private Label _lblCpuTemp = null!;
        private Label _lblGpuTemp = null!;
        private Label _lblRamUsage = null!;
        private Label _lblCpuLoad = null!;
        private Label _lblGpuLoad = null!;
        private Label _lblRamDetail = null!;
        private Label _lblCpuExtra = null!;
        private Label _lblGpuExtra = null!;
        private Label _lblRamExtra = null!;
        private ProgressBar _barCpuLoad = null!;
        private ProgressBar _barGpuLoad = null!;
        private ProgressBar _barRamLoad = null!;
        private Button _btnStressCpu = null!;
        private Button _btnStressGpu = null!;
        private Button _btnStressRam = null!;
        private Button _btnStressAll = null!;
        private Button _btnStressStop = null!;
        private System.Windows.Forms.Timer _stressUiTimer = null!;
        private LineChartControl _tempChart = null!;
        private LineChartControl _loadChart = null!;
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

        // Останні 200 рядків ESP Console. RichTextBox із 60000 символами
        // тримає помітний обсяг керованої та нативної памʼяті, а в треї
        // лог ніхто не читає.
        private const int EspLogMaxLines = 200;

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

            this.Shown += new EventHandler(Form1_Shown);
            this.Resize += new EventHandler(Form1_Resize);
        }

        // Згортання вікна теж ховає його в трей: панель завдань не
        // повинна тримати порожнє вікно, поки працює моніторинг.
        private void Form1_Resize(object? sender, EventArgs e)
        {
            if (WindowState == FormWindowState.Minimized && _core.Config.CloseToTray)
            {
                HideToTray();
            }
        }

        // Трей: показати вікно, вибрати порт, увімкнути автозапуск, вийти.
        private void SetupTray()
        {
            _trayPortMenu = new ToolStripMenuItem("Порт");
            _trayAutostartItem = new ToolStripMenuItem("Автозапуск із Windows");
            _trayAutostartItem.CheckOnClick = false;
            _trayAutostartItem.Click += new EventHandler(TrayAutostart_Click);

            ToolStripMenuItem showItem = new ToolStripMenuItem("Показати");
            showItem.Font = new Font(showItem.Font, FontStyle.Bold);
            showItem.Click += new EventHandler(TrayShow_Click);

            ToolStripMenuItem exitItem = new ToolStripMenuItem("Вихід");
            exitItem.Click += new EventHandler(TrayExit_Click);

            _trayMenu = new ContextMenuStrip();
            // Список портів оновлюємо під час відкриття меню: адаптер,
            // підключений після старту програми, теж має бути доступним.
            _trayMenu.Opening += new System.ComponentModel.CancelEventHandler(TrayMenu_Opening);
            _trayMenu.Items.Add(showItem);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(_trayPortMenu);
            _trayMenu.Items.Add(_trayAutostartItem);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(exitItem);

            _trayIcon = new NotifyIcon();
            _trayIcon.Icon = SystemIcons.Application;
            _trayIcon.Text = "Workstation Control Server";
            _trayIcon.ContextMenuStrip = _trayMenu;
            _trayIcon.Visible = true;
            _trayIcon.DoubleClick += new EventHandler(TrayShow_Click);

            RefreshTrayPortMenu();
        }

        private void RefreshTrayPortMenu()
        {
            if (_trayPortMenu == null)
            {
                return;
            }

            _trayPortMenu.DropDownItems.Clear();

            ToolStripMenuItem autoItem = new ToolStripMenuItem("Авто (CH340)");
            autoItem.Tag = string.Empty;
            autoItem.Checked = (_cmbPort != null && _cmbPort.SelectedIndex <= 0);
            autoItem.Click += new EventHandler(TrayPort_Click);
            _trayPortMenu.DropDownItems.Add(autoItem);

            string[] ports = SerialManager.GetPortNames();
            for (int i = 0; i < ports.Length; i++)
            {
                ToolStripMenuItem item = new ToolStripMenuItem(ports[i]);
                item.Tag = ports[i];
                item.Checked = (_cmbPort != null && _cmbPort.SelectedIndex > 0 &&
                    string.Equals(_cmbPort.SelectedItem as string, ports[i], StringComparison.OrdinalIgnoreCase));
                item.Click += new EventHandler(TrayPort_Click);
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
            ToolStripMenuItem? item = sender as ToolStripMenuItem;
            if (item == null || _cmbPort == null)
            {
                return;
            }

            string port = (item.Tag as string) ?? string.Empty;

            // Порт змінюється лише на зупиненому менеджері: SerialManager
            // не вміє перемикати порт на льоту.
            bool wasRunning = _serial.IsRunning;
            if (wasRunning)
            {
                _serial.Stop();
                _btnConnect.Text = "Підключити";
            }

            // Актуальний список COM-портів на момент кліку: адаптер, який
            // з'явився після Form1_Shown, обирається за іменем, а не
            // скидається на «Авто».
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
                AppendEspLog("--- Автозапуск: " + message, Color.Firebrick);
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

            // Вікно було приховане у треї: аудіо та медіа не оновлювалися,
            // тому повторно публікуємо актуальний кеш стану в UI.
            _core.RequestUiRefresh();

            Activate();
            BringToFront();
        }

        private void HideToTray()
        {
            // Прихована форма звільняє обкладинку й текстові буфери:
            // у треї вони не потрібні, а PictureBox тримає нативний GDI+.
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

        // Вивантажує сторінки, які .NET уже не використовує. Виклик
        // дешевий, тому його робимо лише на переході «у трей», а не
        // в циклі опитування.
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

        private void SetupUI()
        {
            this.Font = new Font("Segoe UI", 12F, FontStyle.Regular);
            Rectangle workingArea = Screen.FromPoint(Cursor.Position).WorkingArea;
            this.ClientSize = new Size(
                Math.Min(1200, Math.Max(850, workingArea.Width - 40)),
                Math.Min(890, Math.Max(600, workingArea.Height - 80)));
            // Мінімум із плану: 850x600. Нижче цього вкладки вже не
            // вміщають кнопки без обрізання тексту.
            this.MinimumSize = new Size(850, 600);
            this.Text = "Workstation Control Server";
            this.FormBorderStyle = FormBorderStyle.Sizable;
            this.MaximizeBox = true;
            this.StartPosition = FormStartPosition.CenterScreen;
            this.AutoScaleMode = AutoScaleMode.Font;

            // ================= КОРІНЬ: ПАНЕЛЬ ЗВ'ЯЗКУ + ВКЛАДКИ =================
            TableLayoutPanel root = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.ColumnCount = 1;
            root.RowCount = 2;
            root.Padding = new Padding(8);
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 54F));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            this.Controls.Add(root);

            // Верхня панель: вибір COM-порту, підключення, індикатор
            // стану та скидання сеансу. Кнопки AutoSize + Padding, щоб
            // текст не обрізався за жодного масштабування.
            TableLayoutPanel topBar = new TableLayoutPanel();
            topBar.Dock = DockStyle.Fill;
            topBar.ColumnCount = 6;
            topBar.RowCount = 1;
            topBar.Margin = new Padding(0);
            topBar.Padding = new Padding(0, 3, 0, 3);
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 170F));
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 34F));
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            topBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            root.Controls.Add(topBar, 0, 0);

            Label lblPort = new Label();
            lblPort.Text = "Порт:";
            lblPort.AutoSize = true;
            lblPort.Anchor = AnchorStyles.Left;
            lblPort.Margin = new Padding(0, 0, 8, 0);
            topBar.Controls.Add(lblPort, 0, 0);

            _cmbPort = new ComboBox();
            _cmbPort.Anchor = AnchorStyles.Left | AnchorStyles.Right;
            _cmbPort.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbPort.Margin = new Padding(0, 0, 8, 0);
            // Лише зміна користувачем: RefreshPorts міняє індекс програмно.
            _cmbPort.SelectionChangeCommitted += new EventHandler(CmbPort_SelectionChangeCommitted);
            topBar.Controls.Add(_cmbPort, 1, 0);

            _btnConnect = new Button();
            _btnConnect.Text = "Підключити";
            _btnConnect.AutoSize = true;
            _btnConnect.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            _btnConnect.Anchor = AnchorStyles.Left;
            _btnConnect.Padding = new Padding(14, 6, 14, 6);
            _btnConnect.Margin = new Padding(0, 0, 8, 0);
            _btnConnect.Click += new EventHandler(BtnConnect_Click);
            topBar.Controls.Add(_btnConnect, 2, 0);

            _statusDot = new Panel();
            _statusDot.Size = new Size(14, 14);
            _statusDot.BackColor = Color.Firebrick;
            _statusDot.Anchor = AnchorStyles.None;
            topBar.Controls.Add(_statusDot, 3, 0);

            _lblSerialStatus = new Label();
            _lblSerialStatus.Text = "Порт не підключено";
            _lblSerialStatus.AutoEllipsis = true;
            _lblSerialStatus.TextAlign = ContentAlignment.MiddleLeft;
            _lblSerialStatus.Dock = DockStyle.Fill;
            _lblSerialStatus.ForeColor = Color.Firebrick;
            _lblSerialStatus.Margin = new Padding(6, 0, 8, 0);
            topBar.Controls.Add(_lblSerialStatus, 4, 0);

            _btnResetSession = new Button();
            _btnResetSession.Text = "Скинути сеанс";
            _btnResetSession.AutoSize = true;
            _btnResetSession.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            _btnResetSession.Anchor = AnchorStyles.Right;
            _btnResetSession.Padding = new Padding(14, 6, 14, 6);
            _btnResetSession.Click += new EventHandler(BtnResetSession_Click);
            topBar.Controls.Add(_btnResetSession, 5, 0);

            // ================= ВКЛАДКИ =================
            _tabs = new TabControl();
            _tabs.Dock = DockStyle.Fill;
            _tabs.Margin = new Padding(0, 6, 0, 0);
            root.Controls.Add(_tabs, 0, 1);

            // Вкладка 1: картки метрик, пульт стрес-тестів і наявні
            // панелі керування у прокручуваному контейнері.
            TabPage tabMonitor = new TabPage("Моніторинг");
            tabMonitor.Padding = new Padding(4);

            TableLayoutPanel monitorLayout = new TableLayoutPanel();
            monitorLayout.Dock = DockStyle.Fill;
            monitorLayout.ColumnCount = 1;
            monitorLayout.RowCount = 3;
            monitorLayout.Padding = new Padding(8);
            monitorLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 190F));
            monitorLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 112F));
            monitorLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            tabMonitor.Controls.Add(monitorLayout);

            // Три рівні за шириною картки: CPU, GPU, RAM.
            TableLayoutPanel cards = new TableLayoutPanel();
            cards.Dock = DockStyle.Fill;
            cards.ColumnCount = 3;
            cards.RowCount = 1;
            cards.Margin = new Padding(0);
            cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33F));
            cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33F));
            cards.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.34F));
            monitorLayout.Controls.Add(cards, 0, 0);

            cards.Controls.Add(CreateMetricCard("CPU", out _lblCpuTemp, out _barCpuLoad, out _lblCpuLoad, out _lblCpuExtra), 0, 0);
            cards.Controls.Add(CreateMetricCard("GPU", out _lblGpuTemp, out _barGpuLoad, out _lblGpuLoad, out _lblGpuExtra), 1, 0);
            cards.Controls.Add(CreateMetricCard("RAM", out _lblRamUsage, out _barRamLoad, out _lblRamDetail, out _lblRamExtra), 2, 0);

            // Пульт стрес-тестів під картками.
            GroupBox stressBox = new GroupBox();
            stressBox.Text = "Стрес-тести";
            stressBox.Dock = DockStyle.Fill;
            stressBox.Margin = new Padding(0, 8, 0, 8);
            stressBox.Padding = new Padding(10, 8, 10, 10);
            monitorLayout.Controls.Add(stressBox, 0, 1);

            TableLayoutPanel stressButtons = new TableLayoutPanel();
            stressButtons.Dock = DockStyle.Fill;
            stressButtons.ColumnCount = 5;
            stressButtons.RowCount = 1;
            stressButtons.Margin = new Padding(0);
            for (int i = 0; i < 5; i++)
            {
                stressButtons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 20F));
            }
            stressBox.Controls.Add(stressButtons);

            _btnStressCpu = CreateStressButton("Тест CPU", Color.MediumSeaGreen);
            _btnStressCpu.Click += new EventHandler(BtnStressCpu_Click);
            stressButtons.Controls.Add(_btnStressCpu, 0, 0);

            _btnStressGpu = CreateStressButton("Тест GPU", Color.MediumSeaGreen);
            _btnStressGpu.Click += new EventHandler(BtnStressGpu_Click);
            stressButtons.Controls.Add(_btnStressGpu, 1, 0);

            _btnStressRam = CreateStressButton("Тест RAM", Color.MediumSeaGreen);
            _btnStressRam.Click += new EventHandler(BtnStressRam_Click);
            stressButtons.Controls.Add(_btnStressRam, 2, 0);

            _btnStressAll = CreateStressButton("Усе одразу", Color.DarkOrange);
            _btnStressAll.Click += new EventHandler(BtnStressAll_Click);
            stressButtons.Controls.Add(_btnStressAll, 3, 0);

            _btnStressStop = CreateStressButton("Зупинити все", Color.Firebrick);
            _btnStressStop.BackColor = Color.Firebrick;
            _btnStressStop.ForeColor = Color.White;
            _btnStressStop.Click += new EventHandler(BtnStressStop_Click);
            stressButtons.Controls.Add(_btnStressStop, 4, 0);

            // Наявні панелі керування — у прокручуваному контейнері.
            _monitorContent = new Panel();
            _monitorContent.Dock = DockStyle.Fill;
            _monitorContent.AutoScroll = true;
            // Стара верстка має фіксований полотно 1200x990; на меншому
            // вікні з'являться смуги прокрутки замість обрізаних кнопок.
            _monitorContent.AutoScrollMinSize = new Size(1200, 990);
            _monitorContent.Margin = new Padding(0);
            monitorLayout.Controls.Add(_monitorContent, 0, 2);
            _tabs.TabPages.Add(tabMonitor);

            TabPage tabGraphs = new TabPage("Графіки");
            tabGraphs.Padding = new Padding(4);

            TableLayoutPanel chartLayout = new TableLayoutPanel();
            chartLayout.Dock = DockStyle.Fill;
            chartLayout.ColumnCount = 1;
            chartLayout.RowCount = 2;
            chartLayout.Padding = new Padding(8);
            chartLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 50F));
            chartLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 50F));
            tabGraphs.Controls.Add(chartLayout);

            _tempChart = new LineChartControl();
            _tempChart.Dock = DockStyle.Fill;
            _tempChart.Margin = new Padding(4);
            _tempChart.Title = "Температура CPU і GPU, °C";
            _tempChart.YMin = 0;
            _tempChart.YMax = 100;
            _tempChart.YStep = 20;
            _tempChart.Capacity = SessionStats.DefaultHistoryCapacity;
            _tempChart.AddSeries("CPU", Color.OrangeRed, true);
            _tempChart.AddSeries("GPU", Color.DodgerBlue, true);
            chartLayout.Controls.Add(_tempChart, 0, 0);

            _loadChart = new LineChartControl();
            _loadChart.Dock = DockStyle.Fill;
            _loadChart.Margin = new Padding(4);
            _loadChart.Title = "Навантаження CPU, GPU і RAM, %";
            _loadChart.YMin = 0;
            _loadChart.YMax = 100;
            _loadChart.YStep = 20;
            _loadChart.Capacity = SessionStats.DefaultHistoryCapacity;
            _loadChart.AddSeries("CPU", Color.OrangeRed);
            _loadChart.AddSeries("GPU", Color.DodgerBlue);
            _loadChart.AddSeries("RAM", Color.MediumSeaGreen);
            chartLayout.Controls.Add(_loadChart, 0, 1);

            _tabs.TabPages.Add(tabGraphs);

            TabPage tabSession = new TabPage("Зведення сеансу");
            tabSession.Padding = new Padding(4);

            TableLayoutPanel summaryLayout = new TableLayoutPanel();
            summaryLayout.Dock = DockStyle.Fill;
            summaryLayout.ColumnCount = 1;
            summaryLayout.RowCount = 2;
            summaryLayout.Padding = new Padding(8);
            summaryLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            summaryLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 64F));
            tabSession.Controls.Add(summaryLayout);

            GroupBox summaryBox = new GroupBox();
            summaryBox.Text = "Показники сеансу";
            summaryBox.Dock = DockStyle.Fill;
            summaryBox.Margin = new Padding(0, 0, 0, 8);
            summaryBox.Padding = new Padding(14, 10, 14, 10);
            summaryLayout.Controls.Add(summaryBox, 0, 0);

            TableLayoutPanel summaryGrid = new TableLayoutPanel();
            summaryGrid.Dock = DockStyle.Fill;
            summaryGrid.ColumnCount = 2;
            summaryGrid.RowCount = 8;
            summaryGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 62F));
            summaryGrid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 38F));
            for (int i = 0; i < 8; i++)
            {
                summaryGrid.RowStyles.Add(new RowStyle(SizeType.Percent, 12.5F));
            }
            summaryBox.Controls.Add(summaryGrid);

            _lblSessionTime = AddSummaryRow(summaryGrid, 0, "Тривалість сеансу");
            _lblSessionPeakCpu = AddSummaryRow(summaryGrid, 1, "Пік температури CPU");
            _lblSessionPeakGpu = AddSummaryRow(summaryGrid, 2, "Пік температури GPU");
            _lblSessionAvgCpuLoad = AddSummaryRow(summaryGrid, 3, "Середнє навантаження CPU");
            _lblSessionAvgGpuLoad = AddSummaryRow(summaryGrid, 4, "Середнє навантаження GPU");
            _lblSessionAvgRamLoad = AddSummaryRow(summaryGrid, 5, "Середнє навантаження RAM");
            _lblSessionPeakRam = AddSummaryRow(summaryGrid, 6, "Пік використання RAM");
            _lblSessionSamples = AddSummaryRow(summaryGrid, 7, "Кількість замірів");

            FlowLayoutPanel summaryButtons = new FlowLayoutPanel();
            summaryButtons.Dock = DockStyle.Fill;
            summaryButtons.FlowDirection = FlowDirection.RightToLeft;
            summaryButtons.WrapContents = false;
            summaryButtons.Padding = new Padding(0, 6, 0, 0);
            summaryLayout.Controls.Add(summaryButtons, 0, 1);

            _btnSaveReport = new Button();
            _btnSaveReport.Text = "Зберегти звіт (.CSV / .TXT)";
            _btnSaveReport.AutoSize = true;
            _btnSaveReport.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            _btnSaveReport.Padding = new Padding(14, 7, 14, 7);
            _btnSaveReport.Click += new EventHandler(BtnSaveReport_Click);
            summaryButtons.Controls.Add(_btnSaveReport);

            _tabs.TabPages.Add(tabSession);
            _tabs.SelectedIndexChanged += new EventHandler(Tabs_SelectedIndexChanged);

            _btnStart = new Button();
            _btnStart.Text = "Почати моніторинг заліза";
            _btnStart.Top = 20;
            _btnStart.Left = 20;
            _btnStart.Width = 1140;
            _btnStart.Height = 50;
            _btnStart.Click += new EventHandler(BtnStart_Click);
            _monitorContent.Controls.Add(_btnStart);

            // ================= ЛІВА КОЛОНКА =================

            _txtTasks = new TextBox();
            _txtTasks.Multiline = true;
            _txtTasks.Top = 90;
            _txtTasks.Left = 20;
            _txtTasks.Width = 550;
            _txtTasks.Height = 150;
            _txtTasks.ReadOnly = true;
            _txtTasks.Text = "Натисніть «Оновити процеси» для списку.";
            _monitorContent.Controls.Add(_txtTasks);

            // Список процесів більше не опитується у фоні (це перебір усіх
            // процесів системи щосекунди), тому оновлення — вручну.
            _btnRefreshProcs = new Button();
            _btnRefreshProcs.Text = "Оновити процеси";
            _btnRefreshProcs.Top = 244;
            _btnRefreshProcs.Left = 20;
            _btnRefreshProcs.Width = 200;
            _btnRefreshProcs.Height = 32;
            _btnRefreshProcs.Click += new EventHandler(BtnRefreshProcs_Click);
            _monitorContent.Controls.Add(_btnRefreshProcs);

            Button btnLock = new Button() { Text = "Блокувати", Top = 278, Left = 20, Width = 130, Height = 42 };
            btnLock.Click += new EventHandler(BtnLock_Click);
            _monitorContent.Controls.Add(btnLock);

            Button btnScreenOff = new Button() { Text = "Вимк. Екран", Top = 278, Left = 160, Width = 130, Height = 42 };
            btnScreenOff.Click += new EventHandler(BtnScreenOff_Click);
            _monitorContent.Controls.Add(btnScreenOff);

            Button btnSleep = new Button() { Text = "Сон", Top = 278, Left = 300, Width = 130, Height = 42 };
            btnSleep.Click += new EventHandler(BtnSleep_Click);
            _monitorContent.Controls.Add(btnSleep);

            Button btnShutdown = new Button() { Text = "Вимкнути", Top = 278, Left = 440, Width = 130, Height = 42 };
            btnShutdown.Click += new EventHandler(BtnShutdown_Click);
            _monitorContent.Controls.Add(btnShutdown);

            Label lblBrightness = new Label();
            lblBrightness.Text = "Яскравість екрану:";
            lblBrightness.Top = 330;
            lblBrightness.Left = 20;
            lblBrightness.Width = 160;
            lblBrightness.Height = 28;
            _monitorContent.Controls.Add(lblBrightness);

            _tbBrightness = new TrackBar();
            _tbBrightness.Minimum = 0;
            _tbBrightness.Maximum = 100;
            _tbBrightness.TickFrequency = 10;
            _tbBrightness.Top = 325;
            _tbBrightness.Left = 180;
            _tbBrightness.Width = 390;
            _tbBrightness.Height = 45;
            _tbBrightness.Scroll += new EventHandler(TbBrightness_Scroll);
            _monitorContent.Controls.Add(_tbBrightness);

            Label lblSys = new Label();
            lblSys.Text = "Головний звук:";
            lblSys.Top = 378;
            lblSys.Left = 20;
            lblSys.Width = 140;
            lblSys.Height = 28;
            _monitorContent.Controls.Add(lblSys);

            _tbVolume = new TrackBar();
            _tbVolume.Minimum = 0;
            _tbVolume.Maximum = 100;
            _tbVolume.TickFrequency = 10;
            _tbVolume.Top = 373;
            _tbVolume.Left = 160;
            _tbVolume.Width = 230;
            _tbVolume.Height = 45;
            _tbVolume.Scroll += new EventHandler(TbVolume_Scroll);
            _monitorContent.Controls.Add(_tbVolume);

            _chkMute = new CheckBox();
            _chkMute.Text = "Mute";
            _chkMute.Top = 380;
            _chkMute.Left = 400;
            _chkMute.Width = 80;
            _chkMute.Height = 28;
            _chkMute.CheckedChanged += new EventHandler(ChkMute_CheckedChanged);
            _monitorContent.Controls.Add(_chkMute);

            _chkMicMute = new CheckBox();
            _chkMicMute.Text = "Mic Mute";
            _chkMicMute.Top = 380;
            _chkMicMute.Left = 480;
            _chkMicMute.Width = 100;
            _chkMicMute.Height = 28;
            _chkMicMute.CheckedChanged += new EventHandler(ChkMicMute_CheckedChanged);
            _monitorContent.Controls.Add(_chkMicMute);

            // Нижній ряд медіа: має закінчуватися вище панелі завдань Windows.
            Button btnPrev = new Button() { Text = "⏪ Попередня", Top = 430, Left = 20, Width = 150, Height = 42 };
            btnPrev.Click += new EventHandler(BtnPrev_Click);
            _monitorContent.Controls.Add(btnPrev);

            Button btnPlay = new Button() { Text = "⏯ Play / Pause", Top = 430, Left = 190, Width = 200, Height = 42 };
            btnPlay.Click += new EventHandler(BtnPlay_Click);
            _monitorContent.Controls.Add(btnPlay);

            Button btnNext = new Button() { Text = "Наступна ⏩", Top = 430, Left = 410, Width = 160, Height = 42 };
            btnNext.Click += new EventHandler(BtnNext_Click);
            _monitorContent.Controls.Add(btnNext);

            // ================= ПРАВА КОЛОНКА =================

            _txtNetwork = new TextBox();
            _txtNetwork.Multiline = true;
            _txtNetwork.Top = 90;
            _txtNetwork.Left = 590;
            _txtNetwork.Width = 570;
            _txtNetwork.Height = 160;
            _txtNetwork.ReadOnly = true;
            _txtNetwork.Text = "Очікування мережевої активності...";
            _txtNetwork.TextAlign = HorizontalAlignment.Center;
            _monitorContent.Controls.Add(_txtNetwork);

            _picAlbumArt = new PictureBox();
            _picAlbumArt.Top = 265;
            _picAlbumArt.Left = 590;
            _picAlbumArt.Width = 80;
            _picAlbumArt.Height = 80;
            _picAlbumArt.SizeMode = PictureBoxSizeMode.Zoom;
            _picAlbumArt.BorderStyle = BorderStyle.FixedSingle;
            _monitorContent.Controls.Add(_picAlbumArt);

            _lblTrackTitle = new Label();
            _lblTrackTitle.Text = "Трек не відтворюється";
            _lblTrackTitle.Top = 264;
            _lblTrackTitle.Left = 685;
            _lblTrackTitle.Width = 475;
            _lblTrackTitle.Height = 28;
            _lblTrackTitle.AutoEllipsis = true;
            _monitorContent.Controls.Add(_lblTrackTitle);

            _lblTrackArtist = new Label();
            _lblTrackArtist.Text = string.Empty;
            _lblTrackArtist.Top = 298;
            _lblTrackArtist.Left = 685;
            _lblTrackArtist.Width = 475;
            _lblTrackArtist.Height = 28;
            _lblTrackArtist.AutoEllipsis = true;
            _monitorContent.Controls.Add(_lblTrackArtist);

            Label lblAppsHeader = new Label();
            lblAppsHeader.Text = "Гучність запущених програм:";
            lblAppsHeader.Top = 344;
            lblAppsHeader.Left = 590;
            lblAppsHeader.Width = 570;
            lblAppsHeader.Height = 26;
            _monitorContent.Controls.Add(lblAppsHeader);

            // Висоту зменшено: панель програм більше не з'їдає місце
            // під нижнім рядом медіа-кнопок.
            _pnlApps = new FlowLayoutPanel();
            _pnlApps.Top = 374;
            _pnlApps.Left = 590;
            _pnlApps.Width = 570;
            _pnlApps.Height = 250;
            _pnlApps.AutoScroll = true;
            _pnlApps.BorderStyle = BorderStyle.FixedSingle;
            _monitorContent.Controls.Add(_pnlApps);

            Panel espPanel = new Panel();
            espPanel.Top = 634;
            espPanel.Left = 590;
            espPanel.Width = 570;
            espPanel.Height = 336;
            espPanel.BorderStyle = BorderStyle.FixedSingle;
            espPanel.AutoScroll = true;
            _monitorContent.Controls.Add(espPanel);

            Label lblEspHeader = new Label();
            lblEspHeader.Text = "ESP Console";
            lblEspHeader.Top = 8;
            lblEspHeader.Left = 10;
            lblEspHeader.Width = 200;
            lblEspHeader.Height = 24;
            lblEspHeader.Font = new Font("Segoe UI", 11F, FontStyle.Bold);
            espPanel.Controls.Add(lblEspHeader);

            _rtbEspLog = new RichTextBox();
            _rtbEspLog.Top = 36;
            _rtbEspLog.Left = 10;
            _rtbEspLog.Width = 550;
            _rtbEspLog.Height = 244;
            _rtbEspLog.ReadOnly = true;
            _rtbEspLog.BackColor = Color.Black;
            _rtbEspLog.ForeColor = Color.White;
            _rtbEspLog.Font = new Font("Consolas", 9F, FontStyle.Regular);
            _rtbEspLog.WordWrap = false;
            _rtbEspLog.HideSelection = false;
            espPanel.Controls.Add(_rtbEspLog);

            _btnLogPause = new Button();
            _btnLogPause.Text = "Пауза";
            _btnLogPause.Top = 286;
            _btnLogPause.Left = 10;
            _btnLogPause.Width = 110;
            _btnLogPause.Height = 30;
            _btnLogPause.Click += new EventHandler(BtnLogPause_Click);
            espPanel.Controls.Add(_btnLogPause);

            Button btnLogClear = new Button();
            btnLogClear.Text = "Очистити";
            btnLogClear.Top = 286;
            btnLogClear.Left = 128;
            btnLogClear.Width = 100;
            btnLogClear.Height = 30;
            btnLogClear.Click += new EventHandler(BtnLogClear_Click);
            espPanel.Controls.Add(btnLogClear);

            _txtManual = new TextBox();
            _txtManual.Top = 286;
            _txtManual.Left = 236;
            _txtManual.Width = 210;
            _txtManual.Height = 30;
            espPanel.Controls.Add(_txtManual);

            Button btnSend = new Button();
            btnSend.Text = "Надіслати";
            btnSend.Top = 285;
            btnSend.Left = 454;
            btnSend.Width = 106;
            btnSend.Height = 32;
            btnSend.Click += new EventHandler(BtnSend_Click);
            espPanel.Controls.Add(btnSend);

            // Підсвічування активних кнопок стрес-тестів оновлюємо окремим
            // таймером: тест може запустити й ESP, не лише форма.
            _stressUiTimer = new System.Windows.Forms.Timer();
            _stressUiTimer.Interval = 500;
            _stressUiTimer.Tick += new EventHandler(StressUiTimer_Tick);
        }

        private Panel CreateMetricCard(string title, out Label valueLabel, out ProgressBar bar, out Label detailLabel, out Label extraLabel)
        {
            Panel card = new Panel();
            card.Dock = DockStyle.Fill;
            card.BorderStyle = BorderStyle.FixedSingle;
            card.Margin = new Padding(6);

            TableLayoutPanel layout = new TableLayoutPanel();
            layout.Dock = DockStyle.Fill;
            layout.ColumnCount = 1;
            layout.RowCount = 5;
            layout.Padding = new Padding(10, 6, 10, 6);
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 24F));
            card.Controls.Add(layout);

            Label titleLabel = new Label();
            titleLabel.Text = title;
            titleLabel.Dock = DockStyle.Fill;
            titleLabel.Font = new Font(this.Font, FontStyle.Bold);
            layout.Controls.Add(titleLabel, 0, 0);

            valueLabel = new Label();
            valueLabel.Text = "—";
            valueLabel.Dock = DockStyle.Fill;
            valueLabel.TextAlign = ContentAlignment.MiddleCenter;
            valueLabel.Font = new Font("Segoe UI", 26F, FontStyle.Bold);
            layout.Controls.Add(valueLabel, 0, 1);

            detailLabel = new Label();
            detailLabel.Text = "Навантаження: —";
            detailLabel.Dock = DockStyle.Fill;
            detailLabel.TextAlign = ContentAlignment.MiddleCenter;
            detailLabel.AutoEllipsis = true;
            detailLabel.ForeColor = SystemColors.GrayText;
            layout.Controls.Add(detailLabel, 0, 2);

            extraLabel = new Label();
            extraLabel.Text = "—";
            extraLabel.Dock = DockStyle.Fill;
            extraLabel.TextAlign = ContentAlignment.MiddleCenter;
            extraLabel.AutoEllipsis = true;
            extraLabel.ForeColor = SystemColors.GrayText;
            layout.Controls.Add(extraLabel, 0, 3);

            bar = new ProgressBar();
            bar.Dock = DockStyle.Fill;
            bar.Minimum = 0;
            bar.Maximum = 100;
            bar.Margin = new Padding(0, 6, 0, 0);
            layout.Controls.Add(bar, 0, 4);

            return card;
        }

        private Button CreateStressButton(string text, Color activeColor)
        {
            Button button = new Button();
            button.Text = text;
            button.Dock = DockStyle.Fill;
            button.Margin = new Padding(6, 4, 6, 4);
            button.Padding = new Padding(6);
            button.Font = new Font(this.Font, FontStyle.Bold);
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.BorderColor = Color.Gray;
            button.UseVisualStyleBackColor = false;
            button.Tag = activeColor;
            SetStressButtonState(button, false);
            return button;
        }

        private static void SetStressButtonState(Button button, bool active)
        {
            Color activeColor = button.Tag is Color color ? color : Color.MediumSeaGreen;
            button.BackColor = active ? activeColor : SystemColors.Control;
            button.ForeColor = active ? Color.White : SystemColors.ControlText;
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
        }

        private Label AddSummaryRow(TableLayoutPanel grid, int row, string caption)
        {
            Label name = new Label();
            name.Text = caption;
            name.Dock = DockStyle.Fill;
            name.TextAlign = ContentAlignment.MiddleLeft;
            name.Font = new Font(this.Font, FontStyle.Bold);
            name.Margin = new Padding(0, 2, 10, 2);
            grid.Controls.Add(name, 0, row);

            Label value = new Label();
            value.Text = "—";
            value.Dock = DockStyle.Fill;
            value.TextAlign = ContentAlignment.MiddleRight;
            value.Font = new Font("Segoe UI", 13F, FontStyle.Bold);
            value.ForeColor = Color.FromArgb(40, 90, 160);
            value.Margin = new Padding(0, 2, 0, 2);
            grid.Controls.Add(value, 1, row);

            return value;
        }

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
                // Без розширення: інакше після вибору «Текстовий файл»
                // діалог дописав би .txt до вже наявного .csv.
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

                    // BOM допомагає Excel правильно відкрити кирилицю.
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

        private void Form1_Shown(object sender, EventArgs e)
        {
            RefreshPorts();
            _core.UiHidden = UiHidden;
            _core.Start();

            // Стан автозапуску читаємо після показу вікна: schtasks
            // запускається окремим процесом і не має затримувати старт.
            RefreshTrayAutostartState();

            int currentBrightness = _core.GetBrightness();
            if (currentBrightness >= 0 && currentBrightness <= 100)
            {
                _isUpdatingFromSystem = true;
                _tbBrightness.Value = currentBrightness;
                _isUpdatingFromSystem = false;
            }

            // Нова вкладка «Моніторинг» має одразу показувати живі дані,
            // тому стартуємо опитування без додаткового кліку.
            if (!_isMonitoring)
            {
                BtnStart_Click(this, EventArgs.Empty);
            }

            _stressUiTimer.Start();
            UpdateStressButtons();
            UpdateSessionSummary();
        }

        private void RefreshPorts()
        {
            RefreshPorts(string.Empty);
        }

        // desiredPort лише показує конкретний порт (наприклад, обраний у
        // меню трею); запис у settings.json робить викликач через SetPort.
        private void RefreshPorts(string desiredPort)
        {
            _cmbPort.Items.Clear();
            _cmbPort.Items.Add("Авто (CH340)");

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

        // Порт — єдина настройка, яку користувач міняє в UI або треї,
        // тому зберігаємо її у settings.json одразу.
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
                _lblSerialStatus.Text = "Відключено";
                _lblSerialStatus.ForeColor = Color.Firebrick;
                _statusDot.BackColor = Color.Firebrick;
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
            _lblSerialStatus.Text = port.Length == 0 ? "Очікування CH340..." : "Очікування " + port + "...";
            _lblSerialStatus.ForeColor = Color.DarkOrange;
            _statusDot.BackColor = Color.DarkOrange;
            AppendEspLog(
                "--- Старт, порт: " + (port.Length == 0 ? "авто CH340" : port) +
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

        private void BtnSend_Click(object? sender, EventArgs e)
        {
            string line = _txtManual.Text.Trim();
            if (line.Length == 0)
            {
                return;
            }

            if (!_serial.IsRunning)
            {
                AppendEspLog("--- Порт не запущено", Color.Firebrick);
                return;
            }

            _serial.SendLine(line, SendPriority.High);
            _txtManual.Clear();
        }

        private void Serial_ConnectionChanged(bool isConnected, string portName)
        {
            PostToUi(() =>
            {
                _lblSerialStatus.Text = isConnected
                    ? "Підключено: " + portName
                    : "Немає зв'язку, перепідключення...";
                _lblSerialStatus.ForeColor = isConnected ? Color.Green : Color.Firebrick;
                _statusDot.BackColor = isConnected ? Color.Green : Color.Firebrick;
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

            // У треї лог ніхто не бачить: не тримаємо ні рядків, ні
            // нативних буферів RichTextBox заради невидимого вікна.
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

        // Буфер обмежений останніми 200 рядками: RichTextBox тримає
        // окремий нативний буфер на весь текст.
        private void TrimEspLog()
        {
            int lineCount = _rtbEspLog.Lines.Length;
            if (lineCount <= EspLogMaxLines)
            {
                return;
            }

            // Видаляємо зайві верхні рядки через виділення: присвоєння
            // _rtbEspLog.Lines стирає RTF і всі кольори, а видалення
            // тексту зберігає форматування решти рядків.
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

        private void BtnStart_Click(object sender, EventArgs e)
        {
            _isMonitoring = !_isMonitoring;
            _core.SetActivePage(_isMonitoring ? "all" : "none");

            if (_isMonitoring)
            {
                _btnStart.Text = "Зупинити моніторинг заліза";
            }
            else
            {
                _btnStart.Text = "Почати моніторинг заліза";
                _txtTasks.Text = "Моніторинг процесів на паузі.";
            }
        }

        // Скидання сеансу доступне і з верхньої панелі, і з ESP
        // ({"cmd":"session_reset"}). Історія та піки очищуються,
        // а стрес-тести продовжують працювати.
        private void BtnResetSession_Click(object? sender, EventArgs e)
        {
            _core.ResetSession();
            UpdateSessionSummary();
            AppendEspLog("--- Сеанс скинуто", Color.Gray);
        }

        private void BtnStressCpu_Click(object? sender, EventArgs e)
        {
            RunStress(StressManager.TargetCpu);
        }

        private void BtnStressGpu_Click(object? sender, EventArgs e)
        {
            RunStress(StressManager.TargetGpu);
        }

        private void BtnStressRam_Click(object? sender, EventArgs e)
        {
            RunStress(StressManager.TargetRam);
        }

        private void BtnStressAll_Click(object? sender, EventArgs e)
        {
            RunStress(StressManager.TargetAll);
        }

        private void BtnStressStop_Click(object? sender, EventArgs e)
        {
            // Зупинка RAM/GPU дочікується потоків і викликає GC: на UI-потоці
            // це помітно заморозило б вікно. Поки триває зупинка, запуск
            // нових тестів недоступний, щоб не змагатися за порядок команд.
            SetStressControlsEnabled(false);

            Task.Run(() =>
            {
                try
                {
                    _core.StopStress();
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

        // Запуск у фоні: виділення RAM може тривати секунди й заморозило б UI.
        private void RunStress(string target)
        {
            Task.Run(() =>
            {
                try
                {
                    _core.StartStress(target);
                    PostToUi(UpdateStressButtons);
                }
                catch (Exception ex)
                {
                    PostToUi(() => MessageBox.Show(
                        this,
                        "Не вдалося запустити тест: " + ex.Message,
                        "Стрес-тест",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error));
                }
            });
        }

        private void BtnPrev_Click(object sender, EventArgs e)
        {
            _core.MediaPrev(CommandSource.Form);
        }

        private void BtnPlay_Click(object sender, EventArgs e)
        {
            _core.MediaPlayPause(CommandSource.Form);
        }

        private void BtnNext_Click(object sender, EventArgs e)
        {
            _core.MediaNext(CommandSource.Form);
        }

        private void TbBrightness_Scroll(object sender, EventArgs e)
        {
            if (_isUpdatingFromSystem) return;
            _core.SetBrightness(CommandSource.Form, _tbBrightness.Value);
        }

        private void BtnLock_Click(object sender, EventArgs e)
        {
            _core.LockPC(CommandSource.Form);
        }

        private void BtnScreenOff_Click(object sender, EventArgs e)
        {
            _core.TurnOffMonitor(CommandSource.Form);
        }

        private void BtnSleep_Click(object sender, EventArgs e)
        {
            DialogResult dialogResult = MessageBox.Show("Перевести комп'ютер у сон?", "Підтвердження", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (dialogResult == DialogResult.Yes)
            {
                _core.SleepPC(CommandSource.Form);
            }
        }

        private void BtnShutdown_Click(object sender, EventArgs e)
        {
            DialogResult dialogResult = MessageBox.Show("Ви дійсно хочете вимкнути комп'ютер?", "Підтвердження", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (dialogResult == DialogResult.Yes)
            {
                _core.ShutdownPC(CommandSource.Form);
            }
        }

        private void TbVolume_Scroll(object sender, EventArgs e)
        {
            if (_isUpdatingFromSystem) return;
            _core.SetMasterVolume(CommandSource.Form, _tbVolume.Value);
        }

        private void ChkMute_CheckedChanged(object sender, EventArgs e)
        {
            if (_isUpdatingFromSystem) return;
            _core.SetMute(CommandSource.Form, _chkMute.Checked);
        }

        private void ChkMicMute_CheckedChanged(object sender, EventArgs e)
        {
            if (_isUpdatingFromSystem) return;
            _core.SetMicMute(CommandSource.Form, _chkMicMute.Checked);
        }

        private void AppVolume_Scroll(object sender, EventArgs e)
        {
            if (_isUpdatingFromSystem) return;
            TrackBar tb = (TrackBar)sender;
            string processName = (string)tb.Tag;
            _core.SetAppVolume(CommandSource.Form, processName, tb.Value);
        }

        private void AppMute_CheckedChanged(object sender, EventArgs e)
        {
            if (_isUpdatingFromSystem) return;
            CheckBox chk = (CheckBox)sender;
            string processName = (string)chk.Tag;
            _core.SetAppMute(CommandSource.Form, processName, chk.Checked);
        }

        // Події ядра приходять з фонових потоків, тому всі оновлення йдуть через BeginInvoke.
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
                    // Вікно вже закривається
                }
                return;
            }

            action();
        }

        private void Core_TelemetryUpdated(TelemetryData data)
        {
            PostToUi(() => RenderTelemetry(data));
        }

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

        private void Core_MasterAudioChanged(float volume, bool isMuted)
        {
            PostToUi(() => RenderMasterAudio(volume, isMuted));
        }

        private void Core_MicChanged(bool isMuted)
        {
            PostToUi(() => RenderMic(isMuted));
        }

        private void Core_AppAudioChanged(List<AudioSessionInfo> sessions)
        {
            PostToUi(() => RenderApps(sessions));
        }

        private void Core_TrackChanged(TrackState track)
        {
            PostToUi(() => RenderTrack(track));
        }

        private void Core_ProcessesUpdated(List<ProcessInfo> processes)
        {
            PostToUi(() => RenderProcesses(processes));
        }

        // У треї вікно приховане: будувати рядки для невидимих TextBox
        // означає щосекунди створювати смiття, яке потім збирає GC.
        private bool UiHidden
        {
            get { return !this.Visible || this.WindowState == FormWindowState.Minimized; }
        }

        private void RenderTelemetry(TelemetryData data)
        {
            if (UiHidden)
            {
                return;
            }

            RenderMetricCards(data);
            UpdateCharts();
            UpdateSessionSummary();
        }

        private void UpdateCharts()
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

            // Частота й потужність раніше друкувалися у текстовому лозі;
            // тепер вони живуть у картках поруч з температурою та
            // навантаженням.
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
            string taskLog = "=== Топ-5 процесів (ОЗП) ===\r\n\r\n";
            foreach (ProcessInfo pInfo in topProcs)
            {
                taskLog += pInfo.Name + ": \t\t" + (pInfo.RamBytes / 1024 / 1024) + " MB\r\n";
            }
            _txtTasks.Text = taskLog;
        }

        private void RenderNetwork()
        {
            if (UiHidden)
            {
                return;
            }

            _txtNetwork.Text = _lastPingStr + string.Format("\r\n\r\nЗавантаження: {0:0.0} MB/s | Віддача: {1:0.0} MB/s", _downloadMBps, _uploadMBps);
        }

        private void RenderMasterAudio(float volume, bool isMuted)
        {
            if (UiHidden)
            {
                return;
            }

            _isUpdatingFromSystem = true;
            _tbVolume.Value = Math.Clamp((int)Math.Round(volume), 0, 100);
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
                // Без Dispose закрита аудіосесія лишає HWND та GDI-дескриптори.
                panel.Dispose();
            }

            foreach (AudioSessionInfo session in currentSessions)
            {
                if (_appPanels.ContainsKey(session.ProcessName))
                {
                    Panel p = _appPanels[session.ProcessName];
                    TrackBar tb = (TrackBar)p.Controls["tb_" + session.ProcessName];
                    CheckBox chk = (CheckBox)p.Controls["chk_" + session.ProcessName];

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
            _txtTasks.Text = "Оновлення...";
            _core.RefreshProcesses();
        }

        private Panel CreateAppControlPanel(AudioSessionInfo info)
        {
            Panel p = new Panel();
            p.Width = 540;
            p.Height = 85;
            p.Name = "pnl_" + info.ProcessName;

            Label lbl = new Label();
            lbl.Text = info.ProcessName;
            lbl.Top = 5;
            lbl.Left = 10;
            lbl.Width = 450;
            p.Controls.Add(lbl);

            TrackBar tb = new TrackBar();
            tb.Name = "tb_" + info.ProcessName;
            tb.Tag = info.ProcessName;
            tb.Minimum = 0;
            tb.Maximum = 100;
            tb.TickFrequency = 10;
            tb.Value = (int)Math.Round(info.Volume);
            tb.Top = 35;
            tb.Left = 5;
            tb.Width = 430;
            tb.Scroll += new EventHandler(AppVolume_Scroll);
            p.Controls.Add(tb);

            CheckBox chk = new CheckBox();
            chk.Name = "chk_" + info.ProcessName;
            chk.Tag = info.ProcessName;
            chk.Text = "Mute";
            chk.Checked = info.IsMuted;
            chk.Top = 40;
            chk.Left = 440;
            chk.Width = 90;
            chk.CheckedChanged += new EventHandler(AppMute_CheckedChanged);
            p.Controls.Add(chk);

            return p;
        }

        // Приховане вікно не має тримати важку обкладинку в памʼяті:
        // при показі вона прийде з наступною подією треку.
        private void RenderTrack(TrackState track)
        {
            if (UiHidden)
            {
                return;
            }

            _lblTrackTitle.Text = string.IsNullOrWhiteSpace(track.Title)
                ? "Трек не відтворюється"
                : track.Title;

            _lblTrackArtist.Text = track.Artist ?? string.Empty;

            Image newImage = null;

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
                    // Дані не є зображенням або пошкоджені
                }
            }

            Image oldImage = _picAlbumArt.Image;
            _picAlbumArt.Image = newImage;
            oldImage?.Dispose();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Закриття хрестиком — це згортання в трей, а не вихід:
            // моніторинг заліза і зв'язок з ESP мають лишатися живими.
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

            // При справжньому виході примусово знімаємо навантаження:
            // інакше потоки стрес-тесту переживуть закриття вікна.
            try
            {
                _core?.StopStress();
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
                // Серійний порт зупиняємо явно до Dispose: робочий потік не
                // повинен лишитися у спробі нової передачі під час виходу.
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
    }
}
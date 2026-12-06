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
using WorkstationControlServer.SystemActions;
using System.IO;

namespace WorkstationControlServer
{
    public partial class Form1 : Form
    {
        private ServerCore _core;

        private TextBox _txtLog;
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
            this.Width = 1200;
            // При масштабуванні 125% елементи ростуть у 1.25 раза, тому
            // загальна висота мусить лишатися в межах 920-940 px, інакше
            // нижній ряд кнопок медіа йде під панель завдань Windows.
            // AutoScroll дає доступ до решти, якщо екран усе одно замалий.
            this.Height = 930;
            this.ClientSize = new Size(1200, 890);
            this.AutoScroll = true;
            this.Text = "Workstation Control Server";
            this.FormBorderStyle = FormBorderStyle.FixedSingle;
            this.MaximizeBox = false;
            this.StartPosition = FormStartPosition.CenterScreen;
            this.AutoScaleMode = AutoScaleMode.Font;

            _btnStart = new Button();
            _btnStart.Text = "Почати моніторинг заліза";
            _btnStart.Top = 20;
            _btnStart.Left = 20;
            _btnStart.Width = 1140;
            _btnStart.Height = 50;
            _btnStart.Click += new EventHandler(BtnStart_Click);
            this.Controls.Add(_btnStart);

            // ================= ЛІВА КОЛОНКА =================

            _txtLog = new TextBox();
            _txtLog.Multiline = true;
            _txtLog.Top = 90;
            _txtLog.Left = 20;
            _txtLog.Width = 550;
            _txtLog.Height = 250;
            _txtLog.ReadOnly = true;
            _txtLog.Text = "Моніторинг на паузі.";
            this.Controls.Add(_txtLog);

            _txtTasks = new TextBox();
            _txtTasks.Multiline = true;
            _txtTasks.Top = 386;
            _txtTasks.Left = 20;
            _txtTasks.Width = 550;
            _txtTasks.Height = 150;
            _txtTasks.ReadOnly = true;
            _txtTasks.Text = "Натисніть «Оновити процеси» для списку.";
            this.Controls.Add(_txtTasks);

            // Список процесів більше не опитується у фоні (це перебір усіх
            // процесів системи щосекунди), тому оновлення — вручну.
            _btnRefreshProcs = new Button();
            _btnRefreshProcs.Text = "Оновити процеси";
            _btnRefreshProcs.Top = 540;
            _btnRefreshProcs.Left = 20;
            _btnRefreshProcs.Width = 200;
            _btnRefreshProcs.Height = 32;
            _btnRefreshProcs.Click += new EventHandler(BtnRefreshProcs_Click);
            this.Controls.Add(_btnRefreshProcs);

            Button btnLock = new Button() { Text = "Блокувати", Top = 574, Left = 20, Width = 130, Height = 42 };
            btnLock.Click += new EventHandler(BtnLock_Click);
            this.Controls.Add(btnLock);

            Button btnScreenOff = new Button() { Text = "Вимк. Екран", Top = 574, Left = 160, Width = 130, Height = 42 };
            btnScreenOff.Click += new EventHandler(BtnScreenOff_Click);
            this.Controls.Add(btnScreenOff);

            Button btnSleep = new Button() { Text = "Сон", Top = 574, Left = 300, Width = 130, Height = 42 };
            btnSleep.Click += new EventHandler(BtnSleep_Click);
            this.Controls.Add(btnSleep);

            Button btnShutdown = new Button() { Text = "Вимкнути", Top = 574, Left = 440, Width = 130, Height = 42 };
            btnShutdown.Click += new EventHandler(BtnShutdown_Click);
            this.Controls.Add(btnShutdown);

            Label lblBrightness = new Label();
            lblBrightness.Text = "Яскравість екрану:";
            lblBrightness.Top = 626;
            lblBrightness.Left = 20;
            lblBrightness.Width = 160;
            lblBrightness.Height = 28;
            this.Controls.Add(lblBrightness);

            _tbBrightness = new TrackBar();
            _tbBrightness.Minimum = 0;
            _tbBrightness.Maximum = 100;
            _tbBrightness.TickFrequency = 10;
            _tbBrightness.Top = 621;
            _tbBrightness.Left = 180;
            _tbBrightness.Width = 390;
            _tbBrightness.Height = 45;
            _tbBrightness.Scroll += new EventHandler(TbBrightness_Scroll);
            this.Controls.Add(_tbBrightness);

            Label lblSys = new Label();
            lblSys.Text = "Головний звук:";
            lblSys.Top = 674;
            lblSys.Left = 20;
            lblSys.Width = 140;
            lblSys.Height = 28;
            this.Controls.Add(lblSys);

            _tbVolume = new TrackBar();
            _tbVolume.Minimum = 0;
            _tbVolume.Maximum = 100;
            _tbVolume.TickFrequency = 10;
            _tbVolume.Top = 669;
            _tbVolume.Left = 160;
            _tbVolume.Width = 230;
            _tbVolume.Height = 45;
            _tbVolume.Scroll += new EventHandler(TbVolume_Scroll);
            this.Controls.Add(_tbVolume);

            _chkMute = new CheckBox();
            _chkMute.Text = "Mute";
            _chkMute.Top = 676;
            _chkMute.Left = 400;
            _chkMute.Width = 80;
            _chkMute.Height = 28;
            _chkMute.CheckedChanged += new EventHandler(ChkMute_CheckedChanged);
            this.Controls.Add(_chkMute);

            _chkMicMute = new CheckBox();
            _chkMicMute.Text = "Mic Mute";
            _chkMicMute.Top = 676;
            _chkMicMute.Left = 480;
            _chkMicMute.Width = 100;
            _chkMicMute.Height = 28;
            _chkMicMute.CheckedChanged += new EventHandler(ChkMicMute_CheckedChanged);
            this.Controls.Add(_chkMicMute);

            // Нижній ряд медіа: має закінчуватися вище панелі завдань Windows.
            Button btnPrev = new Button() { Text = "⏪ Попередня", Top = 726, Left = 20, Width = 150, Height = 42 };
            btnPrev.Click += new EventHandler(BtnPrev_Click);
            this.Controls.Add(btnPrev);

            Button btnPlay = new Button() { Text = "⏯ Play / Pause", Top = 726, Left = 190, Width = 200, Height = 42 };
            btnPlay.Click += new EventHandler(BtnPlay_Click);
            this.Controls.Add(btnPlay);

            Button btnNext = new Button() { Text = "Наступна ⏩", Top = 726, Left = 410, Width = 160, Height = 42 };
            btnNext.Click += new EventHandler(BtnNext_Click);
            this.Controls.Add(btnNext);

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
            this.Controls.Add(_txtNetwork);

            _picAlbumArt = new PictureBox();
            _picAlbumArt.Top = 265;
            _picAlbumArt.Left = 590;
            _picAlbumArt.Width = 80;
            _picAlbumArt.Height = 80;
            _picAlbumArt.SizeMode = PictureBoxSizeMode.Zoom;
            _picAlbumArt.BorderStyle = BorderStyle.FixedSingle;
            this.Controls.Add(_picAlbumArt);

            _lblTrackTitle = new Label();
            _lblTrackTitle.Text = "Трек не відтворюється";
            _lblTrackTitle.Top = 264;
            _lblTrackTitle.Left = 685;
            _lblTrackTitle.Width = 475;
            _lblTrackTitle.Height = 28;
            _lblTrackTitle.AutoEllipsis = true;
            this.Controls.Add(_lblTrackTitle);

            _lblTrackArtist = new Label();
            _lblTrackArtist.Text = string.Empty;
            _lblTrackArtist.Top = 298;
            _lblTrackArtist.Left = 685;
            _lblTrackArtist.Width = 475;
            _lblTrackArtist.Height = 28;
            _lblTrackArtist.AutoEllipsis = true;
            this.Controls.Add(_lblTrackArtist);

            Label lblAppsHeader = new Label();
            lblAppsHeader.Text = "Гучність запущених програм:";
            lblAppsHeader.Top = 344;
            lblAppsHeader.Left = 590;
            lblAppsHeader.Width = 570;
            lblAppsHeader.Height = 26;
            this.Controls.Add(lblAppsHeader);

            // Висоту зменшено: панель програм більше не з'їдає місце
            // під нижнім рядом медіа-кнопок.
            _pnlApps = new FlowLayoutPanel();
            _pnlApps.Top = 374;
            _pnlApps.Left = 590;
            _pnlApps.Width = 570;
            _pnlApps.Height = 250;
            _pnlApps.AutoScroll = true;
            _pnlApps.BorderStyle = BorderStyle.FixedSingle;
            this.Controls.Add(_pnlApps);

            Panel espPanel = new Panel();
            espPanel.Top = 634;
            espPanel.Left = 590;
            espPanel.Width = 570;
            espPanel.Height = 236;
            espPanel.BorderStyle = BorderStyle.FixedSingle;
            espPanel.AutoScroll = true;
            this.Controls.Add(espPanel);

            Label lblEspHeader = new Label();
            lblEspHeader.Text = "ESP Console";
            lblEspHeader.Top = 8;
            lblEspHeader.Left = 10;
            lblEspHeader.Width = 200;
            lblEspHeader.Height = 24;
            lblEspHeader.Font = new Font("Segoe UI", 11F, FontStyle.Bold);
            espPanel.Controls.Add(lblEspHeader);

            _cmbPort = new ComboBox();
            _cmbPort.Top = 32;
            _cmbPort.Left = 10;
            _cmbPort.Width = 110;
            _cmbPort.Height = 30;
            _cmbPort.DropDownStyle = ComboBoxStyle.DropDownList;
            // Лише зміна користувачем: RefreshPorts міняє індекс програмно.
            _cmbPort.SelectionChangeCommitted += new EventHandler(CmbPort_SelectionChangeCommitted);
            espPanel.Controls.Add(_cmbPort);

            _btnConnect = new Button();
            _btnConnect.Text = "Підключити";
            _btnConnect.Top = 31;
            _btnConnect.Left = 128;
            _btnConnect.Width = 120;
            _btnConnect.Height = 32;
            _btnConnect.Click += new EventHandler(BtnConnect_Click);
            espPanel.Controls.Add(_btnConnect);

            _lblSerialStatus = new Label();
            _lblSerialStatus.Text = "Порт не підключено";
            _lblSerialStatus.Top = 37;
            _lblSerialStatus.Left = 256;
            _lblSerialStatus.Width = 304;
            _lblSerialStatus.Height = 24;
            _lblSerialStatus.AutoEllipsis = true;
            _lblSerialStatus.ForeColor = Color.Firebrick;
            espPanel.Controls.Add(_lblSerialStatus);

            _rtbEspLog = new RichTextBox();
            _rtbEspLog.Top = 68;
            _rtbEspLog.Left = 10;
            _rtbEspLog.Width = 550;
            _rtbEspLog.Height = 122;
            _rtbEspLog.ReadOnly = true;
            _rtbEspLog.BackColor = Color.Black;
            _rtbEspLog.ForeColor = Color.White;
            _rtbEspLog.Font = new Font("Consolas", 9F, FontStyle.Regular);
            _rtbEspLog.WordWrap = false;
            _rtbEspLog.HideSelection = false;
            espPanel.Controls.Add(_rtbEspLog);

            _btnLogPause = new Button();
            _btnLogPause.Text = "Пауза";
            _btnLogPause.Top = 196;
            _btnLogPause.Left = 10;
            _btnLogPause.Width = 110;
            _btnLogPause.Height = 30;
            _btnLogPause.Click += new EventHandler(BtnLogPause_Click);
            espPanel.Controls.Add(_btnLogPause);

            Button btnLogClear = new Button();
            btnLogClear.Text = "Очистити";
            btnLogClear.Top = 196;
            btnLogClear.Left = 128;
            btnLogClear.Width = 100;
            btnLogClear.Height = 30;
            btnLogClear.Click += new EventHandler(BtnLogClear_Click);
            espPanel.Controls.Add(btnLogClear);

            _txtManual = new TextBox();
            _txtManual.Top = 196;
            _txtManual.Left = 236;
            _txtManual.Width = 210;
            _txtManual.Height = 30;
            espPanel.Controls.Add(_txtManual);

            Button btnSend = new Button();
            btnSend.Text = "Надіслати";
            btnSend.Top = 195;
            btnSend.Left = 454;
            btnSend.Width = 106;
            btnSend.Height = 32;
            btnSend.Click += new EventHandler(BtnSend_Click);
            espPanel.Controls.Add(btnSend);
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
                _txtLog.Text = "Моніторинг на паузі.";
                _txtTasks.Text = "Моніторинг процесів на паузі.";
            }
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

            string gpuTemp = data.GpuTemperature > 0
                ? data.GpuTemperature + " °C" + (data.GpuTempIsEstimated ? " (iGPU)" : "")
                : "N/A";

            string cpuPower = data.CpuPowerWatts >= 0
                ? data.CpuPowerWatts.ToString(CultureInfo.InvariantCulture) + " W"
                : "н/д";
            string gpuPower = data.GpuPowerWatts >= 0
                ? data.GpuPowerWatts.ToString(CultureInfo.InvariantCulture) + " W"
                : "н/д";

            string log = "=== Показники заліза ===\r\n\r\n";
            log += string.Format("CPU Температура:\t{0} °C\r\n", data.CpuTemperature);
            log += string.Format("CPU Навантаження:\t{0} %\r\n", data.CpuLoad);
            log += string.Format("CPU Частота:\t\t{0} MHz\r\n", data.CpuClock);
            log += string.Format("CPU Потужність:\t{0}\r\n\r\n", cpuPower);

            log += string.Format("GPU Температура:\t{0}\r\n", gpuTemp);
            log += string.Format("GPU Навантаження:\t{0} %\r\n", data.GpuLoad);
            log += string.Format("GPU Частота:\t\t{0} MHz\r\n", data.GpuClock);
            log += string.Format("GPU Потужність:\t{0}\r\n\r\n", gpuPower);

            log += string.Format("ОЗП Використання:\t{0} %  ({1:0.0} / {2:0.0} GB)\r\n", data.RamUsagePercent, data.RamUsedGB, data.RamTotalGB);
            log += string.Format("ОЗП Частота:\t\t{0} MT/s\r\n", data.RamSpeedMts);

            _txtLog.Text = log;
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

            _bridge?.Dispose();
            _serial?.Dispose();
            _core?.Dispose();
            _picAlbumArt?.Image?.Dispose();
            _trayIcon?.Dispose();
            _trayMenu?.Dispose();
            base.OnFormClosing(e);
        }
    }
}
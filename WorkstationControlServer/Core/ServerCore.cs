using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WorkstationControlServer.Audio;
using WorkstationControlServer.Models;
using WorkstationControlServer.ProcessManagement;
using WorkstationControlServer.Sensors;
using WorkstationControlServer.SystemActions;

namespace WorkstationControlServer.Core
{
    public enum CommandSource
    {
        Form,
        Device
    }

    public delegate void TelemetryUpdatedHandler(TelemetryData data);
    public delegate void TrafficUpdatedHandler(double downloadMBps, double uploadMBps);
    public delegate void NetworkUpdatedHandler(string appName, string ip, int ping, string country);
    public delegate void MasterAudioChangedHandler(float volume, bool isMuted);
    public delegate void MicChangedHandler(bool isMuted);
    public delegate void AppAudioChangedHandler(List<AudioSessionInfo> sessions);
    public delegate void TrackChangedHandler(TrackState track);
    public delegate void ProfileChangedHandler(string windowTitle, string processName, string profile);
    public delegate void ProcessesUpdatedHandler(List<ProcessInfo> processes);

    // Єдине ядро для форми та ESP: фонове опитування, події стану і команди.
    // Створюється на UI-потоці, Start() викликається, коли контекст UI вже є.
    public class ServerCore : IDisposable
    {
        public event TelemetryUpdatedHandler? TelemetryUpdated;
        public event TrafficUpdatedHandler? TrafficUpdated;
        public event NetworkUpdatedHandler? NetworkUpdated;
        public event MasterAudioChangedHandler? MasterAudioChanged;
        public event MicChangedHandler? MicChanged;
        public event AppAudioChangedHandler? AppAudioChanged;
        public event TrackChangedHandler? TrackChanged;
        public event ProfileChangedHandler? ProfileChanged;
        public event ProcessesUpdatedHandler? ProcessesUpdated;

        private static readonly HashSet<string> ValidPages = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "dashboard", "audio", "media", "system", "game", "all", "none"
        };

        private readonly Settings _settings;
        private readonly TelemetryService _telemetry;
        private readonly AudioController _audio;
        private readonly NetworkMonitor _network;
        private readonly TrafficMonitor _traffic;
        private readonly ActiveWindowTracker _windowTracker;
        private readonly TaskManager _taskManager;
        private readonly MediaController _media;
        private readonly SystemController _sysController;
        private readonly BrightnessController _brightnessController;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();

        // На вкладці «Система» список процесів оновлюється раз на 2 с:
        // рідше, ніж опитування, але достатньо для екрана ESP.
        private static readonly TimeSpan ProcessPollInterval = TimeSpan.FromSeconds(2);

        private GsmTcTrackMonitor? _trackMonitor;
        private SynchronizationContext? _uiContext;
        private Task? _pollTask;
        private volatile string _activePage = "none";
        private DateTime _lastProcessesPoll = DateTime.MinValue;
        private int _audioPollPending;
        private bool _started;
        private bool _disposed;

        public ServerCore()
        {
            _settings = Settings.Load();

            _telemetry = new TelemetryService();
            _audio = new AudioController();
            _network = new NetworkMonitor();
            _traffic = new TrafficMonitor();
            _windowTracker = new ActiveWindowTracker();
            _taskManager = new TaskManager();
            _media = new MediaController();
            _sysController = new SystemController();
            _brightnessController = new BrightnessController();

            _audio.AudioStateChanged += Audio_AudioStateChanged;
            _audio.MicStateChanged += Audio_MicStateChanged;
            _network.NetworkStatsUpdated += Network_NetworkStatsUpdated;
        }

        public Settings Config
        {
            get { return _settings; }
        }

        public string ActivePage
        {
            get { return _activePage; }
        }

        public static bool IsValidPage(string page)
        {
            return !string.IsNullOrWhiteSpace(page) && ValidPages.Contains(page.Trim().ToLowerInvariant());
        }

        public void Start()
        {
            if (_started || _disposed)
            {
                return;
            }

            _started = true;
            _uiContext = SynchronizationContext.Current;

            _telemetry.Start();
            _network.Start();

            _trackMonitor = new GsmTcTrackMonitor();
            _trackMonitor.TrackChanged += TrackMonitor_TrackChanged;
            _trackMonitor.ErrorOccurred += TrackMonitor_ErrorOccurred;
            StartTrackMonitorAsync();

            AudioPoll();
            _pollTask = Task.Run(() => PollLoopAsync(_cts.Token));
        }

        // Сторінки задає ESP, форма перемикає all/none кнопкою «Почати моніторинг».
        public void SetActivePage(string page)
        {
            if (string.IsNullOrWhiteSpace(page))
            {
                return;
            }

            page = page.Trim().ToLowerInvariant();
            if (ValidPages.Contains(page))
            {
                _activePage = page;
            }
        }

        private static bool IsTelemetryPage(string page)
        {
            return page == "all" || page == "dashboard" || page == "game";
        }

        private static bool IsAudioPage(string page)
        {
            return page == "all" || page == "audio";
        }

        private async Task PollLoopAsync(CancellationToken token)
        {
            using PeriodicTimer timer = new PeriodicTimer(TimeSpan.FromSeconds(1));

            try
            {
                while (await timer.WaitForNextTickAsync(token))
                {
                    try
                    {
                        PollOnce();
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("Помилка фонового опитування: " + ex.Message);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Нормальна зупинка ядра
            }
        }

        private void PollOnce()
        {
            string page = _activePage;

            if (IsTelemetryPage(page))
            {
                TelemetryUpdated?.Invoke(_telemetry.GetCurrentTelemetry());
            }

            _traffic.UpdateStats(out double downloadMBps, out double uploadMBps);
            TrafficUpdated?.Invoke(downloadMBps, uploadMBps);

            string windowTitle = _windowTracker.GetActiveWindowTitle();
            string processName = _windowTracker.GetActiveWindowProcessName();
            string profile = _windowTracker.DetermineProfile(processName);
            ProfileChanged?.Invoke(windowTitle, processName, profile);

            // Топ-5 процесів перебирає всі процеси системи, тому фоновий
            // опис звузився до єдиного випадку, коли список справді
            // потрібен, — вкладка «Система» на ESP. Для форми список
            // оновлюється вручну (RefreshProcesses). У треї зі сторінкою
            // all/dashboard перебір не виконується взагалі.
            if (page == "system" &&
                (DateTime.UtcNow - _lastProcessesPoll) >= ProcessPollInterval)
            {
                _lastProcessesPoll = DateTime.UtcNow;
                ProcessesUpdated?.Invoke(_taskManager.GetTopProcesses(5));
            }

            if (IsAudioPage(page))
            {
                RequestAudioPoll();
            }
        }

        // Ручне оновлення списку процесів для форми: єдиний шлях,
        // яким ProcessesUpdated викликається після відмови від фону.
        public void RefreshProcesses()
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                ProcessesUpdated?.Invoke(_taskManager.GetTopProcesses(5));
            }
            catch (Exception ex)
            {
                Log.Error("оновлення списку процесів", ex);
            }
        }

        // Аудіо — COM-об'єкти, створені на UI-потоці, тому читаємо їх теж на UI-потоці.
        private void RequestAudioPoll()
        {
            if (Interlocked.Exchange(ref _audioPollPending, 1) == 1)
            {
                return;
            }

            RunOnUi(AudioPoll);
        }

        private void AudioPoll()
        {
            try
            {
                if (_disposed)
                {
                    return;
                }

                MasterAudioChanged?.Invoke(_audio.GetMasterVolume(), _audio.GetMute());
                MicChanged?.Invoke(_audio.GetMicMute());
                AppAudioChanged?.Invoke(_audio.GetAppSessions());
            }
            catch (Exception ex)
            {
                Console.WriteLine("Помилка опитування аудіо: " + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _audioPollPending, 0);
            }
        }

        private void Audio_AudioStateChanged(float volume, bool isMuted)
        {
            if (IsAudioPage(_activePage))
            {
                MasterAudioChanged?.Invoke(volume, isMuted);
            }
        }

        private void Audio_MicStateChanged(bool isMuted)
        {
            if (IsAudioPage(_activePage))
            {
                MicChanged?.Invoke(isMuted);
            }
        }

        private void Network_NetworkStatsUpdated(string appName, string ip, int ping, string country)
        {
            if (IsTelemetryPage(_activePage))
            {
                NetworkUpdated?.Invoke(appName, ip, ping, country);
            }
        }

        private void TrackMonitor_TrackChanged(TrackState track)
        {
            TrackChanged?.Invoke(track);
        }

        private void TrackMonitor_ErrorOccurred(Exception exception)
        {
            Console.WriteLine("Помилка медіасесії: " + exception.Message);
        }

        private async void StartTrackMonitorAsync()
        {
            GsmTcTrackMonitor? monitor = _trackMonitor;
            if (monitor == null)
            {
                return;
            }

            try
            {
                await monitor.StartAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine("Помилка запуску медіасесії: " + ex.Message);
            }
        }

        // Source поки не впливає на події: захист від відлуння робитиме DeviceBridge (етап 3).
        public void SetMasterVolume(CommandSource source, float levelPercent)
        {
            RunOnUi(() => _audio.SetMasterVolume(levelPercent));
        }

        public void SetMute(CommandSource source, bool mute)
        {
            RunOnUi(() => _audio.SetMute(mute));
        }

        public void SetMicMute(CommandSource source, bool mute)
        {
            RunOnUi(() => _audio.SetMicMute(mute));
        }

        public void SetAppVolume(CommandSource source, string processName, float levelPercent)
        {
            RunOnUi(() => _audio.SetApplicationVolume(processName, levelPercent));
        }

        public void SetAppMute(CommandSource source, string processName, bool mute)
        {
            RunOnUi(() => _audio.SetApplicationMute(processName, mute));
        }

        public void MediaPrev(CommandSource source)
        {
            RunOnUi(_media.PrevTrack);
        }

        public void MediaNext(CommandSource source)
        {
            RunOnUi(_media.NextTrack);
        }

        public void MediaPlayPause(CommandSource source)
        {
            RunOnUi(_media.PlayPause);
        }

        public void SetBrightness(CommandSource source, int value)
        {
            RunOnUi(() => _brightnessController.SetBrightness(value));
        }

        public void LockPC(CommandSource source)
        {
            RunOnUi(_sysController.LockPC);
        }

        public void TurnOffMonitor(CommandSource source)
        {
            RunOnUi(_sysController.TurnOffMonitor);
        }

        public void SleepPC(CommandSource source)
        {
            if (source == CommandSource.Device && !_settings.AllowPowerCommands)
            {
                return;
            }

            RunOnUi(_sysController.SleepPC);
        }

        public void ShutdownPC(CommandSource source)
        {
            if (source == CommandSource.Device && !_settings.AllowPowerCommands)
            {
                return;
            }

            RunOnUi(_sysController.ShutdownPC);
        }

        public int GetBrightness()
        {
            return _brightnessController.GetBrightness();
        }

        private void RunOnUi(Action action)
        {
            if (_disposed)
            {
                return;
            }

            if (_uiContext == null || ReferenceEquals(SynchronizationContext.Current, _uiContext))
            {
                action();
                return;
            }

            _uiContext.Post(delegate { action(); }, null);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _cts.Cancel();

            try
            {
                _pollTask?.Wait(2000);
            }
            catch (AggregateException)
            {
                // Потік уже завершився
            }

            _network.Dispose();
            _telemetry.Stop();
            _audio.Dispose();

            if (_trackMonitor != null)
            {
                _trackMonitor.TrackChanged -= TrackMonitor_TrackChanged;
                _trackMonitor.ErrorOccurred -= TrackMonitor_ErrorOccurred;
                _trackMonitor.Dispose();
                _trackMonitor = null;
            }

            _audio.AudioStateChanged -= Audio_AudioStateChanged;
            _audio.MicStateChanged -= Audio_MicStateChanged;
            _network.NetworkStatsUpdated -= Network_NetworkStatsUpdated;

            _cts.Dispose();
        }
    }
}
---

### touch_debug/pc/Core/ServerCore.cs

```csharp
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WorkstationControlServer.Audio;
using WorkstationControlServer.Models;
using WorkstationControlServer.ProcessManagement;
using WorkstationControlServer.Sensors;
using WorkstationControlServer.Statistics;
using WorkstationControlServer.StressTest;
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
        public event ProcessesUpdatedHandler? ProcessesUpdated;

        private static readonly HashSet<string> ValidPages = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "dashboard", "audio", "media", "system", "stress", "session", "all", "none"
        };

        private readonly Settings _settings;
        private readonly TelemetryService _telemetry;
        private readonly SessionStats _sessionStats = new SessionStats();
        private readonly StressManager _stressManager = new StressManager();
        private readonly AudioController _audio;
        private readonly NetworkMonitor _network;
        private readonly TrafficMonitor _traffic;
        private readonly TaskManager _taskManager;
        private readonly MediaController _media;
        private readonly SystemController _sysController;
        private readonly BrightnessController _brightnessController;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();

        private GsmTcTrackMonitor? _trackMonitor;
        // Останній відомий стан треку: потрібен, щоб віддати UI актуальний
        // кеш без нового запиту до медіасесії після розгортання з трею.
        private TrackState _lastTrack = new TrackState(string.Empty, string.Empty, null, false);
        private SynchronizationContext? _uiContext;
        private Task? _pollTask;
        private volatile string _activePage = "none";
        private volatile bool _uiHidden;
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

        /// <summary>Статистика поточного сеансу (піки, середні, історія).</summary>
        public SessionStats Stats
        {
            get { return _sessionStats; }
        }

        /// <summary>Керування стрес-тестами CPU/GPU/RAM.</summary>
        public StressManager Stress
        {
            get { return _stressManager; }
        }

        public string ActivePage
        {
            get { return _activePage; }
        }

        // Стан видимості головного вікна ПК: коли вікно в треї, а на платі
        // відкрита вкладка без телеметрії, Traffic і Network не опитуються.
        public bool UiHidden
        {
            get { return _uiHidden; }
            set { _uiHidden = value; }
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
            return page == "all" || page == "dashboard";
        }

        // Вкладки «Стрес» і «Сеанс» теж потребують свіжої телеметрії:
        // перша показує поточні навантаження, друга — піки та час сеансу.
        private static bool IsStressPage(string page)
        {
            return page == "all" || page == "stress" || page == "session";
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
            bool telemetry = IsTelemetryPage(page);
            bool stressPage = IsStressPage(page);

            // Traffic і Network опитуються лише тоді, коли потрібні:
            // відкрита вкладка телеметрії на платі АБО видиме вікно ПК.
            bool needNetwork = telemetry || !_uiHidden;

            // Статистику сеансу збираємо, поки відкрита телеметрія/стрес
            // або поки виконується тест: інакше перехід на іншу вкладку
            // загубив би піки температур посеред сеансу.
            bool stressActive = _stressManager.GetActiveStatus() != StressManager.StatusNone;
            if (telemetry || stressPage || stressActive)
            {
                TelemetryData data = _telemetry.GetCurrentTelemetry();
                _sessionStats.Update(data);
                TelemetryUpdated?.Invoke(data);
            }

            if (needNetwork)
            {
                _traffic.UpdateStats(out double downloadMBps, out double uploadMBps);
                TrafficUpdated?.Invoke(downloadMBps, uploadMBps);
                _network.Start();
            }
            else
            {
                _network.Stop();
            }

            // Топ-5 процесів більше не перебирається у фоні: екран
            // SCR_SYSTEM список процесів не показує, а перебір усіх
            // процесів системи щосекунди — марна робота. Список
            // оновлюється лише вручну (RefreshProcesses) з форми ПК.
            if (IsAudioPage(page))
            {
                RequestAudioPoll();
            }
        }

        // Повторна публікація актуального стану аудіо та медіа у події UI.
        // Викликається при розгортанні вікна з трею, де події не малювались.
        public void RequestUiRefresh()
        {
            if (_disposed)
            {
                return;
            }

            RunOnUi(() =>
            {
                if (_disposed)
                {
                    return;
                }

                MasterAudioChanged?.Invoke(_audio.GetMasterVolume(), _audio.GetMute());
                MicChanged?.Invoke(_audio.GetMicMute());
                AppAudioChanged?.Invoke(_audio.GetAppSessions());
                TrackChanged?.Invoke(_lastTrack);
            });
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
            _lastTrack = track;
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

        /// <summary>Запускає стрес-тест: "CPU", "GPU", "RAM" або "ALL".</summary>
        public void StartStress(string target)
        {
            if (_disposed)
            {
                return;
            }

            _stressManager.StartTest(target);
        }

        /// <summary>Зупиняє всі активні стрес-тести.</summary>
        public void StopStress()
        {
            _stressManager.StopAll();
        }

        /// <summary>Зупиняє лише вказаний тест: "CPU", "GPU", "RAM" або "ALL".</summary>
        public void StopStress(string target)
        {
            if (_disposed)
            {
                return;
            }

            _stressManager.StopTest(target);
        }

        /// <summary>Починає новий сеанс статистики.</summary>
        public void ResetSession()
        {
            _sessionStats.Reset();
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
            _stressManager.Dispose();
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
```


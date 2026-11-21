using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WorkstationControlServer.Audio;
using WorkstationControlServer.Core;
using WorkstationControlServer.Models;
using WorkstationControlServer.ProcessManagement;
using WorkstationControlServer.Sensors;

namespace WorkstationControlServer.Communication
{
    // Місток між подіями ServerCore та рядковим протоколом ESP.
    public class DeviceBridge : IDisposable
    {
        private static readonly TimeSpan VolumeInterval = TimeSpan.FromMilliseconds(50);
        private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan ProcsInterval = TimeSpan.FromSeconds(2);

        private readonly ServerCore _core;
        private readonly SerialManager _serial;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly object _sync = new object();

        private string _appName = string.Empty;
        private string _ip = string.Empty;
        private int _ping = -1;
        private string _country = string.Empty;

        private int _volume;
        private bool _isMuted;
        private bool _isMicMuted;
        private bool _hasAudio;
        private List<AudioSessionInfo> _sessions = new List<AudioSessionInfo>();
        private TrackState? _track;
        private string _profile = string.Empty;

        // Вікно, протягом якого не відправляємо назад те, що прийшло з ESP.
        // ПК опитує гучність раз на секунду, тому підтвердження може прийти
        // із запізненням і смикнути повзунок на платі назад.
        private static readonly TimeSpan EchoWindow = TimeSpan.FromMilliseconds(1200);

        private DateTime _suppressVolumeEchoUntil = DateTime.MinValue;
        private DateTime _suppressAppsEchoUntil = DateTime.MinValue;

        private string _lastVolumeJson = string.Empty;
        private string _lastAppsJson = string.Empty;
        private string _lastMediaJson = string.Empty;
        private string _lastProfile = string.Empty;
        private DateTime _lastVolumeSent = DateTime.MinValue;
        private DateTime _lastProcsSent = DateTime.MinValue;
        private DateTime _lastSend = DateTime.MinValue;
        private bool _volumePending;
        private bool _connected;
        private bool _disposed;

        private Task? _timerTask;

        public DeviceBridge(ServerCore core, SerialManager serial)
        {
            _core = core;
            _serial = serial;

            _core.TelemetryUpdated += Core_TelemetryUpdated;
            _core.TrafficUpdated += Core_TrafficUpdated;
            _core.NetworkUpdated += Core_NetworkUpdated;
            _core.MasterAudioChanged += Core_MasterAudioChanged;
            _core.MicChanged += Core_MicChanged;
            _core.AppAudioChanged += Core_AppAudioChanged;
            _core.TrackChanged += Core_TrackChanged;
            _core.ProfileChanged += Core_ProfileChanged;
            _core.ProcessesUpdated += Core_ProcessesUpdated;

            _serial.ConnectionChanged += Serial_ConnectionChanged;
            _serial.LineReceived += Serial_LineReceived;

            _timerTask = Task.Run(() => TimerLoopAsync(_cts.Token));
        }

        private static bool IsTelemetryPage(string page)
        {
            return page == "all" || page == "dashboard" || page == "game";
        }

        private static bool IsAudioPage(string page)
        {
            return page == "all" || page == "audio";
        }

        private static bool IsProcessesPage(string page)
        {
            return page == "all" || page == "dashboard" || page == "system";
        }

        private void Serial_ConnectionChanged(bool isConnected, string portName)
        {
            lock (_sync)
            {
                _connected = isConnected;
            }

            if (isConnected)
            {
                SendSnapshot();
            }
        }

        // Відкриття CH340 може перезапустити ESP, тому снимок шлемо і на hello від плати.
        private void SendSnapshot()
        {
            lock (_sync)
            {
                Send(Protocol.Hello(), SendPriority.High);
                SendVolume(true);
                SendApps(true);
                SendMedia(true);
                SendProfile(true);
            }
        }

        private void Serial_LineReceived(string line)
        {
            if (!Protocol.TryParseCommand(line, out EspCommand? command, out string error))
            {
                if (error.Length > 0)
                {
                    lock (_sync)
                    {
                        Send(Protocol.Error(error), SendPriority.High);
                    }
                }

                return;
            }

            if (command == null)
            {
                return;
            }

            HandleCommand(command);
        }

        private void HandleCommand(EspCommand command)
        {
            switch (command.Type)
            {
                case EspCommandType.Hello:
                    SendSnapshot();
                    break;

                case EspCommandType.Pong:
                    break;

                case EspCommandType.Page:
                    _core.SetActivePage(command.Action);
                    break;

                case EspCommandType.Volume:
                    lock (_sync)
                    {
                        _volume = command.Value;
                        _hasAudio = true;
                        // Той самий рядок, що прийде з наступного опитування:
                        // без цього SendVolume вважатиме стан зміненим.
                        _lastVolumeJson = Protocol.Volume(_volume, _isMuted, _isMicMuted);
                        _suppressVolumeEchoUntil = DateTime.UtcNow + EchoWindow;
                    }

                    _core.SetMasterVolume(CommandSource.Device, command.Value);
                    break;

                case EspCommandType.Mute:
                    lock (_sync)
                    {
                        _isMuted = command.Flag;
                        _lastVolumeJson = Protocol.Volume(_volume, _isMuted, _isMicMuted);
                    }

                    _core.SetMute(CommandSource.Device, command.Flag);
                    break;

                case EspCommandType.MicMute:
                    lock (_sync)
                    {
                        _isMicMuted = command.Flag;
                        _lastVolumeJson = Protocol.Volume(_volume, _isMuted, _isMicMuted);
                    }

                    _core.SetMicMute(CommandSource.Device, command.Flag);
                    break;

                case EspCommandType.AppVolume:
                    lock (_sync)
                    {
                        // Перший рядок списку програм міг змінитися саме через
                        // ESP: не відлунюємо його назад тим самим значенням.
                        _suppressAppsEchoUntil = DateTime.UtcNow + EchoWindow;
                    }

                    _core.SetAppVolume(CommandSource.Device, command.Name, command.Value);
                    break;

                case EspCommandType.AppMute:
                    _core.SetAppMute(CommandSource.Device, command.Name, command.Flag);
                    break;

                case EspCommandType.Media:
                    if (command.Action == "prev")
                    {
                        _core.MediaPrev(CommandSource.Device);
                    }
                    else if (command.Action == "next")
                    {
                        _core.MediaNext(CommandSource.Device);
                    }
                    else
                    {
                        _core.MediaPlayPause(CommandSource.Device);
                    }

                    break;

                case EspCommandType.Brightness:
                    _core.SetBrightness(CommandSource.Device, command.Value);
                    break;

                case EspCommandType.System:
                    HandleSystem(command.Action);
                    break;
            }
        }

        private void HandleSystem(string action)
        {
            if (action == "lock")
            {
                _core.LockPC(CommandSource.Device);
                return;
            }

            if (action == "screenoff")
            {
                _core.TurnOffMonitor(CommandSource.Device);
                return;
            }

            if (!_core.Config.AllowPowerCommands)
            {
                lock (_sync)
                {
                    Send(Protocol.Error("power commands disabled"), SendPriority.High);
                }

                return;
            }

            if (action == "sleep")
            {
                _core.SleepPC(CommandSource.Device);
            }
            else if (action == "shutdown")
            {
                _core.ShutdownPC(CommandSource.Device);
            }
        }

        private void Core_TelemetryUpdated(TelemetryData data)
        {
            lock (_sync)
            {
                if (IsTelemetryPage(_core.ActivePage))
                {
                    Send(Protocol.Telemetry(data), SendPriority.Normal);
                }
            }
        }

        private void Core_TrafficUpdated(double downloadMBps, double uploadMBps)
        {
            lock (_sync)
            {
                if (IsTelemetryPage(_core.ActivePage))
                {
                    Send(Protocol.Network(_appName, _ip, _ping, _country, downloadMBps, uploadMBps), SendPriority.Normal);
                }
            }
        }

        private void Core_NetworkUpdated(string appName, string ip, int ping, string country)
        {
            lock (_sync)
            {
                _appName = appName;
                _ip = ip;
                _ping = ping;
                _country = country;
            }
        }

        private void Core_MasterAudioChanged(float volume, bool isMuted)
        {
            lock (_sync)
            {
                _volume = Math.Clamp((int)Math.Round(volume), 0, 100);
                _isMuted = isMuted;
                _hasAudio = true;

                // Підтвердження власної зміни на ESP не потрібне: воно повертає
                // ползунок назад, поки палець ще на екрані.
                if (DateTime.UtcNow < _suppressVolumeEchoUntil)
                {
                    _lastVolumeJson = Protocol.Volume(_volume, _isMuted, _isMicMuted);
                    return;
                }

                SendVolume(false);
            }
        }

        private void Core_MicChanged(bool isMuted)
        {
            lock (_sync)
            {
                _isMicMuted = isMuted;
                SendVolume(false);
            }
        }

        private void Core_AppAudioChanged(List<AudioSessionInfo> sessions)
        {
            lock (_sync)
            {
                _sessions = sessions;

                if (!IsAudioPage(_core.ActivePage))
                {
                    return;
                }

                string json = Protocol.Apps(sessions);

                if (DateTime.UtcNow < _suppressAppsEchoUntil)
                {
                    // Зміну зробив ESP: запам'ятовуємо стан, але не відправляємо
                    // його назад, щоб ползунок не стрибнув під пальцем.
                    _lastAppsJson = json;
                    return;
                }

                _lastAppsJson = json;
                Send(json, SendPriority.Normal);
            }
        }

        private void Core_TrackChanged(TrackState track)
        {
            lock (_sync)
            {
                _track = track;
                SendMedia(false);
            }
        }

        private void Core_ProfileChanged(string windowTitle, string processName, string profile)
        {
            lock (_sync)
            {
                _profile = profile;
                SendProfile(false);
            }
        }

        private void Core_ProcessesUpdated(List<ProcessInfo> processes)
        {
            lock (_sync)
            {
                if (!IsProcessesPage(_core.ActivePage))
                {
                    return;
                }

                DateTime now = DateTime.UtcNow;
                if (now - _lastProcsSent < ProcsInterval)
                {
                    return;
                }

                _lastProcsSent = now;
                Send(Protocol.Processes(processes), SendPriority.Normal);
            }
        }

        private void SendVolume(bool force)
        {
            if (!_hasAudio && !force)
            {
                return;
            }

            string json = Protocol.Volume(_volume, _isMuted, _isMicMuted);
            if (!force && json == _lastVolumeJson)
            {
                return;
            }

            DateTime now = DateTime.UtcNow;
            if (!force && now - _lastVolumeSent < VolumeInterval)
            {
                _volumePending = true;
                return;
            }

            _lastVolumeSent = now;
            _volumePending = false;
            _lastVolumeJson = json;
            Send(json, SendPriority.Normal);
        }

        private void SendApps(bool force)
        {
            string json = Protocol.Apps(_sessions);
            if (!force && json == _lastAppsJson)
            {
                return;
            }

            _lastAppsJson = json;
            Send(json, SendPriority.Normal);
        }

        private void SendMedia(bool force)
        {
            string json = Protocol.Media(_track ?? new TrackState(string.Empty, string.Empty, null, false));
            if (!force && json == _lastMediaJson)
            {
                return;
            }

            _lastMediaJson = json;
            Send(json, SendPriority.Normal);
        }

        private void SendProfile(bool force)
        {
            if (string.IsNullOrEmpty(_profile))
            {
                return;
            }

            if (!force && _profile == _lastProfile)
            {
                return;
            }

            _lastProfile = _profile;
            Send(Protocol.Profile(_profile), SendPriority.Normal);
        }

        private void Send(string json, SendPriority priority)
        {
            if (_disposed || !_connected)
            {
                return;
            }

            if (_serial.SendLine(json, priority))
            {
                _lastSend = DateTime.UtcNow;
            }
        }

        private async Task TimerLoopAsync(CancellationToken token)
        {
            using PeriodicTimer timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));

            try
            {
                while (await timer.WaitForNextTickAsync(token))
                {
                    try
                    {
                        Tick();
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine("Помилка DeviceBridge: " + ex.Message);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Нормальна зупинка
            }
        }

        private void Tick()
        {
            lock (_sync)
            {
                if (!_connected)
                {
                    return;
                }

                DateTime now = DateTime.UtcNow;

                if (_volumePending && now - _lastVolumeSent >= VolumeInterval)
                {
                    _volumePending = false;
                    SendVolume(false);
                }

                if (now - _lastSend >= PingInterval)
                {
                    Send(Protocol.Ping(), SendPriority.High);
                }
            }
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
                _timerTask?.Wait(1000);
            }
            catch (AggregateException)
            {
                // Потік уже завершився
            }

            _core.TelemetryUpdated -= Core_TelemetryUpdated;
            _core.TrafficUpdated -= Core_TrafficUpdated;
            _core.NetworkUpdated -= Core_NetworkUpdated;
            _core.MasterAudioChanged -= Core_MasterAudioChanged;
            _core.MicChanged -= Core_MicChanged;
            _core.AppAudioChanged -= Core_AppAudioChanged;
            _core.TrackChanged -= Core_TrackChanged;
            _core.ProfileChanged -= Core_ProfileChanged;
            _core.ProcessesUpdated -= Core_ProcessesUpdated;

            _serial.ConnectionChanged -= Serial_ConnectionChanged;
            _serial.LineReceived -= Serial_LineReceived;

            _cts.Dispose();
        }
    }
}
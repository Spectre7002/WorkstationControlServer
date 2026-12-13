---

### touch_debug/pc/Communication/DeviceBridge.cs

```csharp
using System;
using System.Collections.Generic;
using System.Globalization;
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

        // Обкладинка: один шматок за раз, не частіше ніж раз на 50 мс.
        // Рядок з 512 байт даних - це ~730 байт JSON, тобто ~65 мс на
        // 921600 бод; частіше слати сенсу немає, порт і так зайнятий.
        private static readonly TimeSpan ArtInterval = TimeSpan.FromMilliseconds(50);

        private readonly ServerCore _core;
        private readonly SerialManager _serial;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly object _sync = new object();
        private readonly object _stressSync = new object();

        // Команди стрес-тестів виконуються послідовно у фоні: зупинка може
        // тривати секунди (Join + GC), але порядок start/stop має зберігатися,
        // інакше пізній start міг би оживити щойно зупинений тест.
        private Task _stressChain = Task.CompletedTask;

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

        // Вікно, протягом якого не відправляємо назад те, що прийшло з ESP.
        // ПК опитує гучність раз на секунду, тому підтвердження може прийти
        // із запізненням і смикнути повзунок на платі назад.
        private static readonly TimeSpan EchoWindow = TimeSpan.FromMilliseconds(1200);

        private DateTime _suppressVolumeEchoUntil = DateTime.MinValue;
        private DateTime _suppressAppsEchoUntil = DateTime.MinValue;

        private string _lastVolumeJson = string.Empty;
        private string _lastAppsJson = string.Empty;
        private string _lastMediaJson = string.Empty;
        private DateTime _lastVolumeSent = DateTime.MinValue;
        private DateTime _lastProcsSent = DateTime.MinValue;
        private DateTime _lastSend = DateTime.MinValue;
        private bool _volumePending;
        private bool _connected;
        private bool _disposed;

        // Стан передачі обкладинки.
        private int _artId;
        private int _artShownId;
        private byte[]? _artPending;
        private int _artOffset;
        private int _artTotal;
        private bool _artBeginSent;
        private DateTime _lastArtSent = DateTime.MinValue;
        private int _artGeneration;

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
            _core.ProcessesUpdated += Core_ProcessesUpdated;

            _serial.ConnectionChanged += Serial_ConnectionChanged;
            _serial.LineReceived += Serial_LineReceived;

            _timerTask = Task.Run(() => TimerLoopAsync(_cts.Token));
        }

        private static bool IsTelemetryPage(string page)
        {
            return page == "all" || page == "dashboard";
        }

        private static bool IsAudioPage(string page)
        {
            return page == "all" || page == "audio";
        }

        private static bool IsProcessesPage(string page)
        {
            return page == "all" || page == "dashboard" || page == "system";
        }

        // Вкладки «Стрес» і «Сеанс» на ESP живляться пакетом t:"stress".
        private static bool IsStressPage(string page)
        {
            return page == "all" || page == "stress" || page == "session";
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
            byte[]? art;

            lock (_sync)
            {
                // ESP перезапустилась і нічого не памʼятає про обкладинку:
                // передачу починаємо заново з новим id.
                _artOffset = 0;
                _artTotal = 0;
                _artBeginSent = false;
                _artShownId = 0;

                // Читання _track - під м'ютексом: інакше є гонка з
                // Core_TrackChanged, який пише _track з іншого потоку.
                art = _track?.AlbumArt;

                Send(Protocol.Hello(), SendPriority.High);
                SendVolume(true);
                SendApps(true);
                SendMedia(true);
            }

            // Обкладинку після перепідключення надсилаємо знову.
            if (art != null && art.Length > 0)
            {
                StartArtDecode(art);
            }
        }

        private void Serial_LineReceived(string line)
        {
            // На вбудованому USB CDC разом із протоколом ідуть діагностичні
            // логи прошивки ("[APP] ...") і повідомлення завантажувача.
            // Вони не є JSON, тому це не помилка протоколу: мовчки ігноруємо,
            // інакше на кожен лог ПК відповідав би пакетом "err".
            if (!LooksLikeProtocolLine(line))
            {
                return;
            }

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

        // Протокол спілкується лише JSON-об'єктами, що починаються з '{'.
        private static bool LooksLikeProtocolLine(string line)
        {
            for (int i = 0; i < line.Length; i++)
            {
                char ch = line[i];
                if (ch == ' ' || ch == '\t')
                {
                    continue;
                }

                return ch == '{';
            }

            return false;
        }

        private void HandleCommand(EspCommand command)
        {
            switch (command.Type)
            {
                case EspCommandType.Hello:
                    // Плата тільки-но підключилася й ще не обрала сторінку:
                    // ставимо dashboard, щоб сервер одразу почав надсилати
                    // телеметрію без ручного перемикання вкладок.
                    if (_core.ActivePage == "none")
                    {
                        _core.SetActivePage("dashboard");
                    }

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
                        // Вікно придушення відлуння: фонове опитування не має
                        // відкотити стан кнопки на платі до завершення COM-виклику.
                        _suppressVolumeEchoUntil = DateTime.UtcNow + EchoWindow;
                    }

                    _core.SetMute(CommandSource.Device, command.Flag);
                    break;

                case EspCommandType.MicMute:
                    lock (_sync)
                    {
                        _isMicMuted = command.Flag;
                        _lastVolumeJson = Protocol.Volume(_volume, _isMuted, _isMicMuted);
                        _suppressVolumeEchoUntil = DateTime.UtcNow + EchoWindow;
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
                    lock (_sync)
                    {
                        _suppressAppsEchoUntil = DateTime.UtcNow + EchoWindow;
                    }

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

                case EspCommandType.StressStart:
                    EnqueueStressOperation(() => _core.StartStress(command.Action));
                    break;

                case EspCommandType.StressStop:
                    if (command.Action.Length == 0)
                    {
                        EnqueueStressOperation(_core.StopStress);
                    }
                    else
                    {
                        EnqueueStressOperation(() => _core.StopStress(command.Action));
                    }

                    break;

                case EspCommandType.SessionReset:
                    _core.ResetSession();
                    break;
            }
        }

        // Виконує стрес-команди одну за одною у фоні, не блокуючи приймання
        // Serial. Помилка не рве ланцюжок: наступна команда все одно виконається.
        private void EnqueueStressOperation(Action operation)
        {
            lock (_stressSync)
            {
                if (_disposed)
                {
                    return;
                }

                _stressChain = _stressChain.ContinueWith(
                    _ =>
                    {
                        if (_disposed)
                        {
                            return;
                        }

                        try
                        {
                            operation();
                        }
                        catch (Exception ex)
                        {
                            lock (_sync)
                            {
                                Send(Protocol.Error("stress: " + ex.Message), SendPriority.High);
                            }
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default);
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
                string page = _core.ActivePage;

                // Годинник на платі бере час із ПК: у ESP немає RTC,
                // а NTP піднімати заради HH:mm недоцільно.
                string time = DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture);

                if (IsTelemetryPage(page))
                {
                    Send(Protocol.Telemetry(data, time), SendPriority.Normal);
                }

                if (IsStressPage(page))
                {
                    string status = _core.Stress.GetActiveStatus();
                    Send(
                        Protocol.StressTelemetry(
                            data,
                            _core.Stats,
                            status,
                            _core.Stats.ElapsedSeconds,
                            time),
                        SendPriority.Normal);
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

                // Підтвердження власної зміни мікрофона на ESP не потрібне:
                // поки палець на екрані, echo-вікно придушує повернення стану.
                if (DateTime.UtcNow < _suppressVolumeEchoUntil)
                {
                    _lastVolumeJson = Protocol.Volume(_volume, _isMuted, _isMicMuted);
                    return;
                }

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

                // Назву й виконавця показуємо одразу, з попередньою
                // обкладинкою: новий art id прийде після передачі.
                SendMedia(false);
            }

            StartArtDecode(track.AlbumArt);
        }

        // Декодування JPEG/PNG і масштабування - не для UI-потоку,
        // тому обкладинка готується у фоновій задачі.
        private void StartArtDecode(byte[]? source)
        {
            if (_disposed)
            {
                return;
            }

            if (source == null || source.Length == 0)
            {
                lock (_sync)
                {
                    // Нове покоління: фонове декодування попереднього треку
                    // не має права перезаписати порожню обкладинку після
                    // перемикання на трек без зображення.
                    _artGeneration++;
                    _artPending = null;
                    _artOffset = 0;
                    _artTotal = 0;
                    _artBeginSent = false;
                    _artShownId = 0;
                    SendMedia(false);
                }

                return;
            }

            // Покоління захищає від гонки: якщо трек змінився, поки
            // декодувалась попередня обкладинка, результат застаріє
            // і не перезапише нове зображення.
            int generation;
            lock (_sync)
            {
                _artGeneration++;
                generation = _artGeneration;
            }

            _ = Task.Run(() =>
            {
                byte[]? encoded = AlbumArtEncoder.Encode(source);

                lock (_sync)
                {
                    if (_disposed || generation != _artGeneration)
                    {
                        return;
                    }

                    if (encoded == null || encoded.Length == 0)
                    {
                        _artPending = null;
                        _artTotal = 0;
                        _artOffset = 0;
                        _artBeginSent = false;
                        _artShownId = 0;
                        SendMedia(false);
                        return;
                    }

                    _artPending = encoded;
                    _artOffset = 0;
                    _artBeginSent = false;
                    _artTotal = (encoded.Length + Protocol.ArtChunkBytes - 1) / Protocol.ArtChunkBytes;
                    _artId++;
                }
            });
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
            SendMedia(force, SendPriority.Normal);
        }

        private void SendMedia(bool force, SendPriority priority)
        {
            TrackState track = _track ?? new TrackState(string.Empty, string.Empty, null, false);
            string json = Protocol.Media(track, _artShownId);
            if (!force && json == _lastMediaJson)
            {
                return;
            }

            _lastMediaJson = json;
            Send(json, priority);
        }

        // Обкладинка має найнижчий пріоритет, тому повний цикл передачі
        // віддаємо невеликими порціями за такт: телеметрія й команди не
        // чекають у черзі за 25 шматками.
        private const int ArtChunksPerTick = 8;

        private void PumpArt(DateTime now)
        {
            if (_artPending == null || _artTotal <= 0)
            {
                return;
            }

            if (now - _lastArtSent < ArtInterval)
            {
                return;
            }

            _lastArtSent = now;

            if (!_artBeginSent)
            {
                if (Send(Protocol.ArtBegin(_artId, AlbumArtEncoder.Size, AlbumArtEncoder.Size), SendPriority.Low))
                {
                    _artBeginSent = true;
                }

                return;
            }

            for (int sent = 0; sent < ArtChunksPerTick; sent++)
            {
                if (_artOffset >= _artPending.Length)
                {
                    break;
                }

                int count = Math.Min(Protocol.ArtChunkBytes, _artPending.Length - _artOffset);
                int index = _artOffset / Protocol.ArtChunkBytes;

                string json = Protocol.ArtChunk(_artId, index, _artTotal, _artPending, _artOffset, count);
                if (!Send(json, SendPriority.Low))
                {
                    // Черга заповнена: решту відправимо наступного такту.
                    return;
                }

                _artOffset += count;
                _lastSend = now;
            }

            if (_artOffset >= _artPending.Length)
            {
                // Усі шматки пішли: тепер media з новим art id покаже
                // обкладинку на платі. Буфер звільняємо, щоб PumpArt
                // не повторював цю гілку на кожному такті.
                _artShownId = _artId;
                _artPending = null;
                _artOffset = 0;
                _artTotal = 0;
                _artBeginSent = false;

                // Повідомлення про нову обкладинку важливіше за
                // телеметрію: у черзі Low уже стоять шматки, тому
                // штовхаємо media вперед, інакше плата покаже
                // обкладинку із запізненням на кілька секунд.
                SendMedia(false, SendPriority.High);
            }
        }

        private bool Send(string json, SendPriority priority)
        {
            if (_disposed || !_connected)
            {
                return false;
            }

            if (_serial.SendLine(json, priority))
            {
                _lastSend = DateTime.UtcNow;
                return true;
            }

            return false;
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

                PumpArt(now);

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
            _core.ProcessesUpdated -= Core_ProcessesUpdated;

            _serial.ConnectionChanged -= Serial_ConnectionChanged;
            _serial.LineReceived -= Serial_LineReceived;

            _cts.Dispose();
        }
    }
}
```


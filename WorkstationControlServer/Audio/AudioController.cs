using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WorkstationControlServer.Audio
{
    public delegate void AudioStateChangedHandler(float volume, bool isMuted);
    public delegate void MicStateChangedHandler(bool isMuted);

    // Клас для зберігання інформації про аудіосесію (одна програма, може мати кілька сесій)
    public class AudioSessionInfo
    {
        public string ProcessName;
        public float Volume;
        public bool IsMuted;
    }

    public class AudioController : IDisposable
    {
        public event AudioStateChangedHandler AudioStateChanged;
        public event MicStateChangedHandler MicStateChanged;

        [ComImport]
        [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumeratorComObject { }

        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            int NotImpl1();
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppDevice);
            int NotImpl2();
            int RegisterEndpointNotificationCallback(IMMNotificationClient pClient);
            int UnregisterEndpointNotificationCallback(IMMNotificationClient pClient);
        }

        [Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMNotificationClient
        {
            int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, int dwNewState);
            int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);
            int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);
            int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string pwstrDefaultDeviceId);
            int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, IntPtr pkey);
        }

        [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, out IntPtr ppInterface);
        }

        [Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolume
        {
            int RegisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify);
            int UnregisterControlChangeNotify(IAudioEndpointVolumeCallback pNotify);
            int GetChannelCount(out uint pnChannelCount);
            int SetMasterVolumeLevel(float fLevelDB, IntPtr pguidEventContext);
            int SetMasterVolumeLevelScalar(float fLevel, IntPtr pguidEventContext);
            int GetMasterVolumeLevel(out float pfLevelDB);
            int GetMasterVolumeLevelScalar(out float pfLevel);
            int SetChannelVolumeLevel(uint nChannel, float fLevelDB, IntPtr pguidEventContext);
            int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, IntPtr pguidEventContext);
            int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
            int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
            int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, IntPtr pguidEventContext);
            int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
        }

        [Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioEndpointVolumeCallback
        {
            void OnNotify(IntPtr pNotify);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AUDIO_VOLUME_NOTIFICATION_DATA
        {
            public Guid guidEventContext;
            public int bMuted;
            public float fMasterVolume;
            public uint nChannels;
            public float afChannelVolumes;
        }

        [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionManager2
        {
            int NotImpl1();
            int NotImpl2();
            int GetSessionEnumerator(out IAudioSessionEnumerator SessionEnum);
        }

        [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionEnumerator
        {
            int GetCount(out int SessionCount);
            int GetSession(int SessionCount, out IAudioSessionControl Session);
        }

        [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl
        {
            int NotImpl1(); int NotImpl2(); int NotImpl3(); int NotImpl4();
            int NotImpl5(); int NotImpl6(); int NotImpl7(); int NotImpl8(); int NotImpl9();
        }

        [Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioSessionControl2
        {
            int NotImpl1(); int NotImpl2(); int NotImpl3(); int NotImpl4(); int NotImpl5();
            int NotImpl6(); int NotImpl7(); int NotImpl8(); int NotImpl9();
            int GetSessionIdentifier(out IntPtr retVal);
            int GetSessionInstanceIdentifier(out IntPtr retVal);
            int GetProcessId(out uint retVal);
            int IsSystemSoundsSession();
            int SetDuckingPreference(bool optOut);
        }

        [Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ISimpleAudioVolume
        {
            int SetMasterVolume(float fLevel, IntPtr EventContext);
            int GetMasterVolume(out float pfLevel);
            int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, IntPtr EventContext);
            int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
        }

        private class AudioVolumeCallback : IAudioEndpointVolumeCallback
        {
            private AudioController _parent;
            private bool _isMic;

            public AudioVolumeCallback(AudioController parent, bool isMic)
            {
                _parent = parent;
                _isMic = isMic;
            }

            public void OnNotify(IntPtr pNotify)
            {
                if (pNotify != IntPtr.Zero)
                {
                    AUDIO_VOLUME_NOTIFICATION_DATA data = (AUDIO_VOLUME_NOTIFICATION_DATA)Marshal.PtrToStructure(pNotify, typeof(AUDIO_VOLUME_NOTIFICATION_DATA));
                    if (_isMic)
                    {
                        _parent.RaiseMicStateChanged(data.bMuted != 0);
                    }
                    else
                    {
                        _parent.RaiseAudioStateChanged(data.fMasterVolume * 100f, data.bMuted != 0);
                    }
                }
            }
        }

        // Сповіщення Windows про зміну пристрою за замовчуванням (навушники, HDMI).
        // Приходить на COM-потоці, тому лише виставляє прапорець: об'єкти перестворюються на UI-потоці.
        private class AudioDeviceCallback : IMMNotificationClient
        {
            private readonly AudioController _parent;

            public AudioDeviceCallback(AudioController parent)
            {
                _parent = parent;
            }

            public int OnDeviceStateChanged(string pwstrDeviceId, int dwNewState) { return 0; }

            public int OnDeviceAdded(string pwstrDeviceId) { return 0; }

            public int OnDeviceRemoved(string pwstrDeviceId) { return 0; }

            public int OnDefaultDeviceChanged(int flow, int role, string pwstrDefaultDeviceId)
            {
                // COM-потік лише виставляє прапорець атомарно: об'єкти
                // перестворюються на потоці, який викликав EnsureDevices.
                Interlocked.Exchange(ref _parent._devicesChanged, 1);
                return 0;
            }

            public int OnPropertyValueChanged(string pwstrDeviceId, IntPtr pkey) { return 0; }
        }

        private IMMDeviceEnumerator _enumerator;
        private AudioDeviceCallback _enumeratorCallback;

        // int + Interlocked замість bool: прапорець пишеться з COM-потоку
        // та читається/скидається на UI-потоці.
        private int _devicesChanged = 1;

        // Кеш pid -> ім'я процесу, спільний для всіх проходів ForEachSession.
        private readonly Dictionary<uint, string> _pidNames = new Dictionary<uint, string>();

        private IMMDevice _renderDevice;
        private IAudioEndpointVolume _renderVolumeObject;
        private AudioVolumeCallback _renderCallback;
        private IAudioSessionManager2 _sessionManager;

        private IMMDevice _captureDevice;
        private IAudioEndpointVolume _captureVolumeObject;
        private AudioVolumeCallback _captureCallback;

        public AudioController()
        {
            EnsureDevices();
        }

        // Перестворює об'єкти, якщо змінився пристрій за замовчуванням або це перший виклик
        private void EnsureDevices()
        {
            if (_enumerator == null)
            {
                try
                {
                    Type enumType = Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"));
                    _enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(enumType);
                    _enumeratorCallback = new AudioDeviceCallback(this);
                    _enumerator.RegisterEndpointNotificationCallback(_enumeratorCallback);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Помилка доступу до аудіо: " + ex.Message);
                    return;
                }
            }

            // Атомарне читання зі скиданням: якщо пристрій не змінювався,
            // виходимо, не чіпаючи COM-об'єкти.
            if (Interlocked.Exchange(ref _devicesChanged, 0) == 0)
            {
                return;
            }

            ReleaseRenderObjects();
            ReleaseCaptureObjects();

            _renderDevice = GetDefaultDevice(0);
            if (_renderDevice != null)
            {
                _renderVolumeObject = ActivateVolume(_renderDevice);
                if (_renderVolumeObject != null)
                {
                    _renderCallback = new AudioVolumeCallback(this, false);
                    _renderVolumeObject.RegisterControlChangeNotify(_renderCallback);
                }

                _sessionManager = ActivateSessionManager(_renderDevice);
            }

            _captureDevice = GetDefaultDevice(1);
            if (_captureDevice != null)
            {
                _captureVolumeObject = ActivateVolume(_captureDevice);
                if (_captureVolumeObject != null)
                {
                    _captureCallback = new AudioVolumeCallback(this, true);
                    _captureVolumeObject.RegisterControlChangeNotify(_captureCallback);
                }
            }
        }

        private IMMDevice GetDefaultDevice(int dataFlow)
        {
            try
            {
                if (_enumerator == null)
                {
                    return null;
                }

                IMMDevice device;
                if (_enumerator.GetDefaultAudioEndpoint(dataFlow, 1, out device) == 0)
                {
                    return device;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Помилка доступу до аудіо: " + ex.Message);
            }

            return null;
        }

        private static IAudioEndpointVolume ActivateVolume(IMMDevice device)
        {
            try
            {
                Guid iidVolume = typeof(IAudioEndpointVolume).GUID;
                IntPtr ptrVolume = IntPtr.Zero;
                if (device.Activate(ref iidVolume, 23, IntPtr.Zero, out ptrVolume) != 0 || ptrVolume == IntPtr.Zero)
                {
                    return null;
                }

                try
                {
                    return (IAudioEndpointVolume)Marshal.GetObjectForIUnknown(ptrVolume);
                }
                finally
                {
                    Marshal.Release(ptrVolume);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Помилка доступу до аудіо: " + ex.Message);
                return null;
            }
        }

        private static IAudioSessionManager2 ActivateSessionManager(IMMDevice device)
        {
            try
            {
                Guid iidManager = typeof(IAudioSessionManager2).GUID;
                IntPtr ptrManager = IntPtr.Zero;
                if (device.Activate(ref iidManager, 23, IntPtr.Zero, out ptrManager) != 0 || ptrManager == IntPtr.Zero)
                {
                    return null;
                }

                try
                {
                    return (IAudioSessionManager2)Marshal.GetObjectForIUnknown(ptrManager);
                }
                finally
                {
                    Marshal.Release(ptrManager);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Помилка доступу до аудіо: " + ex.Message);
                return null;
            }
        }

        private static void ReleaseCom(object comObject)
        {
            if (comObject != null)
            {
                Marshal.ReleaseComObject(comObject);
            }
        }

        private void ReleaseRenderObjects()
        {
            if (_renderVolumeObject != null)
            {
                if (_renderCallback != null)
                {
                    try { _renderVolumeObject.UnregisterControlChangeNotify(_renderCallback); }
                    catch { /* пристрій уже зник */ }
                }
                ReleaseCom(_renderVolumeObject);
            }
            ReleaseCom(_sessionManager);
            ReleaseCom(_renderDevice);

            _renderVolumeObject = null;
            _renderCallback = null;
            _sessionManager = null;
            _renderDevice = null;
        }

        private void ReleaseCaptureObjects()
        {
            if (_captureVolumeObject != null)
            {
                if (_captureCallback != null)
                {
                    try { _captureVolumeObject.UnregisterControlChangeNotify(_captureCallback); }
                    catch { /* пристрій уже зник */ }
                }
                ReleaseCom(_captureVolumeObject);
            }
            ReleaseCom(_captureDevice);

            _captureVolumeObject = null;
            _captureCallback = null;
            _captureDevice = null;
        }

        internal void RaiseAudioStateChanged(float volume, bool isMuted)
        {
            if (AudioStateChanged != null) AudioStateChanged(volume, isMuted);
        }

        internal void RaiseMicStateChanged(bool isMuted)
        {
            if (MicStateChanged != null) MicStateChanged(isMuted);
        }

        // --- Загальна гучність та мікрофон ---

        public void SetMasterVolume(float levelPercent)
        {
            if (levelPercent < 0f) levelPercent = 0f;
            if (levelPercent > 100f) levelPercent = 100f;
            try
            {
                EnsureDevices();
                if (_renderVolumeObject != null)
                {
                    _renderVolumeObject.SetMasterVolumeLevelScalar(levelPercent / 100f, IntPtr.Zero);
                }
            }
            catch (Exception ex) { Console.WriteLine(ex.Message); }
        }

        public float GetMasterVolume()
        {
            try
            {
                EnsureDevices();
                if (_renderVolumeObject != null)
                {
                    float scalar;
                    if (_renderVolumeObject.GetMasterVolumeLevelScalar(out scalar) == 0)
                    {
                        return scalar * 100f;
                    }
                }
            }
            catch (Exception ex) { Console.WriteLine(ex.Message); }
            return 0f;
        }

        public void SetMute(bool mute)
        {
            try
            {
                EnsureDevices();
                if (_renderVolumeObject != null) _renderVolumeObject.SetMute(mute, IntPtr.Zero);
            }
            catch (Exception ex) { Console.WriteLine(ex.Message); }
        }

        public bool GetMute()
        {
            try
            {
                EnsureDevices();
                if (_renderVolumeObject != null)
                {
                    bool isMuted;
                    if (_renderVolumeObject.GetMute(out isMuted) == 0)
                    {
                        return isMuted;
                    }
                }
            }
            catch (Exception ex) { Console.WriteLine(ex.Message); }
            return false;
        }

        public void SetMicMute(bool mute)
        {
            try
            {
                EnsureDevices();
                if (_captureVolumeObject != null)
                {
                    _captureVolumeObject.SetMute(mute, IntPtr.Zero);
                }
            }
            catch (Exception ex) { Console.WriteLine(ex.Message); }
        }

        public bool GetMicMute()
        {
            try
            {
                EnsureDevices();
                if (_captureVolumeObject != null)
                {
                    bool isMuted;
                    if (_captureVolumeObject.GetMute(out isMuted) == 0)
                    {
                        return isMuted;
                    }
                }
            }
            catch (Exception ex) { Console.WriteLine(ex.Message); }
            return false;
        }

        // --- Керування звуком окремих програм ---

        // Отримання списку активних програм, що видають звук (сесії одного процесу згруповані)
        public List<AudioSessionInfo> GetAppSessions()
        {
            List<AudioSessionInfo> list = new List<AudioSessionInfo>();

            ForEachSession((processName, volumeControl) =>
            {
                float vol;
                bool isMuted;
                if (volumeControl.GetMasterVolume(out vol) != 0 || volumeControl.GetMute(out isMuted) != 0)
                {
                    return;
                }

                foreach (AudioSessionInfo session in list)
                {
                    if (string.Equals(session.ProcessName, processName, StringComparison.OrdinalIgnoreCase))
                    {
                        // Кілька сесій (вкладки Chrome) показуємо як одну програму:
                        // беремо максимум, mute — лише якщо заглушені всі
                        session.Volume = Math.Max(session.Volume, vol * 100f);
                        session.IsMuted = session.IsMuted && isMuted;
                        return;
                    }
                }

                AudioSessionInfo info = new AudioSessionInfo();
                info.ProcessName = processName;
                info.Volume = vol * 100f;
                info.IsMuted = isMuted;
                list.Add(info);
            });

            return list;
        }

        public void SetApplicationVolume(string processName, float levelPercent)
        {
            if (levelPercent < 0f) levelPercent = 0f;
            if (levelPercent > 100f) levelPercent = 100f;

            ForEachSession((name, volumeControl) =>
            {
                if (string.Equals(name, processName, StringComparison.OrdinalIgnoreCase))
                {
                    volumeControl.SetMasterVolume(levelPercent / 100f, IntPtr.Zero);
                }
            });
        }

        public void SetApplicationMute(string processName, bool mute)
        {
            ForEachSession((name, volumeControl) =>
            {
                if (string.Equals(name, processName, StringComparison.OrdinalIgnoreCase))
                {
                    volumeControl.SetMute(mute, IntPtr.Zero);
                }
            });
        }

        private void ForEachSession(Action<string, ISimpleAudioVolume> action)
        {
            EnsureDevices();

            if (_sessionManager == null)
            {
                return;
            }

            // Кеш pid -> ім'я процесу живе між проходами: повзунок гучності
            // робить прохід на кожен тік, а браузери тримають десятки сесій
            // одного PID. Застарілі PID прибираємо після проходу.
            HashSet<uint> seenPids = new HashSet<uint>();

            IAudioSessionEnumerator sessionEnumerator = null;
            try
            {
                if (_sessionManager.GetSessionEnumerator(out sessionEnumerator) != 0 || sessionEnumerator == null)
                {
                    return;
                }

                int count;
                if (sessionEnumerator.GetCount(out count) != 0)
                {
                    return;
                }

                for (int i = 0; i < count; i++)
                {
                    IAudioSessionControl control = null;
                    try
                    {
                        if (sessionEnumerator.GetSession(i, out control) != 0 || control == null)
                        {
                            continue;
                        }

                        IAudioSessionControl2 control2 = control as IAudioSessionControl2;
                        if (control2 == null)
                        {
                            continue;
                        }

                        uint pid;
                        if (control2.GetProcessId(out pid) != 0 || pid == 0)
                        {
                            continue;
                        }

                        seenPids.Add(pid);

                        if (!TryGetCachedProcessName(pid, out string processName))
                        {
                            continue;
                        }

                        ISimpleAudioVolume volumeControl = control2 as ISimpleAudioVolume;
                        if (volumeControl != null)
                        {
                            action(processName, volumeControl);
                        }
                    }
                    catch
                    {
                        // Сесія могла завершитись під час переліку
                    }
                    finally
                    {
                        ReleaseCom(control);
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Помилка роботи з аудіосесіями: " + ex.Message);
            }
            finally
            {
                PruneProcessNameCache(seenPids);
                ReleaseCom(sessionEnumerator);
            }
        }

        // Ім'я процесу беремо з кеша; відсутній PID резолвимо один раз.
        // false означає, що процес уже завершився (ім'я невідоме).
        private bool TryGetCachedProcessName(uint pid, out string processName)
        {
            lock (_pidNames)
            {
                if (_pidNames.TryGetValue(pid, out processName))
                {
                    return processName != null;
                }
            }

            processName = GetProcessName((int)pid);

            lock (_pidNames)
            {
                _pidNames[pid] = processName;
            }

            return processName != null;
        }

        // Прибирає PID, яких не було в останньому проході: інакше кеш
        // накопичує імена завершених процесів і не звільняється ніколи.
        private void PruneProcessNameCache(HashSet<uint> seenPids)
        {
            lock (_pidNames)
            {
                List<uint> stale = null;
                foreach (uint pid in _pidNames.Keys)
                {
                    if (!seenPids.Contains(pid))
                    {
                        if (stale == null)
                        {
                            stale = new List<uint>();
                        }

                        stale.Add(pid);
                    }
                }

                if (stale != null)
                {
                    foreach (uint pid in stale)
                    {
                        _pidNames.Remove(pid);
                    }
                }
            }
        }

        private static string GetProcessName(int pid)
        {
            try
            {
                using (Process process = Process.GetProcessById(pid))
                {
                    return process.ProcessName;
                }
            }
            catch
            {
                return null;
            }
        }

        public void Dispose()
        {
            ReleaseRenderObjects();
            ReleaseCaptureObjects();

            if (_enumerator != null)
            {
                if (_enumeratorCallback != null)
                {
                    try { _enumerator.UnregisterEndpointNotificationCallback(_enumeratorCallback); }
                    catch { /* enumerator уже зник */ }
                }

                ReleaseCom(_enumerator);
                _enumerator = null;
                _enumeratorCallback = null;
            }
        }
    }
}

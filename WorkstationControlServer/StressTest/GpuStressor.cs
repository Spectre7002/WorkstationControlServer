using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;

namespace WorkstationControlServer.StressTest
{
    /// <summary>Режим, у якому зараз працює GPU-навантаження.</summary>
    public enum GpuBackend
    {
        None = 0,
        Direct3D11 = 1,
        CpuFallback = 2,
        FurMark2 = 3
    }

    /// <summary>Цільові підсистеми відеокарти для стрес-тесту.</summary>
    [Flags]
    public enum GpuWorkloadMode
    {
        None = 0,
        Core = 1,
        Vram = 2,
        Both = Core | Vram
    }

    /// <summary>
    /// Керує портативним FurMark 2 (furmark.exe) через CLI для 3D-прогріву відеокарти (Vulkan / OpenGL).
    /// Підтримує як локальну папку FurMark2, так і вбудований у єдиний .exe архів ресурсів.
    /// </summary>
    public sealed class GpuStressor : IDisposable
    {
        private const int StopJoinTimeoutMs = 4000;
        private const string EmbeddedFurMarkResourceName = "WorkstationControlServer.FurMark2.zip";

        private static readonly object _extractSync = new object();

        private readonly object _sync = new object();
        private readonly object _stopSync = new object();
        private readonly bool _allowNativeGpu;
        private readonly int? _fallbackThreads;

        private GpuSession? _session;
        private string? _customFurMarkPath;
        private string? _lastError;
        private volatile bool _running;
        private volatile int _workloadMode = (int)GpuWorkloadMode.Core;
        private volatile int _vramErrorCount;
        private long _allocatedVramBytes;
        private string _adapterName = string.Empty;
        private ulong _detectedVramBytes;
        private bool _disposed;

        public GpuStressor(bool allowNativeGpu = true, int? fallbackThreads = null, string? furMarkPath = null)
        {
            _allowNativeGpu = allowNativeGpu;
            _fallbackThreads = fallbackThreads;
            _customFurMarkPath = furMarkPath;

            DetectPrimaryAdapter(out _adapterName, out _detectedVramBytes);
            AppDomain.CurrentDomain.ProcessExit += OnHostProcessExit;
        }

        /// <summary>Шлях до furmark.exe (з папки поруч або розпакованого з ресурсів .exe).</summary>
        public string? FurMarkExecutablePath
        {
            get
            {
                lock (_sync)
                {
                    return _customFurMarkPath ?? FindFurMarkExecutable();
                }
            }
            set
            {
                lock (_sync)
                {
                    _customFurMarkPath = value;
                }
            }
        }

        /// <summary>Чи триває навантаження відеокарти зараз.</summary>
        public bool IsGpuRunning => _running;

        /// <summary>Поточний бекенд виконання.</summary>
        public GpuBackend Backend
        {
            get
            {
                lock (_sync)
                {
                    return _session?.Backend ?? GpuBackend.None;
                }
            }
        }

        /// <summary>Режим навантаження відеокарти (3D-ядро GPU).</summary>
        public GpuWorkloadMode WorkloadMode
        {
            get => (GpuWorkloadMode)_workloadMode;
            set => Interlocked.Exchange(ref _workloadMode, (int)GpuWorkloadMode.Core);
        }

        /// <summary>Орієнтовний обсяг VRAM, задіяний у тесті (у байтах).</summary>
        public long AllocatedVramBytes => Interlocked.Read(ref _allocatedVramBytes);

        /// <summary>Кількість помилок VRAM.</summary>
        public int VramErrorCount => _vramErrorCount;

        /// <summary>Назва активного DXGI-адаптера.</summary>
        public string AdapterName
        {
            get
            {
                lock (_sync)
                {
                    return _adapterName;
                }
            }
        }

        /// <summary>Чи працює тест у режимі CPU-fallback.</summary>
        public bool IsFallback
        {
            get
            {
                lock (_sync)
                {
                    return _session?.Backend == GpuBackend.CpuFallback;
                }
            }
        }

        /// <summary>Помилка запуску FurMark 2, якщо він не знайдений.</summary>
        public string? LastError
        {
            get
            {
                lock (_sync)
                {
                    return _lastError;
                }
            }
        }

        public void StartGpu()
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_session != null) return;

                _workloadMode = (int)GpuWorkloadMode.Core;

                GpuSession session = new GpuSession(GpuWorkloadMode.Core);
                _session = session;
                _lastError = null;
                _vramErrorCount = 0;
                Interlocked.Exchange(ref _allocatedVramBytes, 0);
                _running = true;

                if (!_allowNativeGpu)
                {
                    StartCpuFallbackSession(session);
                    return;
                }

                string? exePath;
                try
                {
                    exePath = _customFurMarkPath ?? FindFurMarkExecutable();
                }
                catch (Exception ex)
                {
                    _running = false;
                    _session = null;
                    _lastError = "Помилка розпакування FurMark 2: " + ex.Message;
                    return;
                }

                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                {
                    _running = false;
                    _session = null;
                    _lastError = "Не знайдено furmark.exe ні поруч із програмою, ні у вбудованих ресурсах.";
                    return;
                }

                try
                {
                    string furMarkDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;

                    session.ExecutablePath = exePath;
                    session.WorkingDirectory = furMarkDir;
                    session.PrimaryArguments = "--demo furmark-vk --width 1920 --height 1080";
                    session.FallbackArguments = "--demo furmark-gl --width 1920 --height 1080";

                    Process? process = LaunchFurMarkProcess(exePath, furMarkDir, session.PrimaryArguments);
                    if (process == null)
                    {
                        _running = false;
                        _session = null;
                        _lastError = "Не вдалося запустити процес furmark.exe.";
                        return;
                    }

                    session.Process = process;
                    session.Backend = GpuBackend.FurMark2;

                    Thread watcher = new Thread(() => WatchFurMarkProcess(session, process))
                    {
                        IsBackground = true,
                        Name = "FurMark2-Watcher"
                    };
                    session.Watcher = watcher;
                    watcher.Start();
                }
                catch (Exception ex)
                {
                    _running = false;
                    _session = null;
                    _lastError = "Помилка запуску FurMark 2: " + ex.Message;
                }
            }
        }

        public void StopGpu()
        {
            lock (_stopSync)
            {
                StopGpuCore();
            }
        }

        private static Process? LaunchFurMarkProcess(string exePath, string workingDirectory, string arguments)
        {
            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false
            };

            return Process.Start(psi);
        }

        private void StopGpuCore()
        {
            GpuSession? session;
            lock (_sync)
            {
                session = _session;
                if (session == null) return;

                _running = false;
                _session = null;
            }

            session.Stop.Set();

            Process? proc;
            lock (_sync)
            {
                proc = session.Process;
                session.Process = null;
            }

            if (proc != null)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        try
                        {
                            proc.Kill(entireProcessTree: true);
                        }
                        catch
                        {
                            proc.Kill();
                        }

                        proc.WaitForExit(StopJoinTimeoutMs);
                    }
                }
                catch
                {
                }
                finally
                {
                    proc.Dispose();
                }
            }

            Thread? watcher = session.Watcher;
            if (watcher != null && watcher != Thread.CurrentThread)
            {
                watcher.Join(StopJoinTimeoutMs);
            }

            Interlocked.Exchange(ref _allocatedVramBytes, 0);
            session.Stop.Dispose();
        }

        private void WatchFurMarkProcess(GpuSession session, Process initialProcess)
        {
            Process currentProcess = initialProcess;
            int attempt = 0;

            try
            {
                while (!session.Stop.IsSet)
                {
                    Stopwatch uptime = Stopwatch.StartNew();
                    currentProcess.WaitForExit();
                    uptime.Stop();

                    currentProcess.Dispose();

                    if (session.Stop.IsSet)
                    {
                        return;
                    }

                    if (attempt == 0 && uptime.Elapsed.TotalSeconds < 4.0 && !string.IsNullOrEmpty(session.ExecutablePath))
                    {
                        attempt++;
                        Process? fallbackProc = null;
                        try
                        {
                            fallbackProc = LaunchFurMarkProcess(
                                session.ExecutablePath,
                                session.WorkingDirectory,
                                session.FallbackArguments);
                        }
                        catch
                        {
                        }

                        if (fallbackProc != null)
                        {
                            bool attached = false;
                            lock (_sync)
                            {
                                if (ReferenceEquals(_session, session) && !session.Stop.IsSet)
                                {
                                    session.Process = fallbackProc;
                                    attached = true;
                                }
                            }

                            if (attached)
                            {
                                currentProcess = fallbackProc;
                                continue;
                            }

                            try
                            {
                                if (!fallbackProc.HasExited)
                                {
                                    fallbackProc.Kill(entireProcessTree: true);
                                }
                            }
                            catch
                            {
                            }
                            finally
                            {
                                fallbackProc.Dispose();
                            }
                            return;
                        }
                    }

                    lock (_sync)
                    {
                        if (ReferenceEquals(_session, session))
                        {
                            session.Process = null;
                            _session = null;
                            _running = false;
                        }
                    }

                    Interlocked.Exchange(ref _allocatedVramBytes, 0);
                    try
                    {
                        session.Stop.Dispose();
                    }
                    catch
                    {
                    }
                    return;
                }
            }
            catch
            {
                if (!session.Stop.IsSet)
                {
                    lock (_sync)
                    {
                        if (ReferenceEquals(_session, session))
                        {
                            session.Process = null;
                            _session = null;
                            _running = false;
                        }
                    }
                    Interlocked.Exchange(ref _allocatedVramBytes, 0);
                }
            }
        }

        private void StartCpuFallbackSession(GpuSession session)
        {
            session.Backend = GpuBackend.CpuFallback;
            Thread fallbackThread = new Thread(() =>
            {
                using CpuStressor fallback = new CpuStressor(_fallbackThreads);
                fallback.StartCpu();
                try
                {
                    session.Stop.Wait();
                }
                finally
                {
                    fallback.StopCpu();
                }
            })
            {
                IsBackground = true,
                Name = "GpuStressor-CpuFallback"
            };

            session.Watcher = fallbackThread;
            fallbackThread.Start();
        }

        private static string? FindFurMarkExecutable()
        {
            string? dir = AppContext.BaseDirectory;
            for (int depth = 0; depth < 6 && !string.IsNullOrEmpty(dir); depth++)
            {
                if (Directory.GetParent(dir) == null)
                {
                    break;
                }

                string directExe = Path.Combine(dir, "furmark.exe");
                if (File.Exists(directExe))
                {
                    return Path.GetFullPath(directExe);
                }

                try
                {
                    foreach (string subDir in Directory.EnumerateDirectories(dir, "FurMark*", SearchOption.TopDirectoryOnly))
                    {
                        string? foundInSub = SearchExeRecursive(subDir, "furmark.exe");
                        if (foundInSub != null)
                        {
                            return foundInSub;
                        }
                    }
                }
                catch
                {
                }

                dir = Directory.GetParent(dir)?.FullName;
            }

            return EnsureEmbeddedFurMarkExtracted();
        }

        private static string? EnsureEmbeddedFurMarkExtracted()
        {
            Assembly assembly = typeof(GpuStressor).Assembly;
            using Stream? resourceStream = assembly.GetManifestResourceStream(EmbeddedFurMarkResourceName);
            if (resourceStream == null)
            {
                return null;
            }

            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                localAppData = Path.GetTempPath();
            }

            string targetDir = Path.Combine(localAppData, "WorkstationControlServer", "FurMark2");
            string targetExe = Path.Combine(targetDir, "furmark.exe");
            string stampFile = Path.Combine(targetDir, ".bundle_stamp");
            string expectedStamp = resourceStream.Length.ToString(CultureInfo.InvariantCulture);

            if (File.Exists(targetExe) && File.Exists(stampFile))
            {
                try
                {
                    if (string.Equals(File.ReadAllText(stampFile).Trim(), expectedStamp, StringComparison.Ordinal))
                    {
                        return targetExe;
                    }
                }
                catch
                {
                }
            }

            lock (_extractSync)
            {
                if (File.Exists(targetExe) && File.Exists(stampFile))
                {
                    try
                    {
                        if (string.Equals(File.ReadAllText(stampFile).Trim(), expectedStamp, StringComparison.Ordinal))
                        {
                            return targetExe;
                        }
                    }
                    catch
                    {
                    }
                }

                if (Directory.Exists(targetDir))
                {
                    Directory.Delete(targetDir, recursive: true);
                }

                Directory.CreateDirectory(targetDir);
                ZipFile.ExtractToDirectory(resourceStream, targetDir, overwriteFiles: true);

                string? extractedExe = File.Exists(targetExe)
                    ? targetExe
                    : SearchExeRecursive(targetDir, "furmark.exe");

                if (extractedExe == null)
                {
                    return null;
                }

                File.WriteAllText(stampFile, expectedStamp);
                return extractedExe;
            }
        }

        private static string? SearchExeRecursive(string rootDirectory, string fileName)
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(rootDirectory, fileName, SearchOption.AllDirectories))
                {
                    return Path.GetFullPath(file);
                }
            }
            catch
            {
            }

            return null;
        }

        private static void DetectPrimaryAdapter(out string name, out ulong dedicatedVram)
        {
            name = "Hardware GPU";
            dedicatedVram = 0;
            IntPtr factory = IntPtr.Zero;

            try
            {
                Guid iidFactory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
                if (CreateDXGIFactory1(ref iidFactory1, out factory) < 0 || factory == IntPtr.Zero)
                {
                    return;
                }

                EnumAdapters1Delegate enumAdapters = GetDelegate<EnumAdapters1Delegate>(factory, 12);
                ulong maxVram = 0;

                for (uint index = 0; ; index++)
                {
                    if (enumAdapters(factory, index, out IntPtr adapter) < 0 || adapter == IntPtr.Zero)
                    {
                        break;
                    }

                    try
                    {
                        GetDesc1Delegate getDesc = GetDelegate<GetDesc1Delegate>(adapter, 10);
                        if (getDesc(adapter, out DxgiAdapterDesc1 desc) >= 0)
                        {
                            bool isSoftware = (desc.Flags & 2u) != 0;
                            if (!isSoftware && desc.DedicatedVideoMemory > maxVram)
                            {
                                maxVram = desc.DedicatedVideoMemory;
                                name = (desc.Description ?? string.Empty).Trim();
                                dedicatedVram = maxVram;
                            }
                        }
                    }
                    finally
                    {
                        ReleaseObject(adapter);
                    }
                }
            }
            catch
            {
            }
            finally
            {
                ReleaseObject(factory);
            }
        }

        private static T GetDelegate<T>(IntPtr comObject, int slot) where T : Delegate
        {
            IntPtr vtbl = Marshal.ReadIntPtr(comObject);
            IntPtr methodPtr = Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
            return Marshal.GetDelegateForFunctionPointer<T>(methodPtr);
        }

        private static void ReleaseObject(IntPtr comObject)
        {
            if (comObject == IntPtr.Zero) return;
            try
            {
                GetDelegate<ReleaseDelegate>(comObject, 2)(comObject);
            }
            catch
            {
            }
        }

        private void OnHostProcessExit(object? sender, EventArgs e)
        {
            StopGpu();
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
            }

            AppDomain.CurrentDomain.ProcessExit -= OnHostProcessExit;
            StopGpu();
        }

        private sealed class GpuSession
        {
            public GpuSession(GpuWorkloadMode mode)
            {
                Mode = mode;
            }

            public readonly ManualResetEventSlim Stop = new ManualResetEventSlim(false);
            public readonly GpuWorkloadMode Mode;
            public string ExecutablePath = string.Empty;
            public string WorkingDirectory = string.Empty;
            public string PrimaryArguments = string.Empty;
            public string FallbackArguments = string.Empty;
            public Process? Process;
            public Thread? Watcher;
            public GpuBackend Backend;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DxgiAdapterDesc1
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string Description;
            public uint VendorId;
            public uint DeviceId;
            public uint SubSysId;
            public uint Revision;
            public nuint DedicatedVideoMemory;
            public nuint DedicatedSystemMemory;
            public nuint SharedSystemMemory;
            public long AdapterLuid;
            public uint Flags;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int EnumAdapters1Delegate(IntPtr self, uint adapter, out IntPtr ppAdapter);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetDesc1Delegate(IntPtr self, out DxgiAdapterDesc1 desc);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate uint ReleaseDelegate(IntPtr self);

        [DllImport("dxgi.dll")]
        private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr factory);
    }
}
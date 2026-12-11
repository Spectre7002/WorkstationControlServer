using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace WorkstationControlServer.StressTest
{
    /// <summary>Режим, у якому зараз працює GPU-навантаження.</summary>
    public enum GpuBackend
    {
        None = 0,
        Direct3D11 = 1,
        CpuFallback = 2
    }

    /// <summary>
    /// Навантажувач відеокарти через Direct3D 11 compute-шейдер.
    /// Шейдер безперервно перераховує структурований буфер, доки не
    /// встановлено флаг зупинки. Якщо D3D11 або компілятор шейдерів
    /// недоступні (або пристрій втрачено), тест безпечно переходить
    /// на багатопотокове навантаження CPU, щоб не впасти.
    /// </summary>
    public sealed class GpuStressor : IDisposable
    {
        private const int StopJoinTimeoutMs = 5000;

        private readonly object _sync = new object();
        private readonly object _stopSync = new object();
        private readonly bool _allowNativeGpu;
        private readonly int? _fallbackThreads;

        private GpuSession? _session;
        private string? _lastError;
        private volatile bool _running;
        private bool _disposed;

        /// <param name="allowNativeGpu">
        /// Чи дозволено використовувати реальний Direct3D 11. Якщо false,
        /// одразу використовується CPU-fallback (корисно для тестів).
        /// </param>
        /// <param name="fallbackThreads">
        /// Кількість потоків CPU-fallback. За замовчуванням — усі логічні ядра.
        /// </param>
        public GpuStressor(bool allowNativeGpu = true, int? fallbackThreads = null)
        {
            _allowNativeGpu = allowNativeGpu;
            _fallbackThreads = fallbackThreads;
        }

        /// <summary>Чи триває навантаження відеокарти зараз.</summary>
        public bool IsGpuRunning
        {
            get { return _running; }
        }

        /// <summary>Поточний режим навантаження.</summary>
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

        /// <summary>
        /// Причина переходу в CPU-fallback або помилка фонового потоку.
        /// </summary>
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

        /// <summary>
        /// Запускає навантаження GPU у фоновому потоці. Повторний виклик
        /// під час роботи нічого не робить.
        /// </summary>
        public void StartGpu()
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_session != null) return;

                GpuSession session = new GpuSession(_allowNativeGpu);
                Thread worker = new Thread(() => RunWorker(session))
                {
                    IsBackground = true,
                    Name = "GpuStressor"
                };

                session.Worker = worker;
                _session = session;
                _lastError = null;
                _running = true;
                worker.Start();
            }
        }

        /// <summary>
        /// Зупиняє навантаження та дочікується звільнення GPU-ресурсів.
        /// Безпечний виклик, навіть якщо тест не запущений.
        /// </summary>
        public void StopGpu()
        {
            // Паралельні StopGpu не мають змагатися за Set/Dispose події.
            lock (_stopSync)
            {
                StopGpuCore();
            }
        }

        private void StopGpuCore()
        {
            GpuSession? session;
            lock (_sync)
            {
                session = _session;
                if (session == null) return;

                _running = false;
            }

            session.Stop.Set();

            bool workerStopped = true;
            Thread? worker = session.Worker;
            if (worker == Thread.CurrentThread)
            {
                workerStopped = false;
            }
            else if (worker != null)
            {
                workerStopped = worker.Join(StopJoinTimeoutMs);
            }

            // Ресурси GPU звільняє сам робочий потік у finally після
            // виходу з native.Run. Звільняти їх тут небезпечно: потік
            // міг ще виконувати dispatch і працював би зі звільненим
            // пристроєм. Якщо Join не дочекався — лишаємо сесію, щоб
            // повторний StopGpu дочекався, а StartGpu не створив другу.
            if (!workerStopped)
            {
                return;
            }

            lock (_sync)
            {
                if (!ReferenceEquals(_session, session))
                {
                    return;
                }

                _session = null;
            }

            session.Stop.Dispose();
        }

        private void RunWorker(GpuSession session)
        {
            NativeGpuLoad? native = null;
            try
            {
                if (session.AllowNativeGpu)
                {
                    try
                    {
                        native = NativeGpuLoad.TryCreate();
                    }
                    catch (Exception ex)
                    {
                        SetError(session, "GPU недоступний (" + ex.Message + ").");
                    }

                    if (native != null)
                    {
                        bool stillCurrent;
                        lock (_sync)
                        {
                            stillCurrent = ReferenceEquals(_session, session);
                            if (stillCurrent)
                            {
                                session.Native = native;
                                session.Backend = native.Backend;
                            }
                        }

                        if (!stillCurrent)
                        {
                            return;
                        }

                        try
                        {
                            native.Run(session.Stop);
                            return;
                        }
                        catch (Exception ex)
                        {
                            SetError(session, "GPU-навантаження перервано: " + ex.Message);
                            native.Dispose();
                            native = null;

                            lock (_sync)
                            {
                                if (ReferenceEquals(_session, session))
                                {
                                    session.Native = null;
                                    session.Backend = GpuBackend.None;
                                }
                            }
                        }
                    }
                }

                if (!session.Stop.IsSet)
                {
                    RunCpuFallback(session);
                }
            }
            catch (Exception ex)
            {
                SetError(session, ex.Message);
            }
            finally
            {
                lock (_sync)
                {
                    if (ReferenceEquals(session.Native, native))
                    {
                        session.Native = null;
                    }
                }

                native?.Dispose();
            }
        }

        private void RunCpuFallback(GpuSession session)
        {
            lock (_sync)
            {
                session.Backend = GpuBackend.CpuFallback;
            }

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
        }

        private void SetError(GpuSession session, string message)
        {
            lock (_sync)
            {
                if (ReferenceEquals(_session, session))
                {
                    _lastError = message;
                }
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
            }

            StopGpu();
        }

        private sealed class GpuSession
        {
            public GpuSession(bool allowNativeGpu)
            {
                AllowNativeGpu = allowNativeGpu;
            }

            public readonly ManualResetEventSlim Stop = new ManualResetEventSlim(false);
            public readonly bool AllowNativeGpu;
            public Thread? Worker;
            public NativeGpuLoad? Native;
            public GpuBackend Backend;
        }

        /// <summary>
        /// Мінімальна обгортка над D3D11 через сирі COM-vtable-покажчики,
        /// щоб не тягнути в проєкт сторонні DirectX-бібліотеки.
        /// </summary>
        private sealed class NativeGpuLoad : IDisposable
        {
            private const uint FeatureLevel11_0 = 0xB000;
            private const uint DriverTypeHardware = 1;
            private const uint SdkVersion = 7;
            private const int ElementCount = 256 * 1024;
            private const int ElementStride = 16;
            private const int ThreadsPerGroup = 64;
            private const int DeviceCheckInterval = 64;

            // Слоти vtable (0..2 займає IUnknown).
            private const int SlotCreateBuffer = 3;
            private const int SlotCreateUnorderedAccessView = 8;
            private const int SlotCreateComputeShader = 18;
            private const int SlotGetDeviceRemovedReason = 39;
            private const int SlotDispatch = 41;
            private const int SlotCssSetUnorderedAccessViews = 68;
            private const int SlotCssSetShader = 69;
            private const int SlotFlush = 111;

            private const uint BindUnorderedAccess = 0x80;
            private const uint ResourceMiscStructured = 0x40;
            private const uint UavDimensionBuffer = 1;

            private const string ShaderSource = @"
RWStructuredBuffer<float4> gData : register(u0);

[numthreads(64, 1, 1)]
void CSMain(uint3 tid : SV_DispatchThreadID)
{
    float4 v = gData[tid.x];
    [unroll]
    for (int i = 0; i < 32; i++)
    {
        v = sin(v * 3.14159265 + 0.5) * cos(v.wzyx * 1.61803399 + 0.25);
        v = v + sqrt(abs(v) + 1.0);
        v = frac(v);
    }
    gData[tid.x] = v;
}
";

            private readonly IntPtr _device;
            private readonly IntPtr _context;
            private readonly CreateBufferDelegate _createBuffer;
            private readonly CreateUnorderedAccessViewDelegate _createUav;
            private readonly CreateComputeShaderDelegate _createComputeShader;
            private readonly CssSetShaderDelegate _setShader;
            private readonly CssSetUnorderedAccessViewsDelegate _setUav;
            private readonly DispatchDelegate _dispatch;
            private readonly FlushDelegate _flush;
            private readonly GetDeviceRemovedReasonDelegate _getDeviceRemovedReason;

            private IntPtr _shader;
            private IntPtr _buffer;
            private IntPtr _uav;
            private bool _disposed;

            public GpuBackend Backend { get; }

            private NativeGpuLoad(IntPtr device, IntPtr context)
            {
                _device = device;
                _context = context;
                Backend = GpuBackend.Direct3D11;

                _createBuffer = GetDelegate<CreateBufferDelegate>(device, SlotCreateBuffer);
                _createUav = GetDelegate<CreateUnorderedAccessViewDelegate>(device, SlotCreateUnorderedAccessView);
                _createComputeShader = GetDelegate<CreateComputeShaderDelegate>(device, SlotCreateComputeShader);
                _getDeviceRemovedReason = GetDelegate<GetDeviceRemovedReasonDelegate>(device, SlotGetDeviceRemovedReason);
                _dispatch = GetDelegate<DispatchDelegate>(context, SlotDispatch);
                _setUav = GetDelegate<CssSetUnorderedAccessViewsDelegate>(context, SlotCssSetUnorderedAccessViews);
                _setShader = GetDelegate<CssSetShaderDelegate>(context, SlotCssSetShader);
                _flush = GetDelegate<FlushDelegate>(context, SlotFlush);
            }

            public static NativeGpuLoad? TryCreate()
            {
                IntPtr device = IntPtr.Zero;
                IntPtr context = IntPtr.Zero;

                int hr = D3D11CreateDevice(
                    IntPtr.Zero,
                    (int)DriverTypeHardware,
                    IntPtr.Zero,
                    0,
                    new[] { (int)FeatureLevel11_0 },
                    1,
                    SdkVersion,
                    out device,
                    out _,
                    out context);

                if (hr < 0 || device == IntPtr.Zero || context == IntPtr.Zero)
                {
                    ReleaseObject(device);
                    ReleaseObject(context);
                    return null;
                }

                NativeGpuLoad load = new NativeGpuLoad(device, context);
                try
                {
                    load.Initialize();
                    return load;
                }
                catch
                {
                    load.Dispose();
                    throw;
                }
            }

            private void Initialize()
            {
                IntPtr code = IntPtr.Zero;
                IntPtr errors = IntPtr.Zero;
                try
                {
                    byte[] source = Encoding.ASCII.GetBytes(ShaderSource);
                    int hr = D3DCompile(
                        source,
                        (nuint)source.Length,
                        "GpuStress.hlsl",
                        IntPtr.Zero,
                        IntPtr.Zero,
                        "CSMain",
                        "cs_5_0",
                        0,
                        0,
                        out code,
                        out errors);

                    if (hr < 0 || code == IntPtr.Zero)
                    {
                        string details = ReadBlobText(errors) ?? ("HRESULT 0x" + hr.ToString("X8"));
                        throw new InvalidOperationException("Не вдалося скомпілювати compute-шейдер: " + details);
                    }

                    IntPtr codePointer = GetBlobPointer(code);
                    nuint codeSize = GetBlobSize(code);
                    hr = _createComputeShader(_device, codePointer, codeSize, IntPtr.Zero, out _shader);
                    if (hr < 0 || _shader == IntPtr.Zero)
                    {
                        throw new InvalidOperationException("Не вдалося створити compute-шейдер: 0x" + hr.ToString("X8"));
                    }

                    BufferDesc bufferDesc = new BufferDesc
                    {
                        ByteWidth = (uint)(ElementCount * ElementStride),
                        Usage = 0, // D3D11_USAGE_DEFAULT
                        BindFlags = BindUnorderedAccess,
                        CpuAccessFlags = 0,
                        MiscFlags = ResourceMiscStructured,
                        StructureByteStride = ElementStride
                    };

                    hr = _createBuffer(_device, ref bufferDesc, IntPtr.Zero, out _buffer);
                    if (hr < 0 || _buffer == IntPtr.Zero)
                    {
                        throw new InvalidOperationException("Не вдалося створити GPU-буфер: 0x" + hr.ToString("X8"));
                    }

                    UnorderedAccessViewDesc uavDesc = new UnorderedAccessViewDesc
                    {
                        Format = 0, // DXGI_FORMAT_UNKNOWN
                        ViewDimension = UavDimensionBuffer,
                        FirstElement = 0,
                        NumElements = ElementCount,
                        Flags = 0
                    };

                    hr = _createUav(_device, _buffer, ref uavDesc, out _uav);
                    if (hr < 0 || _uav == IntPtr.Zero)
                    {
                        throw new InvalidOperationException("Не вдалося створити UAV: 0x" + hr.ToString("X8"));
                    }

                    _setShader(_context, _shader, IntPtr.Zero, 0);
                    _setUav(_context, 0, 1, ref _uav, IntPtr.Zero);
                }
                finally
                {
                    ReleaseBlob(code);
                    ReleaseBlob(errors);
                }
            }

            /// <summary>
            /// Виконує dispatch-виклики, доки не спрацює флаг зупинки.
            /// Періодично перевіряє, чи не втрачено GPU-пристрій (TDR).
            /// </summary>
            public void Run(ManualResetEventSlim stopEvent)
            {
                uint groupCount = (uint)(ElementCount / ThreadsPerGroup);
                int checkCounter = 0;

                while (!stopEvent.IsSet)
                {
                    _dispatch(_context, groupCount, 1, 1);
                    _flush(_context);

                    checkCounter++;
                    if (checkCounter >= DeviceCheckInterval)
                    {
                        checkCounter = 0;
                        int reason = _getDeviceRemovedReason(_device);
                        if (reason != 0)
                        {
                            throw new InvalidOperationException("GPU-пристрій втрачено: 0x" + reason.ToString("X8"));
                        }
                    }
                }
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;

                ReleaseObject(_uav);
                ReleaseObject(_buffer);
                ReleaseObject(_shader);
                ReleaseObject(_context);
                ReleaseObject(_device);
                _uav = IntPtr.Zero;
                _buffer = IntPtr.Zero;
                _shader = IntPtr.Zero;
            }

            private static IntPtr GetVtblMethod(IntPtr comObject, int slot)
            {
                IntPtr vtbl = Marshal.ReadIntPtr(comObject);
                return Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
            }

            private static T GetDelegate<T>(IntPtr comObject, int slot) where T : Delegate
            {
                return Marshal.GetDelegateForFunctionPointer<T>(GetVtblMethod(comObject, slot));
            }

            private static void ReleaseObject(IntPtr comObject)
            {
                if (comObject == IntPtr.Zero) return;
                try
                {
                    ReleaseDelegate release = GetDelegate<ReleaseDelegate>(comObject, 2);
                    release(comObject);
                }
                catch
                {
                    // Звільнення не повинно кидати виняток.
                }
            }

            private static IntPtr GetBlobPointer(IntPtr blob)
            {
                GetBufferPointerDelegate getPointer = GetDelegate<GetBufferPointerDelegate>(blob, 3);
                return getPointer(blob);
            }

            private static nuint GetBlobSize(IntPtr blob)
            {
                GetBufferSizeDelegate getSize = GetDelegate<GetBufferSizeDelegate>(blob, 4);
                return getSize(blob);
            }

            private static string? ReadBlobText(IntPtr blob)
            {
                if (blob == IntPtr.Zero) return null;
                try
                {
                    IntPtr pointer = GetBlobPointer(blob);
                    nuint size = GetBlobSize(blob);
                    if (pointer == IntPtr.Zero || size == 0) return null;

                    int length = (int)Math.Min((ulong)size, 64UL * 1024);
                    byte[] bytes = new byte[length];
                    Marshal.Copy(pointer, bytes, 0, length);
                    return Encoding.UTF8.GetString(bytes).TrimEnd('\0').Trim();
                }
                catch
                {
                    return null;
                }
            }

            private static void ReleaseBlob(IntPtr blob)
            {
                ReleaseObject(blob);
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct BufferDesc
            {
                public uint ByteWidth;
                public uint Usage;
                public uint BindFlags;
                public uint CpuAccessFlags;
                public uint MiscFlags;
                public uint StructureByteStride;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct UnorderedAccessViewDesc
            {
                public uint Format;
                public uint ViewDimension;
                public uint FirstElement;
                public uint NumElements;
                public uint Flags;
            }

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate int CreateBufferDelegate(
                IntPtr self,
                ref BufferDesc desc,
                IntPtr initialData,
                out IntPtr buffer);

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate int CreateUnorderedAccessViewDelegate(
                IntPtr self,
                IntPtr resource,
                ref UnorderedAccessViewDesc desc,
                out IntPtr view);

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate int CreateComputeShaderDelegate(
                IntPtr self,
                IntPtr bytecode,
                nuint bytecodeLength,
                IntPtr classLinkage,
                out IntPtr shader);

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate void CssSetShaderDelegate(
                IntPtr self,
                IntPtr shader,
                IntPtr classInstances,
                uint numClassInstances);

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate void CssSetUnorderedAccessViewsDelegate(
                IntPtr self,
                uint startSlot,
                uint numUavs,
                ref IntPtr uav,
                IntPtr initialCounts);

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate void DispatchDelegate(IntPtr self, uint x, uint y, uint z);

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate void FlushDelegate(IntPtr self);

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate int GetDeviceRemovedReasonDelegate(IntPtr self);

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate uint ReleaseDelegate(IntPtr self);

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate IntPtr GetBufferPointerDelegate(IntPtr self);

            [UnmanagedFunctionPointer(CallingConvention.StdCall)]
            private delegate nuint GetBufferSizeDelegate(IntPtr self);

            [DllImport("d3d11.dll")]
            private static extern int D3D11CreateDevice(
                IntPtr adapter,
                int driverType,
                IntPtr software,
                uint flags,
                [In] int[] featureLevels,
                uint featureLevelCount,
                uint sdkVersion,
                out IntPtr device,
                out int featureLevel,
                out IntPtr immediateContext);

            [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.StdCall)]
            private static extern int D3DCompile(
                [In] byte[] source,
                nuint sourceSize,
                [MarshalAs(UnmanagedType.LPStr)] string sourceName,
                IntPtr defines,
                IntPtr include,
                [MarshalAs(UnmanagedType.LPStr)] string entryPoint,
                [MarshalAs(UnmanagedType.LPStr)] string target,
                uint flags1,
                uint flags2,
                out IntPtr code,
                out IntPtr errorMessages);
        }
    }
}

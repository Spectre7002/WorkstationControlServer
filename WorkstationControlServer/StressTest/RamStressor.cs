using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;

namespace WorkstationControlServer.StressTest
{
    /// <summary>
    /// Навантажувач оперативної пам'яті за алгоритмами TestMem5:
    /// - Виділяє фізичну пам'ять напряму через WinAPI VirtualAlloc в обхід кучі .NET GC (LOH/POH)
    ///   і миттєво повертає всі сторінки системі через VirtualFree(..., MEM_RELEASE) при зупинці.
    /// - Використовує всі потоки процесора одночасно для насичення багатоканального контролера ОЗУ.
    /// - Проганяє 6 патернів TestMem5 (0/1, шаховий 0x55/0xAA, біжучий біт, PRBS + інверсія,
    ///   блочне копіювання, страйд-конфлікт банків) із повною побітовою перевіркою зчитаних даних.
    /// </summary>
    public sealed class RamStressor : IDisposable
    {
        public const int DefaultBlockSize = 256 * 1024 * 1024;
        public const double DefaultFillRatio = 0.82;

        private const int StopJoinTimeoutMs = 8000;
        private const uint MEM_COMMIT = 0x1000;
        private const uint MEM_RESERVE = 0x2000;
        private const uint MEM_RELEASE = 0x8000;
        private const uint PAGE_READWRITE = 0x04;

        // Закріплений якір для безпечної побудови Span<ulong> поверх пам'яті VirtualAlloc без прапорця /unsafe
        private static readonly ulong[] PinnedAnchor = GC.AllocateUninitializedArray<ulong>(1, pinned: true);
        private static readonly GCHandle PinnedAnchorHandle = GCHandle.Alloc(PinnedAnchor, GCHandleType.Pinned);
        private static readonly IntPtr PinnedAnchorAddress = PinnedAnchorHandle.AddrOfPinnedObject();

        private readonly object _sync = new object();
        private readonly object _stopSync = new object();
        private readonly int _blockSize;
        private readonly double _fillRatio;
        private readonly Func<long> _availableMemory;

        private Session? _session;
        private string? _lastError;
        private volatile bool _running;
        private volatile int _errorCount;
        private volatile int _completedCycles;
        private long _allocatedBytes;
        private string _currentPatternName = "Очікування";
        private double _throughputMBps;
        private bool _disposed;

        public RamStressor(
            int blockSize = DefaultBlockSize,
            double fillRatio = DefaultFillRatio,
            Func<long>? availableMemoryProvider = null)
        {
            if (blockSize <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(blockSize), "Розмір блока має бути додатним.");
            }

            if (fillRatio <= 0 || fillRatio > 1)
            {
                throw new ArgumentOutOfRangeException(nameof(fillRatio), "Частка заповнення має бути в межах (0; 1].");
            }

            _blockSize = blockSize;
            _fillRatio = fillRatio;
            _availableMemory = availableMemoryProvider ?? GetAvailablePhysicalMemory;
        }

        public int BlockSize => _blockSize;
        public double FillRatio => _fillRatio;
        public bool IsRamRunning => _running;

        public long AllocatedBytes => Interlocked.Read(ref _allocatedBytes);

        public int AllocatedBlocks
        {
            get
            {
                lock (_sync)
                {
                    return _session?.Blocks.Count ?? 0;
                }
            }
        }

        /// <summary>Кількість виявлених бітових помилок верифікації.</summary>
        public int ErrorCount => _errorCount;

        /// <summary>Кількість повних циклів TestMem5 (усі 6 патернів).</summary>
        public int CompletedCycles => _completedCycles;

        /// <summary>Назва активного патерну тестування.</summary>
        public string CurrentPatternName
        {
            get
            {
                lock (_sync)
                {
                    return _currentPatternName;
                }
            }
        }

        /// <summary>Поточна пропускна здатність ОЗУ (МБ/с).</summary>
        public double ThroughputMBps
        {
            get
            {
                lock (_sync)
                {
                    return _throughputMBps;
                }
            }
        }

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

        public void StartRam()
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_session != null) return;

                Session session = new Session();
                Thread coordinator = new Thread(() => RunCoordinator(session))
                {
                    IsBackground = true,
                    Name = "RamStressor-TM5"
                };

                session.Coordinator = coordinator;
                _session = session;
                _lastError = null;
                _errorCount = 0;
                _completedCycles = 0;
                _throughputMBps = 0;
                Interlocked.Exchange(ref _allocatedBytes, 0);
                _currentPatternName = "Виділення пам'яті...";
                _running = true;
                coordinator.Start();
            }
        }

        public void StopRam()
        {
            lock (_stopSync)
            {
                StopRamCore();
            }
        }

        private void StopRamCore()
        {
            Session? session;
            lock (_sync)
            {
                session = _session;
                if (session == null) return;

                _running = false;
            }

            session.Stop.Set();

            bool stopped = true;
            Thread? coordinator = session.Coordinator;
            if (coordinator == Thread.CurrentThread)
            {
                stopped = false;
            }
            else if (coordinator != null)
            {
                stopped = coordinator.Join(StopJoinTimeoutMs);
            }

            if (!stopped)
            {
                return;
            }

            FreeSessionBlocks(session);

            lock (_sync)
            {
                if (!ReferenceEquals(_session, session))
                {
                    return;
                }

                _session = null;
                _currentPatternName = "Зупинено";
                _throughputMBps = 0;
            }

            Interlocked.Exchange(ref _allocatedBytes, 0);
            session.Stop.Dispose();
            TrimWorkingSet();
        }

        private void RunCoordinator(Session session)
        {
            try
            {
                long targetBytes;
                try
                {
                    targetBytes = (long)Math.Max(0.0, _availableMemory() * _fillRatio);
                }
                catch (Exception ex)
                {
                    SetError(session, ex.Message);
                    return;
                }

                while (!session.Stop.IsSet)
                {
                    long remaining = targetBytes - Interlocked.Read(ref _allocatedBytes);
                    if (remaining < 1024 * 1024) break;

                    long byteSize = Math.Min(_blockSize, remaining) & ~63L;
                    int ulongLength = (int)(byteSize / sizeof(ulong));
                    if (ulongLength < 8) break;

                    IntPtr ptr = VirtualAlloc(IntPtr.Zero, (UIntPtr)byteSize, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
                    if (ptr == IntPtr.Zero)
                    {
                        SetError(session, "Досягнуто межі доступної фізичної пам'яті.");
                        break;
                    }

                    NativeBlock block = new NativeBlock(ptr, ulongLength);
                    if (!InitializePages(block, session.Stop))
                    {
                        VirtualFree(ptr, UIntPtr.Zero, MEM_RELEASE);
                        break;
                    }

                    lock (_sync)
                    {
                        session.Blocks.Add(block);
                    }
                    Interlocked.Add(ref _allocatedBytes, byteSize);
                }

                if (session.Blocks.Count == 0)
                {
                    if (!session.Stop.IsSet)
                    {
                        SetError(session, "Не вдалося виділити пам'ять для тесту.");
                    }
                    return;
                }

                RunTestMem5Loop(session);
            }
            catch (Exception ex)
            {
                SetError(session, ex.Message);
            }
            finally
            {
                FreeSessionBlocks(session);
                Interlocked.Exchange(ref _allocatedBytes, 0);
            }
        }

        private void FreeSessionBlocks(Session session)
        {
            List<NativeBlock> toFree;
            lock (_sync)
            {
                if (session.Blocks.Count == 0) return;
                toFree = new List<NativeBlock>(session.Blocks);
                session.Blocks.Clear();
            }

            for (int i = 0; i < toFree.Count; i++)
            {
                if (toFree[i].BaseAddress != IntPtr.Zero)
                {
                    VirtualFree(toFree[i].BaseAddress, UIntPtr.Zero, MEM_RELEASE);
                }
            }
        }

        private static bool InitializePages(NativeBlock block, ManualResetEventSlim stop)
        {
            Span<ulong> span = block.AsSpan();
            ref ulong baseRef = ref MemoryMarshal.GetReference(span);
            int length = span.Length;

            // Крок 512 ulong = 4096 байт (одна фізична сторінка Windows)
            for (int i = 0; i < length; i += 512)
            {
                if ((i & 0xFFFF) == 0 && stop.IsSet)
                {
                    return false;
                }

                Unsafe.Add(ref baseRef, i) = 0;
            }

            return true;
        }

        private void RunTestMem5Loop(Session session)
        {
            int workerCount = Math.Max(1, Environment.ProcessorCount);
            NativeBlock[] blocks;
            lock (_sync)
            {
                blocks = session.Blocks.ToArray();
            }

            string[] patternNames =
            {
                "1/6: Суцільні 0 / 1 (Stuck-At)",
                "2/6: Шаховий 0x55 / 0xAA (Crosstalk)",
                "3/6: Біжучий біт (Walking 1s/0s)",
                "4/6: PRBS Xorshift64 + Інверсія",
                "5/6: Блочне копіювання (WTR/CCD)",
                "6/6: Страйд-молот банків (tFAW/tRFC)"
            };

            int patternIndex = 0;
            ulong cycleSeed = 0x9E3779B97F4A7C15UL;

            while (!session.Stop.IsSet)
            {
                UpdatePatternState(session, patternNames[patternIndex]);
                Stopwatch sw = Stopwatch.StartNew();

                int currentPattern = patternIndex;
                ulong currentSeed = cycleSeed;
                long bytesProcessedThisPass = 0;
                int errorsThisPass = 0;

                Thread[] workers = new Thread[workerCount];
                for (int w = 0; w < workerCount; w++)
                {
                    int workerId = w;
                    workers[w] = new Thread(() =>
                    {
                        ExecuteWorkerPass(
                            session.Stop,
                            blocks,
                            workerId,
                            workerCount,
                            currentPattern,
                            currentSeed,
                            ref bytesProcessedThisPass,
                            ref errorsThisPass);
                    })
                    {
                        IsBackground = true,
                        Name = "RamStressor-Worker-" + workerId
                    };
                    workers[w].Start();
                }

                for (int w = 0; w < workerCount; w++)
                {
                    workers[w].Join();
                }

                sw.Stop();
                if (errorsThisPass > 0)
                {
                    Interlocked.Add(ref _errorCount, errorsThisPass);
                }

                double seconds = Math.Max(0.001, sw.Elapsed.TotalSeconds);
                double mbps = (bytesProcessedThisPass / (1024.0 * 1024.0)) / seconds;
                lock (_sync)
                {
                    if (ReferenceEquals(_session, session))
                    {
                        _throughputMBps = mbps;
                    }
                }

                if (session.Stop.IsSet)
                {
                    break;
                }

                patternIndex++;
                if (patternIndex >= patternNames.Length)
                {
                    patternIndex = 0;
                    Interlocked.Increment(ref _completedCycles);
                    cycleSeed = (cycleSeed * 6364136223846793005UL) + 1442695040888963407UL;
                }
            }
        }

        private static void ExecuteWorkerPass(
            ManualResetEventSlim stop,
            NativeBlock[] blocks,
            int workerId,
            int workerCount,
            int patternIndex,
            ulong seed,
            ref long totalBytesProcessed,
            ref int totalErrors)
        {
            long localBytes = 0;
            int localErrors = 0;

            for (int b = 0; b < blocks.Length; b++)
            {
                if (stop.IsSet) break;

                Span<ulong> span = blocks[b].AsSpan();
                int totalUlongs = span.Length;
                int sliceUlongs = (totalUlongs / workerCount) & ~7;
                int startIdx = workerId * sliceUlongs;
                int count = (workerId == workerCount - 1)
                    ? ((totalUlongs - startIdx) & ~7)
                    : sliceUlongs;

                if (count <= 0) continue;

                switch (patternIndex)
                {
                    case 0:
                        localErrors += RunConstantVerifyPass(stop, span, startIdx, count, 0x0000000000000000UL, 0xFFFFFFFFFFFFFFFFUL, ref localBytes);
                        break;
                    case 1:
                        localErrors += RunConstantVerifyPass(stop, span, startIdx, count, 0x5555555555555555UL, 0xAAAAAAAAAAAAAAAAUL, ref localBytes);
                        break;
                    case 2:
                        localErrors += RunWalkingBitPass(stop, span, startIdx, count, seed, ref localBytes);
                        break;
                    case 3:
                        localErrors += RunPrbsInvertPass(stop, span, startIdx, count, seed ^ (ulong)(b * 1315423911L + workerId), ref localBytes);
                        break;
                    case 4:
                        localErrors += RunBlockCopyVerifyPass(stop, span, startIdx, count, seed, ref localBytes);
                        break;
                    default:
                        localErrors += RunStrideHammerPass(stop, span, startIdx, count, seed, ref localBytes);
                        break;
                }
            }

            if (localBytes > 0) Interlocked.Add(ref totalBytesProcessed, localBytes);
            if (localErrors > 0) Interlocked.Add(ref totalErrors, localErrors);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static int RunConstantVerifyPass(
            ManualResetEventSlim stop,
            Span<ulong> span,
            int start,
            int count,
            ulong patA,
            ulong patB,
            ref long bytesProcessed)
        {
            ref ulong baseRef = ref MemoryMarshal.GetReference(span);
            int errors = 0;
            int end = start + count;

            if (!StreamFillConstant(stop, ref baseRef, start, count, patA)) return 0;
            Thread.MemoryBarrier();
            bytesProcessed += (long)count * sizeof(ulong);

            for (int i = start; i < end; i++)
            {
                if (((i - start) & 0x1FFFF) == 0 && stop.IsSet) return errors;
                ref ulong cell = ref Unsafe.Add(ref baseRef, i);
                if (cell != patA) errors++;
                cell = patB;
            }
            Thread.MemoryBarrier();
            bytesProcessed += (long)count * sizeof(ulong) * 2;

            for (int i = start; i < end; i++)
            {
                if (((i - start) & 0x1FFFF) == 0 && stop.IsSet) return errors;
                if (Unsafe.Add(ref baseRef, i) != patB) errors++;
            }
            bytesProcessed += (long)count * sizeof(ulong);

            return errors;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static int RunWalkingBitPass(
            ManualResetEventSlim stop,
            Span<ulong> span,
            int start,
            int count,
            ulong seed,
            ref long bytesProcessed)
        {
            ref ulong baseRef = ref MemoryMarshal.GetReference(span);
            int errors = 0;
            int end = start + count;
            int shiftBase = (int)(seed & 63);

            for (int i = start; i < end; i++)
            {
                if (((i - start) & 0x1FFFF) == 0 && stop.IsSet) return 0;
                Unsafe.Add(ref baseRef, i) = 1UL << ((i + shiftBase) & 63);
            }
            Thread.MemoryBarrier();
            bytesProcessed += (long)count * sizeof(ulong);

            for (int i = start; i < end; i++)
            {
                if (((i - start) & 0x1FFFF) == 0 && stop.IsSet) return errors;
                ulong expected = 1UL << ((i + shiftBase) & 63);
                ref ulong cell = ref Unsafe.Add(ref baseRef, i);
                if (cell != expected) errors++;
                cell = ~expected;
            }
            Thread.MemoryBarrier();
            bytesProcessed += (long)count * sizeof(ulong) * 2;

            for (int i = start; i < end; i++)
            {
                if (((i - start) & 0x1FFFF) == 0 && stop.IsSet) return errors;
                ulong expected = ~(1UL << ((i + shiftBase) & 63));
                if (Unsafe.Add(ref baseRef, i) != expected) errors++;
            }
            bytesProcessed += (long)count * sizeof(ulong);

            return errors;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static int RunPrbsInvertPass(
            ManualResetEventSlim stop,
            Span<ulong> span,
            int start,
            int count,
            ulong seed,
            ref long bytesProcessed)
        {
            ref ulong baseRef = ref MemoryMarshal.GetReference(span);
            int errors = 0;
            int end = start + count;
            ulong state = seed == 0 ? 0x123456789ABCDEF0UL : seed;

            for (int i = start; i < end; i += 4)
            {
                if (((i - start) & 0x1FFFF) == 0 && stop.IsSet) return 0;
                ulong v0 = NextXorShift(ref state);
                ulong v1 = NextXorShift(ref state);
                ulong v2 = NextXorShift(ref state);
                ulong v3 = NextXorShift(ref state);

                if (Avx2.IsSupported)
                {
                    Unsafe.As<ulong, Vector256<ulong>>(ref Unsafe.Add(ref baseRef, i)) = Vector256.Create(v0, v1, v2, v3);
                }
                else if (Sse2.IsSupported)
                {
                    Unsafe.As<ulong, Vector128<ulong>>(ref Unsafe.Add(ref baseRef, i)) = Vector128.Create(v0, v1);
                    Unsafe.As<ulong, Vector128<ulong>>(ref Unsafe.Add(ref baseRef, i + 2)) = Vector128.Create(v2, v3);
                }
                else
                {
                    Unsafe.Add(ref baseRef, i) = v0;
                    Unsafe.Add(ref baseRef, i + 1) = v1;
                    Unsafe.Add(ref baseRef, i + 2) = v2;
                    Unsafe.Add(ref baseRef, i + 3) = v3;
                }
            }
            Thread.MemoryBarrier();
            bytesProcessed += (long)count * sizeof(ulong);

            state = seed == 0 ? 0x123456789ABCDEF0UL : seed;
            for (int i = start; i < end; i++)
            {
                if (((i - start) & 0x1FFFF) == 0 && stop.IsSet) return errors;
                ulong expected = NextXorShift(ref state);
                ref ulong cell = ref Unsafe.Add(ref baseRef, i);
                if (cell != expected) errors++;
                cell = ~expected;
            }
            Thread.MemoryBarrier();
            bytesProcessed += (long)count * sizeof(ulong) * 2;

            state = seed == 0 ? 0x123456789ABCDEF0UL : seed;
            for (int i = start; i < end; i++)
            {
                if (((i - start) & 0x1FFFF) == 0 && stop.IsSet) return errors;
                ulong expected = ~NextXorShift(ref state);
                if (Unsafe.Add(ref baseRef, i) != expected) errors++;
            }
            bytesProcessed += (long)count * sizeof(ulong);

            return errors;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static int RunBlockCopyVerifyPass(
            ManualResetEventSlim stop,
            Span<ulong> span,
            int start,
            int count,
            ulong seed,
            ref long bytesProcessed)
        {
            int half = (count / 2) & ~7;
            if (half <= 0) return 0;

            ref ulong baseRef = ref MemoryMarshal.GetReference(span);
            int errors = 0;
            ulong state = seed == 0 ? 0xCAFEBABEDEADBEEFUL : seed;

            for (int i = 0; i < half; i++)
            {
                if ((i & 0x1FFFF) == 0 && stop.IsSet) return 0;
                Unsafe.Add(ref baseRef, start + i) = NextXorShift(ref state);
            }
            Thread.MemoryBarrier();
            bytesProcessed += (long)half * sizeof(ulong);

            if (stop.IsSet) return 0;

            span.Slice(start, half).CopyTo(span.Slice(start + half, half));
            Thread.MemoryBarrier();
            bytesProcessed += (long)half * sizeof(ulong) * 2;

            for (int i = 0; i < half; i++)
            {
                if ((i & 0x1FFFF) == 0 && stop.IsSet) return errors;
                if (Unsafe.Add(ref baseRef, start + i) != Unsafe.Add(ref baseRef, start + half + i)) errors++;
            }
            bytesProcessed += (long)half * sizeof(ulong) * 2;

            return errors;
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static int RunStrideHammerPass(
            ManualResetEventSlim stop,
            Span<ulong> span,
            int start,
            int count,
            ulong seed,
            ref long bytesProcessed)
        {
            const int stride = 512;
            ref ulong baseRef = ref MemoryMarshal.GetReference(span);
            int end = start + count;
            int errors = 0;
            ulong basePat = seed ^ 0xA55AA55A5AA55AA5UL;

            for (int phase = 0; phase < stride; phase += 8)
            {
                if (stop.IsSet) return errors;

                for (int idx = start + phase; idx + 7 < end; idx += stride)
                {
                    ulong v = basePat ^ (ulong)idx;
                    Unsafe.Add(ref baseRef, idx) = v;
                    Unsafe.Add(ref baseRef, idx + 1) = ~v;
                    Unsafe.Add(ref baseRef, idx + 2) = v;
                    Unsafe.Add(ref baseRef, idx + 3) = ~v;
                    Unsafe.Add(ref baseRef, idx + 4) = v;
                    Unsafe.Add(ref baseRef, idx + 5) = ~v;
                    Unsafe.Add(ref baseRef, idx + 6) = v;
                    Unsafe.Add(ref baseRef, idx + 7) = ~v;
                    bytesProcessed += 64;
                }

                Thread.MemoryBarrier();

                for (int idx = start + phase; idx + 7 < end; idx += stride)
                {
                    ulong v = basePat ^ (ulong)idx;
                    if (Unsafe.Add(ref baseRef, idx) != v || Unsafe.Add(ref baseRef, idx + 1) != ~v ||
                        Unsafe.Add(ref baseRef, idx + 2) != v || Unsafe.Add(ref baseRef, idx + 3) != ~v ||
                        Unsafe.Add(ref baseRef, idx + 4) != v || Unsafe.Add(ref baseRef, idx + 5) != ~v ||
                        Unsafe.Add(ref baseRef, idx + 6) != v || Unsafe.Add(ref baseRef, idx + 7) != ~v)
                    {
                        errors++;
                    }
                    bytesProcessed += 64;
                }
            }

            return errors;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool StreamFillConstant(ManualResetEventSlim stop, ref ulong baseRef, int start, int count, ulong value)
        {
            int end = start + count;
            if (Avx2.IsSupported)
            {
                Vector256<ulong> vec = Vector256.Create(value);
                for (int i = start; i < end; i += 4)
                {
                    if (((i - start) & 0x3FFFF) == 0 && stop.IsSet) return false;
                    Unsafe.As<ulong, Vector256<ulong>>(ref Unsafe.Add(ref baseRef, i)) = vec;
                }
            }
            else if (Sse2.IsSupported)
            {
                Vector128<ulong> vec = Vector128.Create(value);
                for (int i = start; i < end; i += 2)
                {
                    if (((i - start) & 0x3FFFF) == 0 && stop.IsSet) return false;
                    Unsafe.As<ulong, Vector128<ulong>>(ref Unsafe.Add(ref baseRef, i)) = vec;
                }
            }
            else
            {
                for (int i = start; i < end; i++)
                {
                    if (((i - start) & 0x3FFFF) == 0 && stop.IsSet) return false;
                    Unsafe.Add(ref baseRef, i) = value;
                }
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong NextXorShift(ref ulong x)
        {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            return x;
        }

        private void UpdatePatternState(Session session, string patternName)
        {
            lock (_sync)
            {
                if (ReferenceEquals(_session, session))
                {
                    _currentPatternName = patternName;
                }
            }
        }

        private void SetError(Session session, string message)
        {
            lock (_sync)
            {
                if (ReferenceEquals(_session, session))
                {
                    _lastError = message;
                }
            }
        }

        private static long GetAvailablePhysicalMemory()
        {
            MemoryStatusEx status = new MemoryStatusEx();
            status.Length = (uint)Marshal.SizeOf<MemoryStatusEx>();
            if (GlobalMemoryStatusEx(ref status))
            {
                return (long)status.AvailPhys;
            }

            GCMemoryInfo info = GC.GetGCMemoryInfo();
            long available = info.TotalAvailableMemoryBytes - GC.GetTotalMemory(false);
            return available > 0 ? available : 0;
        }

        private static void TrimWorkingSet()
        {
            try
            {
                using Process proc = Process.GetCurrentProcess();
                SetProcessWorkingSetSize(proc.Handle, (IntPtr)(-1), (IntPtr)(-1));
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
            }

            StopRam();
        }

        private readonly struct NativeBlock
        {
            public readonly IntPtr BaseAddress;
            public readonly int UlongLength;

            public NativeBlock(IntPtr baseAddress, int ulongLength)
            {
                BaseAddress = baseAddress;
                UlongLength = ulongLength;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Span<ulong> AsSpan()
            {
                nint byteOffset = (nint)((nuint)BaseAddress - (nuint)PinnedAnchorAddress);
                return MemoryMarshal.CreateSpan(ref Unsafe.AddByteOffset(ref PinnedAnchor[0], byteOffset), UlongLength);
            }
        }

        private sealed class Session
        {
            public readonly ManualResetEventSlim Stop = new ManualResetEventSlim(false);
            public readonly List<NativeBlock> Blocks = new List<NativeBlock>();
            public Thread? Coordinator;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint Length;
            public uint MemoryLoad;
            public ulong TotalPhys;
            public ulong AvailPhys;
            public ulong TotalPageFile;
            public ulong AvailPageFile;
            public ulong TotalVirtual;
            public ulong AvailVirtual;
            public ulong AvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr VirtualAlloc(IntPtr lpAddress, UIntPtr dwSize, uint flAllocationType, uint flProtect);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool VirtualFree(IntPtr lpAddress, UIntPtr dwSize, uint flFreeType);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);
    }
}
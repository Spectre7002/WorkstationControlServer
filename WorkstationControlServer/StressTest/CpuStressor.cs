using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;

namespace WorkstationControlServer.StressTest
{
    /// <summary>Режим інструкцій стрес-тесту процесора (збережено для сумісності API).</summary>
    public enum CpuInstructionSet
    {
        None = 0,
        Auto = 1,
        Scalar = 2,
        Standard = 2,
        Sse = 3,
        Sse2 = 3,
        Avx2 = 4
    }

    /// <summary>
    /// Єдиний навантажувач процесора за методикою OCCT Small Data Set:
    /// одночасно завантажує порти FMA3 (Port 0/1), читання з L1D/L2-кеша (Port 2/3),
    /// цілочисельний 256-бітний SIMD (Port 5) та порти запису.
    /// </summary>
    public sealed class CpuStressor : IDisposable
    {
        private const int StopJoinTimeoutMs = 3000;

        private readonly object _sync = new object();
        private readonly object _stopSync = new object();
        private readonly int _threadCount;

        private CpuSession? _session;
        private string? _lastError;
        private volatile bool _running;
        private double _sink;
        private bool _disposed;

        public CpuStressor(int? threadCount = null)
        {
            int count = threadCount ?? Environment.ProcessorCount;
            if (count <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(threadCount), "Кількість потоків має бути додатною.");
            }

            _threadCount = count;
        }

        /// <summary>Чи підтримує процесор 256-бітні інструкції AVX2.</summary>
        public static bool IsAvx2Supported => Avx2.IsSupported;

        /// <summary>Чи триває стрес-тест процесора зараз.</summary>
        public bool IsCpuRunning => _running;

        /// <summary>Кількість задіяних робочих потоків.</summary>
        public int ThreadCount => _threadCount;

        /// <summary>Режим інструкцій (завжди використовується єдиний оптимальний профіль).</summary>
        public CpuInstructionSet InstructionSet
        {
            get => CpuInstructionSet.Auto;
            set { }
        }

        /// <summary>Активний профіль інструкцій під час поточного прогону.</summary>
        public CpuInstructionSet ActiveInstructionSet
        {
            get
            {
                if (!_running) return CpuInstructionSet.None;
                return Avx2.IsSupported ? CpuInstructionSet.Avx2 : CpuInstructionSet.Scalar;
            }
        }

        /// <summary>Остання помилка фонового потоку.</summary>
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

        public void StartCpu()
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_session != null) return;

                CpuSession session = new CpuSession(_threadCount);
                _session = session;
                _lastError = null;
                _running = true;

                for (int i = 0; i < _threadCount; i++)
                {
                    int workerIndex = i;
                    Thread worker = new Thread(() => RunWorker(session, workerIndex))
                    {
                        IsBackground = true,
                        Priority = ThreadPriority.Normal,
                        Name = "CpuStressor-" + workerIndex
                    };
                    session.Workers[i] = worker;
                    worker.Start();
                }
            }
        }

        public void StopCpu()
        {
            lock (_stopSync)
            {
                StopCpuCore();
            }
        }

        private void StopCpuCore()
        {
            CpuSession? session;
            lock (_sync)
            {
                session = _session;
                if (session == null) return;

                _running = false;
            }

            session.Stop.Set();

            for (int i = 0; i < session.Workers.Length; i++)
            {
                Thread? worker = session.Workers[i];
                if (worker != null && worker != Thread.CurrentThread)
                {
                    worker.Join(StopJoinTimeoutMs);
                }
            }

            lock (_sync)
            {
                if (ReferenceEquals(_session, session))
                {
                    _session = null;
                }
            }

            session.Stop.Dispose();
        }

        private void RunWorker(CpuSession session, int workerIndex)
        {
            try
            {
                double result = (Fma.IsSupported && Avx2.IsSupported)
                    ? RunAvx2SmallDataSetKernel(session.Stop, workerIndex)
                    : RunFallbackKernel(session.Stop, workerIndex);

                _sink = result;
            }
            catch (Exception ex)
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_session, session))
                    {
                        _lastError = ex.Message;
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static double RunAvx2SmallDataSetKernel(ManualResetEventSlim stop, int workerIndex)
        {
            const int floatCount = 16384;
            const int indexMask = floatCount - 64;

            float[] scratch = GC.AllocateUninitializedArray<float>(floatCount, pinned: true);
            for (int i = 0; i < floatCount; i++)
            {
                float sign = ((i ^ workerIndex) & 1) == 0 ? 1.0f : -1.0f;
                scratch[i] = sign * (1.0625f + ((i & 31) * 0.0234375f));
            }

            float w = 1.0f + (workerIndex & 15) * 0.03125f;

            Vector256<float> f0 = Vector256.Create(1.125f * w, -1.25f * w, 1.375f * w, -1.50f * w, 1.625f * w, -1.75f * w, 1.875f * w, -2.00f * w);
            Vector256<float> f1 = Vector256.Create(-1.1875f * w, 1.3125f * w, -1.4375f * w, 1.5625f * w, -1.6875f * w, 1.8125f * w, -1.9375f * w, 2.0625f * w);
            Vector256<float> f2 = Vector256.Create(1.25f * w, -1.375f * w, 1.50f * w, -1.625f * w, 1.75f * w, -1.875f * w, 2.00f * w, -1.125f * w);
            Vector256<float> f3 = Vector256.Create(-1.3125f * w, 1.4375f * w, -1.5625f * w, 1.6875f * w, -1.8125f * w, 1.9375f * w, -2.0625f * w, 1.1875f * w);
            Vector256<float> f4 = Vector256.Create(1.375f * w, -1.50f * w, 1.625f * w, -1.75f * w, 1.875f * w, -2.00f * w, 1.125f * w, -1.25f * w);
            Vector256<float> f5 = Vector256.Create(-1.4375f * w, 1.5625f * w, -1.6875f * w, 1.8125f * w, -1.9375f * w, 2.0625f * w, -1.1875f * w, 1.3125f * w);
            Vector256<float> f6 = Vector256.Create(1.50f * w, -1.625f * w, 1.75f * w, -1.875f * w, 2.00f * w, -1.125f * w, 1.25f * w, -1.375f * w);
            Vector256<float> f7 = Vector256.Create(-1.5625f * w, 1.6875f * w, -1.8125f * w, 1.9375f * w, -2.0625f * w, 1.1875f * w, -1.3125f * w, 1.4375f * w);

            Vector256<float> mulNegF = Vector256.Create(
                -0.9999001f, -0.9998999f, -0.9999003f, -0.9998997f,
                -0.9999005f, -0.9998995f, -0.9999007f, -0.9998993f);

            Vector256<int> i0 = Vector256.Create(0x55AA55AA, unchecked((int)0xAA55AA55), 0x33CC33CC, unchecked((int)0xCC33CC33), 0x0F0F0F0F, unchecked((int)0xF0F0F0F0), 0x69966996, unchecked((int)0x96699669));
            Vector256<int> i1 = Vector256.Create(unchecked((int)0xA5A5A5A5), 0x5A5A5A5A, unchecked((int)0xC3C3C3C3), 0x3C3C3C3C, unchecked((int)0x87788778), 0x78877887, unchecked((int)0xE11EE11E), 0x1EE11EE1);
            Vector256<int> i2 = Vector256.Create(0x13579BDF, unchecked((int)0xFDB97531), 0x2468ACE0, unchecked((int)0xECA86420), 0x7E5A3C18, unchecked((int)0x81A5C3E7), 0x5A3C1E0F, unchecked((int)0xA5C3E1F0));
            Vector256<int> i3 = Vector256.Create(unchecked((int)0x9E3779B9), 0x7F4A7C15, unchecked((int)0xBF58476D), 0x1CE4E5B9, unchecked((int)0x94D049BB), 0x133111EB, unchecked((int)0xD6E8FEB8), 0x6659FD93);

            Vector256<short> iMul16 = Vector256.Create(unchecked((short)0xA55B), 0x5AA5, unchecked((short)0xC33D), 0x3CC3, unchecked((short)0x9669), 0x6996, unchecked((short)0xB44B), 0x4BB4, unchecked((short)0xA55B), 0x5AA5, unchecked((short)0xC33D), 0x3CC3, unchecked((short)0x9669), 0x6996, unchecked((short)0xB44B), 0x4BB4);
            Vector256<int> iXorMask = Vector256.Create(unchecked((int)0xAAAAAAAA), 0x55555555, unchecked((int)0xAAAAAAAA), 0x55555555, unchecked((int)0xAAAAAAAA), 0x55555555, unchecked((int)0xAAAAAAAA), 0x55555555);

            Vector256<int> mantissaSignMask = Vector256.Create(unchecked((int)0x807FFFFF));
            Vector256<int> expOneBits = Vector256.Create(0x3F800000);

            ref float baseRef = ref MemoryMarshal.GetArrayDataReference(scratch);
            int idx = (workerIndex * 256) & indexMask;

            while (!stop.IsSet)
            {
                for (int outer = 0; outer < 64; outer++)
                {
                    int offA = idx & indexMask;
                    int offB = (idx + 2048) & indexMask;

                    Vector256<float> m0 = Unsafe.As<float, Vector256<float>>(ref Unsafe.Add(ref baseRef, offA));
                    Vector256<float> m1 = Unsafe.As<float, Vector256<float>>(ref Unsafe.Add(ref baseRef, offA + 8));
                    Vector256<float> m2 = Unsafe.As<float, Vector256<float>>(ref Unsafe.Add(ref baseRef, offB));
                    Vector256<float> m3 = Unsafe.As<float, Vector256<float>>(ref Unsafe.Add(ref baseRef, offB + 8));

                    f0 = Fma.MultiplyAdd(f0, mulNegF, m0);
                    f1 = Fma.MultiplyAdd(f1, mulNegF, m1);
                    i0 = Avx2.Add(Avx2.MultiplyAddAdjacent(i0.AsInt16(), iMul16), iXorMask);

                    f2 = Fma.MultiplyAdd(f2, mulNegF, m2);
                    f3 = Fma.MultiplyAdd(f3, mulNegF, m3);
                    i1 = Avx2.Xor(Avx2.MultiplyAddAdjacent(i1.AsInt16(), iMul16), i0);

                    f4 = Fma.MultiplyAdd(f4, mulNegF, m1);
                    f5 = Fma.MultiplyAdd(f5, mulNegF, m0);
                    i2 = Avx2.Shuffle(Avx2.Add(i2, i1), 0xB1);

                    f6 = Fma.MultiplyAdd(f6, mulNegF, m3);
                    f7 = Fma.MultiplyAdd(f7, mulNegF, m2);
                    i3 = Avx2.Xor(Avx2.MultiplyAddAdjacent(i3.AsInt16(), iMul16), i2);

                    f0 = Fma.MultiplyAdd(f0, mulNegF, m2);
                    f1 = Fma.MultiplyAdd(f1, mulNegF, m3);
                    i0 = Avx2.Xor(Avx2.MultiplyAddAdjacent(i0.AsInt16(), iMul16), i3);

                    f2 = Fma.MultiplyAdd(f2, mulNegF, m0);
                    f3 = Fma.MultiplyAdd(f3, mulNegF, m1);
                    i1 = Avx2.Add(Avx2.MultiplyAddAdjacent(i1.AsInt16(), iMul16), iXorMask);

                    f4 = Fma.MultiplyAdd(f4, mulNegF, m3);
                    f5 = Fma.MultiplyAdd(f5, mulNegF, m2);
                    i2 = Avx2.Shuffle(Avx2.Xor(i2, i0), 0x4E);

                    f6 = Fma.MultiplyAdd(f6, mulNegF, m1);
                    f7 = Fma.MultiplyAdd(f7, mulNegF, m0);
                    i3 = Avx2.Add(Avx2.MultiplyAddAdjacent(i3.AsInt16(), iMul16), i1);

                    Vector256<float> outA = Avx2.Or(Avx2.And(Avx2.Xor(f0.AsInt32(), i0), mantissaSignMask), expOneBits).AsSingle();
                    Vector256<float> outB = Avx2.Or(Avx2.And(Avx2.Xor(f4.AsInt32(), i1), mantissaSignMask), expOneBits).AsSingle();
                    Unsafe.As<float, Vector256<float>>(ref Unsafe.Add(ref baseRef, offA + 16)) = outA;
                    Unsafe.As<float, Vector256<float>>(ref Unsafe.Add(ref baseRef, offB + 16)) = outB;

                    idx += 32;
                }
            }

            Vector256<float> sumF = Avx.Add(Avx.Add(Avx.Add(f0, f1), Avx.Add(f2, f3)), Avx.Add(Avx.Add(f4, f5), Avx.Add(f6, f7)));
            Vector256<int> sumI = Avx2.Xor(Avx2.Xor(i0, i1), Avx2.Xor(i2, i3));
            return sumF.GetElement(0) + sumF.GetElement(1) + (sumI.GetElement(0) & 1);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static double RunFallbackKernel(ManualResetEventSlim stop, int workerIndex)
        {
            double[] l1Scratch = GC.AllocateUninitializedArray<double>(2048, pinned: true);
            for (int i = 0; i < l1Scratch.Length; i++)
            {
                l1Scratch[i] = 1.125 + ((i & 63) * 0.015625);
            }

            double w = 1.0 + (workerIndex & 15) * 0.015625;
            double x0 = 1.25 * w;
            double x1 = -1.3125 * w;
            double x2 = 1.375 * w;
            double x3 = -1.4375 * w;
            double x4 = 1.50 * w;
            double x5 = -1.5625 * w;
            double x6 = 1.625 * w;
            double x7 = -1.6875 * w;
            const double mulNeg = -0.9999999403953552;
            int idx = 0;

            while (!stop.IsSet)
            {
                for (int i = 0; i < 512; i++)
                {
                    int slot = idx & 2047;
                    double m = l1Scratch[slot];
                    x0 = x0 * mulNeg + m;
                    x1 = x1 * mulNeg - 0.375;
                    x2 = x2 * mulNeg + 0.3125;
                    x3 = x3 * mulNeg - 0.4375;
                    x4 = x4 * mulNeg + 0.50;
                    x5 = x5 * mulNeg - 0.5625;
                    x6 = x6 * mulNeg + 0.625;
                    x7 = x7 * mulNeg - 0.6875;
                    l1Scratch[slot] = x0 * 0.5;
                    idx++;
                }
            }

            return x0 + x1 + x2 + x3 + x4 + x5 + x6 + x7;
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
            }

            StopCpu();
        }

        private sealed class CpuSession
        {
            public CpuSession(int threadCount)
            {
                Workers = new Thread[threadCount];
            }

            public readonly ManualResetEventSlim Stop = new ManualResetEventSlim(false);
            public readonly Thread?[] Workers;
        }
    }
}
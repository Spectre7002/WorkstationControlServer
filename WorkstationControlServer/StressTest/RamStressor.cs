using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace WorkstationControlServer.StressTest
{
    /// <summary>
    /// Навантажувач оперативної пам'яті: у фоновому потоці поступово
    /// виділяє блоки по 256 МБ, доки не заповнить задану частку
    /// (за замовчуванням 80%) від поточної вільної фізичної пам'яті.
    /// Виділені сторінки періодично перезаписуються, щоб ОС не вивантажила
    /// їх у файл підкачки. Зупинка звільняє всі посилання і примусово
    /// викликає збирач сміття.
    /// </summary>
    public sealed class RamStressor : IDisposable
    {
        public const int DefaultBlockSize = 256 * 1024 * 1024;
        public const double DefaultFillRatio = 0.8;

        private const int PageSize = 4096;
        private const int ResidentRefreshMs = 250;
        private const int AllocationPauseMs = 10;
        private const int StopJoinTimeoutMs = 5000;

        private readonly object _sync = new object();
        private readonly object _stopSync = new object();
        private readonly int _blockSize;
        private readonly double _fillRatio;
        private readonly Func<long> _availableMemory;

        private Session? _session;
        private string? _lastError;
        private volatile bool _running;
        private bool _disposed;

        /// <param name="blockSize">Розмір одного блока пам'яті в байтах.</param>
        /// <param name="fillRatio">Частка вільної ОЗУ для заповнення, (0; 1].</param>
        /// <param name="availableMemoryProvider">
        /// Постачальник обсягу вільної пам'яті (для тестів). Якщо не заданий,
        /// використовується обсяг вільної фізичної пам'яті Windows.
        /// </param>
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

        /// <summary>Розмір одного блока виділення.</summary>
        public int BlockSize
        {
            get { return _blockSize; }
        }

        /// <summary>Частка вільної пам'яті, яку намагається зайняти тест.</summary>
        public double FillRatio
        {
            get { return _fillRatio; }
        }

        /// <summary>Чи триває навантаження пам'яті зараз.</summary>
        public bool IsRamRunning
        {
            get { return _running; }
        }

        /// <summary>Скільки байтів уже виділено поточним тестом.</summary>
        public long AllocatedBytes
        {
            get
            {
                lock (_sync)
                {
                    return _session?.AllocatedBytes ?? 0;
                }
            }
        }

        /// <summary>Кількість виділених блоків поточного тесту.</summary>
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

        /// <summary>
        /// Остання помилка фонового потоку (наприклад, нестача пам'яті).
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
        /// Запускає навантаження пам'яті у фоновому потоці. Повторний
        /// виклик під час роботи нічого не робить.
        /// </summary>
        public void StartRam()
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_session != null) return;

                Session session = new Session();
                Thread worker = new Thread(() => RunWorker(session))
                {
                    IsBackground = true,
                    Name = "RamStressor"
                };

                session.Worker = worker;
                _session = session;
                _lastError = null;
                _running = true;
                worker.Start();
            }
        }

        /// <summary>
        /// Зупиняє навантаження, звільняє блоки та примусово викликає
        /// збирач сміття. Безпечний виклик, навіть якщо тест не запущений.
        /// </summary>
        public void StopRam()
        {
            // Паралельні StopRam не мають змагатися за Set/Dispose події.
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

            if (!workerStopped)
            {
                // Потік ще працює: лишаємо сесію, щоб повторний StopRam
                // дочекався її, а StartRam не створив другу поверх першої.
                return;
            }

            lock (_sync)
            {
                if (!ReferenceEquals(_session, session))
                {
                    return;
                }

                _session = null;

                // Скидаємо посилання на великі масиви — далі їх збирає GC.
                session.Blocks.Clear();
                session.AllocatedBytes = 0;
            }

            // Подію звільняємо лише коли потік точно завершився.
            session.Stop.Dispose();

            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        }

        private void RunWorker(Session session)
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
                    long allocated;
                    lock (_sync)
                    {
                        allocated = session.AllocatedBytes;
                    }

                    long remaining = targetBytes - allocated;
                    if (remaining <= 0) break;

                    // Останній блок може бути меншим за номінальний, щоб
                    // не перевищити цільову частку вільної пам'яті.
                    int size = (int)Math.Min(_blockSize, remaining);
                    byte[]? block = null;
                    try
                    {
                        block = GC.AllocateUninitializedArray<byte>(size);
                    }
                    catch (OutOfMemoryException)
                    {
                        // Система вже не дає пам'яті: лишаємось із тим,
                        // що встигли виділити, замість падіння застосунку.
                        SetError(session, "Недостатньо вільної пам'яті для чергового блока.");
                    }

                    if (block == null) break;

                    // Одразу торкаємось сторінок, щоб ОС зафіксувала їх
                    // у фізичній пам'яті, а не лише зарезервувала адреси.
                    Touch(block, 1);

                    lock (_sync)
                    {
                        session.Blocks.Add(block);
                        session.AllocatedBytes += size;
                    }

                    // Невелика пауза: виділення лишається поступовим,
                    // а потік швидко реагує на зупинку.
                    if (session.Stop.Wait(AllocationPauseMs)) break;
                }

                KeepBlocksResident(session);
            }
            catch (Exception ex)
            {
                SetError(session, ex.Message);
            }
        }

        /// <summary>
        /// Періодично перезаписує по байту на кожній сторінці, щоб сторінки
        /// не вивантажувались у файл підкачки і лишались у робочому наборі.
        /// </summary>
        private void KeepBlocksResident(Session session)
        {
            byte value = 1;
            while (!session.Stop.IsSet)
            {
                // Копіюємо посилання під замком, а самі сторінки чіпаємо
                // вже без нього: прохід по десятках гігабайт не має
                // блокувати StopRam / AllocatedBytes.
                byte[][] blocks;
                lock (_sync)
                {
                    blocks = session.Blocks.ToArray();
                }

                for (int i = 0; i < blocks.Length; i++)
                {
                    Touch(blocks[i], value);
                }

                value++;
                if (value == 0) value = 1;

                if (session.Stop.Wait(ResidentRefreshMs)) break;
            }
        }

        private static void Touch(byte[] block, byte value)
        {
            for (int i = 0; i < block.Length; i += PageSize)
            {
                block[i] = value;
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

            // Резервний варіант, якщо WinAPI недоступний.
            GCMemoryInfo info = GC.GetGCMemoryInfo();
            long available = info.TotalAvailableMemoryBytes - GC.GetTotalMemory(false);
            return available > 0 ? available : 0;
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

        private sealed class Session
        {
            public readonly ManualResetEventSlim Stop = new ManualResetEventSlim(false);
            public readonly List<byte[]> Blocks = new List<byte[]>();
            public long AllocatedBytes;
            public Thread? Worker;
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
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);
    }
}

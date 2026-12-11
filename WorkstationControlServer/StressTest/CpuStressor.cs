using System;
using System.Collections.Generic;
using System.Threading;

namespace WorkstationControlServer.StressTest
{
    /// <summary>
    /// Ізольований навантажувач процесора: кожне логічне ядро отримує
    /// окремий потік із безперервними обчисленнями з плаваючою точкою,
    /// які виконуються до встановлення флага зупинки.
    /// </summary>
    public sealed class CpuStressor : IDisposable
    {
        private readonly object _sync = new object();
        private readonly object _stopSync = new object();
        private readonly int _threadCount;

        private ManualResetEventSlim? _stopEvent;
        private List<Thread>? _workers;
        private bool _disposed;

        /// <param name="threadCount">
        /// Кількість потоків навантаження. За замовчуванням — кількість
        /// логічних ядер (<see cref="Environment.ProcessorCount"/>).
        /// </param>
        public CpuStressor(int? threadCount = null)
        {
            _threadCount = Math.Max(1, threadCount ?? Environment.ProcessorCount);
        }

        /// <summary>Кількість потоків, які створює навантажувач.</summary>
        public int ThreadCount
        {
            get { return _threadCount; }
        }

        /// <summary>Чи триває навантаження процесора зараз.</summary>
        public bool IsCpuRunning
        {
            get
            {
                lock (_sync)
                {
                    return _stopEvent != null && !_stopEvent.IsSet;
                }
            }
        }

        /// <summary>
        /// Запускає навантаження всіх ядер. Повторний виклик під час
        /// роботи нічого не робить.
        /// </summary>
        public void StartCpu()
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_stopEvent != null) return;

                ManualResetEventSlim stopEvent = new ManualResetEventSlim(false);
                List<Thread> workers = new List<Thread>(_threadCount);
                for (int i = 0; i < _threadCount; i++)
                {
                    Thread worker = new Thread(() => RunWorker(stopEvent))
                    {
                        IsBackground = true,
                        Name = "CpuStressor-" + i
                    };
                    workers.Add(worker);
                }

                // Зберігаємо стан до старту потоків: StopCpu з іншого
                // потоку побачить уже готовий набір.
                _stopEvent = stopEvent;
                _workers = workers;

                for (int i = 0; i < workers.Count; i++)
                {
                    workers[i].Start();
                }
            }
        }

        /// <summary>
        /// Зупиняє навантаження та дочікується завершення потоків.
        /// Безпечний виклик, навіть якщо тест не запущений.
        /// </summary>
        public void StopCpu()
        {
            // Одночасні StopCpu (кнопка STOP, закриття форми, Dispose)
            // не мають змагатися за Set/Dispose однієї події.
            lock (_stopSync)
            {
                StopCpuCore();
            }
        }

        private void StopCpuCore()
        {
            ManualResetEventSlim? stopEvent;
            List<Thread>? workers;
            lock (_sync)
            {
                stopEvent = _stopEvent;
                workers = _workers;
            }

            if (stopEvent == null || workers == null) return;

            stopEvent.Set();
            bool allStopped = true;
            for (int i = 0; i < workers.Count; i++)
            {
                // Потік перевіряє флаг кожні кілька мілісекунд,
                // тому 2 секунди — з великим запасом.
                if (workers[i] == Thread.CurrentThread)
                {
                    // Зупинка з самого робітника: він ще виконує RunWorker,
                    // тому подію зараз звільняти не можна.
                    allStopped = false;
                    continue;
                }

                if (!workers[i].Join(2000))
                {
                    allStopped = false;
                }
            }

            if (!allStopped)
            {
                // Лишаємо стан у _stopEvent/_workers: наступний StopCpu
                // спробує дочекатися ще раз, а StartCpu не створить нові
                // потоки поверх тих, що досі завершуються.
                return;
            }

            lock (_sync)
            {
                // Поки ми чекали, інший виклик міг уже прибрати цей стан.
                if (!ReferenceEquals(_stopEvent, stopEvent))
                {
                    return;
                }

                _stopEvent = null;
                _workers = null;
            }

            // Подію звільняємо лише тоді, коли жоден потік уже
            // не звертається до неї.
            stopEvent.Dispose();
        }

        private static void RunWorker(ManualResetEventSlim stopEvent)
        {
            double value = 1.0;
            double angle = 0.0001;

            while (!stopEvent.IsSet)
            {
                // Порція обчислень між перевірками флага: потік реагує
                // на зупинку за лічені мілісекунди, але не витрачає
                // час на синхронізацію в кожній ітерації.
                for (int i = 0; i < 100_000; i++)
                {
                    value = Math.Sqrt(value * value + 1.0000001);
                    angle += 0.000001;
                    if (angle > Math.PI) angle -= Math.PI;
                    value += Math.Sin(angle);
                }

                // Тримаємо числа в робочому діапазоні, щоб не піти
                // в нескінченність чи NaN.
                if (double.IsNaN(value) || double.IsInfinity(value))
                {
                    value = 1.0;
                    angle = 0.0001;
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

            StopCpu();
        }
    }
}

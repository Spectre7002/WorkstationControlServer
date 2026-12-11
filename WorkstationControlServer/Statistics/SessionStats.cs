using System;
using System.Collections.Generic;
using WorkstationControlServer.Models;

namespace WorkstationControlServer.Statistics
{
    /// <summary>Один замір навантажень у кільцевому буфері.</summary>
    public readonly struct LoadSample
    {
        public LoadSample(int cpuLoad, int gpuLoad, int ramLoad)
        {
            CpuLoad = cpuLoad;
            GpuLoad = gpuLoad;
            RamLoad = ramLoad;
        }

        public int CpuLoad { get; }
        public int GpuLoad { get; }
        public int RamLoad { get; }
    }

    /// <summary>
    /// Агрегатор статистики сеансу: пікові значення, ковзні середні та
    /// кільцеві буфери історії для графіків. Потокобезпечний: телеметрія
    /// може оновлюватись із фонового потоку, а UI — читати знімки.
    /// </summary>
    public sealed class SessionStats
    {
        public const int DefaultHistoryCapacity = 300;
        public const int DefaultAverageWindow = 30;

        private readonly object _sync = new object();
        private readonly int _historyCapacity;
        private readonly int _averageWindow;
        private readonly Func<DateTime> _clock;

        private readonly Queue<int> _cpuTemperatureHistory;
        private readonly Queue<int> _gpuTemperatureHistory;
        private readonly Queue<LoadSample> _loadHistory;

        private DateTime _startedAt;
        private int _sampleCount;
        private int _maxCpuTemperature;
        private int _maxGpuTemperature;
        private double _maxRamUsedGb;

        /// <param name="historyCapacity">Скільки останніх замірів зберігати.</param>
        /// <param name="averageWindow">Скільки останніх замірів входить у ковзне середнє.</param>
        /// <param name="clock">Джерело часу (для тестів).</param>
        public SessionStats(
            int historyCapacity = DefaultHistoryCapacity,
            int averageWindow = DefaultAverageWindow,
            Func<DateTime>? clock = null)
        {
            if (historyCapacity <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(historyCapacity), "Розмір історії має бути додатним.");
            }

            if (averageWindow <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(averageWindow), "Вікно середнього має бути додатним.");
            }

            _historyCapacity = historyCapacity;
            _averageWindow = averageWindow;
            _clock = clock ?? (() => DateTime.UtcNow);

            _cpuTemperatureHistory = new Queue<int>(historyCapacity);
            _gpuTemperatureHistory = new Queue<int>(historyCapacity);
            _loadHistory = new Queue<LoadSample>(historyCapacity);

            _startedAt = _clock();
        }

        public int HistoryCapacity
        {
            get { return _historyCapacity; }
        }

        public int AverageWindow
        {
            get { return _averageWindow; }
        }

        /// <summary>Час початку сеансу (UTC).</summary>
        public DateTime StartedAt
        {
            get
            {
                lock (_sync)
                {
                    return _startedAt;
                }
            }
        }

        /// <summary>Тривалість сеансу від старту або останнього скидання.</summary>
        public TimeSpan Elapsed
        {
            get
            {
                lock (_sync)
                {
                    TimeSpan elapsed = _clock() - _startedAt;
                    return elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed;
                }
            }
        }

        /// <summary>Тривалість сеансу в цілих секундах.</summary>
        public int ElapsedSeconds
        {
            get { return (int)Elapsed.TotalSeconds; }
        }

        public int SampleCount
        {
            get
            {
                lock (_sync)
                {
                    return _sampleCount;
                }
            }
        }

        public int MaxCpuTemperature
        {
            get
            {
                lock (_sync)
                {
                    return _maxCpuTemperature;
                }
            }
        }

        public int MaxGpuTemperature
        {
            get
            {
                lock (_sync)
                {
                    return _maxGpuTemperature;
                }
            }
        }

        /// <summary>Пікове використання ОЗУ в гігабайтах.</summary>
        public double MaxRamUsedGb
        {
            get
            {
                lock (_sync)
                {
                    return _maxRamUsedGb;
                }
            }
        }

        /// <summary>Ковзне середнє навантаження CPU за останні заміри.</summary>
        public double AvgCpuLoad
        {
            get
            {
                lock (_sync)
                {
                    return AverageLoads(_loadHistory, _averageWindow).Cpu;
                }
            }
        }

        /// <summary>Ковзне середнє навантаження GPU за останні заміри.</summary>
        public double AvgGpuLoad
        {
            get
            {
                lock (_sync)
                {
                    return AverageLoads(_loadHistory, _averageWindow).Gpu;
                }
            }
        }

        /// <summary>Ковзне середнє навантаження RAM за останні заміри.</summary>
        public double AvgRamLoad
        {
            get
            {
                lock (_sync)
                {
                    return AverageLoads(_loadHistory, _averageWindow).Ram;
                }
            }
        }

        /// <summary>
        /// Ковзне середнє температури CPU. Нульові значення (датчик
        /// недоступний) у середнє не входять.
        /// </summary>
        public double AvgCpuTemperature
        {
            get
            {
                lock (_sync)
                {
                    return AverageTemperatures(_cpuTemperatureHistory, _averageWindow);
                }
            }
        }

        /// <summary>
        /// Ковзне середнє температури GPU. Нульові значення (датчик
        /// недоступний) у середнє не входять.
        /// </summary>
        public double AvgGpuTemperature
        {
            get
            {
                lock (_sync)
                {
                    return AverageTemperatures(_gpuTemperatureHistory, _averageWindow);
                }
            }
        }

        /// <summary>Знімок історії температур CPU (від найстарішого заміру).</summary>
        public IReadOnlyList<int> CpuTemperatureHistory
        {
            get
            {
                lock (_sync)
                {
                    return _cpuTemperatureHistory.ToArray();
                }
            }
        }

        /// <summary>Знімок історії температур GPU (від найстарішого заміру).</summary>
        public IReadOnlyList<int> GpuTemperatureHistory
        {
            get
            {
                lock (_sync)
                {
                    return _gpuTemperatureHistory.ToArray();
                }
            }
        }

        /// <summary>Знімок історії навантажень CPU/GPU/RAM.</summary>
        public IReadOnlyList<LoadSample> LoadHistory
        {
            get
            {
                lock (_sync)
                {
                    return _loadHistory.ToArray();
                }
            }
        }

        /// <summary>
        /// Додає замір телеметрії: оновлює пікові значення, лічильник
        /// замірів і кільцеві буфери історії для графіків.
        /// </summary>
        public void Update(TelemetryData telemetry)
        {
            if (telemetry == null)
            {
                throw new ArgumentNullException(nameof(telemetry));
            }

            int cpuTemperature = Math.Max(0, telemetry.CpuTemperature);
            int gpuTemperature = Math.Max(0, telemetry.GpuTemperature);
            int cpuLoad = Math.Clamp(telemetry.CpuLoad, 0, 100);
            int gpuLoad = Math.Clamp(telemetry.GpuLoad, 0, 100);
            int ramLoad = Math.Clamp(telemetry.RamUsagePercent, 0, 100);
            double ramUsedGb = Math.Max(0.0, telemetry.RamUsedGB);

            lock (_sync)
            {
                Push(_cpuTemperatureHistory, cpuTemperature);
                Push(_gpuTemperatureHistory, gpuTemperature);
                Push(_loadHistory, new LoadSample(cpuLoad, gpuLoad, ramLoad));

                if (cpuTemperature > _maxCpuTemperature)
                {
                    _maxCpuTemperature = cpuTemperature;
                }

                if (gpuTemperature > _maxGpuTemperature)
                {
                    _maxGpuTemperature = gpuTemperature;
                }

                if (ramUsedGb > _maxRamUsedGb)
                {
                    _maxRamUsedGb = ramUsedGb;
                }

                _sampleCount++;
            }
        }

        /// <summary>Починає новий сеанс: очищає історію та пікові значення.</summary>
        public void Reset()
        {
            lock (_sync)
            {
                _startedAt = _clock();
                _cpuTemperatureHistory.Clear();
                _gpuTemperatureHistory.Clear();
                _loadHistory.Clear();
                _maxCpuTemperature = 0;
                _maxGpuTemperature = 0;
                _maxRamUsedGb = 0.0;
                _sampleCount = 0;
            }
        }

        private void Push<T>(Queue<T> history, T value)
        {
            if (history.Count >= _historyCapacity)
            {
                history.Dequeue();
            }

            history.Enqueue(value);
        }

        private static (double Cpu, double Gpu, double Ram) AverageLoads(
            Queue<LoadSample> history,
            int window)
        {
            int skip = Math.Max(0, history.Count - window);
            int index = 0;
            int count = 0;
            long cpuSum = 0;
            long gpuSum = 0;
            long ramSum = 0;

            foreach (LoadSample sample in history)
            {
                if (index++ < skip)
                {
                    continue;
                }

                cpuSum += sample.CpuLoad;
                gpuSum += sample.GpuLoad;
                ramSum += sample.RamLoad;
                count++;
            }

            if (count == 0)
            {
                return (0.0, 0.0, 0.0);
            }

            return ((double)cpuSum / count, (double)gpuSum / count, (double)ramSum / count);
        }

        private static double AverageTemperatures(Queue<int> history, int window)
        {
            int skip = Math.Max(0, history.Count - window);
            int index = 0;
            int count = 0;
            long sum = 0;

            foreach (int temperature in history)
            {
                if (index++ < skip)
                {
                    continue;
                }

                // 0 — це "датчика немає", а не справжня температура.
                if (temperature <= 0)
                {
                    continue;
                }

                sum += temperature;
                count++;
            }

            return count == 0 ? 0.0 : (double)sum / count;
        }
    }
}

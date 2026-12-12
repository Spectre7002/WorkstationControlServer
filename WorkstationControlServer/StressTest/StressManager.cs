using System;

namespace WorkstationControlServer.StressTest
{
    /// <summary>
    /// Фасад над навантажувачами CPU, GPU та RAM. Керує запуском,
    /// перемиканням (увімк./вимк.) окремих тестів або режиму «усе одразу»
    /// та повертає поточний стан у вигляді рядка на кшталт "CPU+GPU".
    /// </summary>
    public sealed class StressManager : IDisposable
    {
        public const string TargetCpu = "CPU";
        public const string TargetGpu = "GPU";
        public const string TargetRam = "RAM";
        public const string TargetAll = "ALL";
        public const string StatusNone = "NONE";

        private readonly object _sync = new object();
        private readonly object _operationSync = new object();
        private readonly CpuStressor _cpu;
        private readonly GpuStressor _gpu;
        private readonly RamStressor _ram;
        private volatile bool _disposed;

        public StressManager()
            : this(new CpuStressor(), new GpuStressor(), new RamStressor())
        {
        }

        public StressManager(CpuStressor cpu, GpuStressor gpu, RamStressor ram)
        {
            _cpu = cpu ?? throw new ArgumentNullException(nameof(cpu));
            _gpu = gpu ?? throw new ArgumentNullException(nameof(gpu));
            _ram = ram ?? throw new ArgumentNullException(nameof(ram));
        }

        public CpuStressor Cpu => _cpu;
        public GpuStressor Gpu => _gpu;
        public RamStressor Ram => _ram;

        public void StartTest(string target)
        {
            string normalized = (target ?? string.Empty).Trim().ToUpperInvariant();

            lock (_operationSync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                switch (normalized)
                {
                    case TargetCpu:
                        _cpu.StartCpu();
                        break;
                    case TargetGpu:
                        _gpu.StartGpu();
                        break;
                    case TargetRam:
                        _ram.StartRam();
                        break;
                    case TargetAll:
                        _cpu.StartCpu();
                        _gpu.StartGpu();
                        _ram.StartRam();
                        break;
                    default:
                        throw new ArgumentException("Невідома ціль стрес-тесту: " + target, nameof(target));
                }
            }
        }

        public void StopTest(string target)
        {
            string normalized = (target ?? string.Empty).Trim().ToUpperInvariant();

            lock (_operationSync)
            {
                switch (normalized)
                {
                    case TargetCpu:
                        _cpu.StopCpu();
                        break;
                    case TargetGpu:
                        _gpu.StopGpu();
                        break;
                    case TargetRam:
                        _ram.StopRam();
                        break;
                    case TargetAll:
                        _cpu.StopCpu();
                        _gpu.StopGpu();
                        _ram.StopRam();
                        break;
                    default:
                        throw new ArgumentException("Невідома ціль стрес-тесту: " + target, nameof(target));
                }
            }
        }

        public void ToggleTest(string target)
        {
            string normalized = (target ?? string.Empty).Trim().ToUpperInvariant();

            lock (_operationSync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                switch (normalized)
                {
                    case TargetCpu:
                        if (_cpu.IsCpuRunning) _cpu.StopCpu();
                        else _cpu.StartCpu();
                        break;
                    case TargetGpu:
                        if (_gpu.IsGpuRunning) _gpu.StopGpu();
                        else _gpu.StartGpu();
                        break;
                    case TargetRam:
                        if (_ram.IsRamRunning) _ram.StopRam();
                        else _ram.StartRam();
                        break;
                    case TargetAll:
                        if (_cpu.IsCpuRunning && _gpu.IsGpuRunning && _ram.IsRamRunning)
                        {
                            _cpu.StopCpu();
                            _gpu.StopGpu();
                            _ram.StopRam();
                        }
                        else
                        {
                            _cpu.StartCpu();
                            _gpu.StartGpu();
                            _ram.StartRam();
                        }
                        break;
                    default:
                        throw new ArgumentException("Невідома ціль стрес-тесту: " + target, nameof(target));
                }
            }
        }

        public void StopAll()
        {
            lock (_operationSync)
            {
                _cpu.StopCpu();
                _gpu.StopGpu();
                _ram.StopRam();
            }
        }

        public string GetActiveStatus()
        {
            string status = string.Empty;

            if (_cpu.IsCpuRunning)
            {
                status = Append(status, TargetCpu);
            }

            if (_gpu.IsGpuRunning)
            {
                status = Append(status, TargetGpu);
            }

            if (_ram.IsRamRunning)
            {
                status = Append(status, TargetRam);
            }

            return status.Length == 0 ? StatusNone : status;
        }

        private static string Append(string current, string part)
        {
            return current.Length == 0 ? part : current + "+" + part;
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
            }

            StopAll();
            _cpu.Dispose();
            _gpu.Dispose();
            _ram.Dispose();
        }
    }
}
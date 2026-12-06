using System;
using System.Management;
using LibreHardwareMonitor.Hardware;
using WorkstationControlServer.Models;

namespace WorkstationControlServer.Sensors
{
    public class TelemetryService
    {
        private Computer _computer;
        private double _totalRamGB;
        private int _ramSpeedMts;

        // Стан поточного опитування
        private int _cpuTempPriority;
        private bool _discreteGpuFound;
        private int _gpuTempPriority;
        private int _cpuPowerPriority;
        private int _gpuPowerPriority;
        private int _gpuLoadPriority;
        private int _gpuClockPriority;

        public TelemetryService()
        {
            _computer = new Computer();
            _computer.IsCpuEnabled = true;
            _computer.IsGpuEnabled = true;
            _computer.IsMemoryEnabled = true;

            // Материнська плата, накопичувачі, мережа, контролери й БП
            // не потрібні: кожен відкриває власні WMI/SMBIOS-канали
            // і тримає зайві буфери. Для телеметрії вистачає цих трьох.
            _computer.IsMotherboardEnabled = false;
            _computer.IsStorageEnabled = false;
            _computer.IsNetworkEnabled = false;
            _computer.IsControllerEnabled = false;
            _computer.IsPsuEnabled = false;

            ReadStaticRamInfo();
        }

        private void ReadStaticRamInfo()
        {
            long totalBytes = 0;
            try
            {
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher("SELECT Capacity, ConfiguredClockSpeed, Speed FROM Win32_PhysicalMemory"))
                {
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        // Кожен ManagementObject тримає COM-обгортку: без
                        // using колекція накопичує незакриті об'єкти.
                        using (obj)
                        {
                            if (obj["Capacity"] != null)
                            {
                                totalBytes += Convert.ToInt64(obj["Capacity"]);
                            }

                            if (_ramSpeedMts == 0)
                            {
                                if (obj["ConfiguredClockSpeed"] != null)
                                {
                                    _ramSpeedMts = Convert.ToInt32(obj["ConfiguredClockSpeed"]);
                                }
                                else if (obj["Speed"] != null)
                                {
                                    _ramSpeedMts = Convert.ToInt32(obj["Speed"]);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Помилка WMI: " + ex.Message);
            }

            if (totalBytes > 0)
            {
                _totalRamGB = totalBytes / (1024.0 * 1024.0 * 1024.0);
            }
        }

        public void Start()
        {
            try
            {
                _computer.Open();
            }
            catch (Exception ex)
            {
                Console.WriteLine("Помилка ініціалізації датчиків: " + ex.Message);
            }
        }

        public void Stop()
        {
            try
            {
                _computer.Close();
            }
            catch (Exception ex)
            {
                Console.WriteLine("Помилка закриття датчиків: " + ex.Message);
            }
        }

        public TelemetryData GetCurrentTelemetry()
        {
            TelemetryData data = new TelemetryData();
            data.RamTotalGB = _totalRamGB;
            data.RamSpeedMts = _ramSpeedMts;

            _cpuTempPriority = 0;
            _discreteGpuFound = false;
            _gpuTempPriority = 0;
            _cpuPowerPriority = 0;
            _gpuPowerPriority = 0;
            _gpuLoadPriority = 0;
            _gpuClockPriority = 0;

            // -1 = датчика немає; конкретне значення з'явиться, якщо
            // LibreHardwareMonitor віддасть потужність.
            data.CpuPowerWatts = -1;
            data.GpuPowerWatts = -1;

            foreach (IHardware hardware in _computer.Hardware)
            {
                try
                {
                    hardware.Update();
                }
                catch
                {
                    continue;
                }

                ReadHardwareRecursive(hardware, data);
            }

            // Фолбэк на температуру CPU має сенс лише для iGPU, коли дискретної карти немає.
            if (data.GpuTemperature == 0 && !_discreteGpuFound && data.CpuTemperature > 0)
            {
                data.GpuTemperature = data.CpuTemperature;
                data.GpuTempIsEstimated = true;
            }

            return data;
        }

        // Датчики потужності: Intel віддає "CPU Package", AMD — "Package"
        // або "Core (SMU)"; решта (окремі ядра, SoC) — нижчий пріоритет.
        private static int GetCpuPowerPriority(string sensorName)
        {
            switch (sensorName)
            {
                case "CPU Package":
                case "Package":
                case "Core (SMU)":
                    return 2;
                default:
                    return 1;
            }
        }

        // Дискретні карти мають "GPU Power"/"GPU Package"; у iGPU
        // зазвичай лише "GPU Core" або нічого взагалі.
        private static int GetGpuPowerPriority(string sensorName, bool isDiscreteGpu)
        {
            if (sensorName == "GPU Power" || sensorName == "GPU Package")
            {
                return 3;
            }

            if (sensorName == "GPU Core" || sensorName == "Core")
            {
                return 2;
            }

            return isDiscreteGpu ? 2 : 1;
        }

        // Імена датчиків LibreHardwareMonitor: Intel — "CPU Package";
        // AMD — "Core (Tdie)" (реальна), "Core (Tctl/Tdie)", на Zen/Zen+ ще "Core (Tctl)" зі зсувом.
        private static int GetCpuTempPriority(string sensorName)
        {
            switch (sensorName)
            {
                case "CPU Package":
                case "Core (Tdie)":
                case "Core (Tctl/Tdie)":
                    return 2;
                case "Core (Tctl)":
                    return 1;
                default:
                    return 0;
            }
        }

        private void ReadHardwareRecursive(IHardware hardware, TelemetryData data)
        {
            HardwareType type = hardware.HardwareType;
            bool isDiscreteGpu = type == HardwareType.GpuNvidia || type == HardwareType.GpuAmd;
            bool isGpu = isDiscreteGpu || type == HardwareType.GpuIntel;
            // У "Virtual Memory" те же имена датчиков, что у физической памяти.
            bool isMemory = type == HardwareType.Memory && hardware.Name != "Virtual Memory";

            if (isDiscreteGpu)
            {
                _discreteGpuFound = true;
            }

            foreach (ISensor sensor in hardware.Sensors)
            {
                if (!sensor.Value.HasValue)
                {
                    continue;
                }

                int val = (int)Math.Round(sensor.Value.Value);

                if (sensor.SensorType == SensorType.Temperature)
                {
                    if (val <= 0)
                    {
                        continue;
                    }

                    if (type == HardwareType.Cpu)
                    {
                        int priority = GetCpuTempPriority(sensor.Name);
                        if (priority > _cpuTempPriority)
                        {
                            data.CpuTemperature = val;
                            _cpuTempPriority = priority;
                        }
                        else if (data.CpuTemperature == 0)
                        {
                            data.CpuTemperature = val;
                        }
                    }
                    else if (isGpu)
                    {
                        int priority = isDiscreteGpu ? 2 : 1;
                        if (priority > _gpuTempPriority)
                        {
                            data.GpuTemperature = val;
                            _gpuTempPriority = priority;
                        }
                    }
                }
                else if (sensor.SensorType == SensorType.Load)
                {
                    if (type == HardwareType.Cpu && sensor.Name.Contains("Total"))
                    {
                        data.CpuLoad = val;
                    }
                    else if (isGpu)
                    {
                        if (sensor.Name.Contains("Core") || sensor.Name.Contains("GPU") || sensor.Name.Contains("D3D"))
                        {
                            // Пріоритет дискретної карти над інтегрованою: інакше
                            // на системі з iGPU + dGPU береться навантаження
                            // вбудованої графіки.
                            int priority = isDiscreteGpu ? 2 : 1;
                            if (priority > _gpuLoadPriority)
                            {
                                data.GpuLoad = val;
                                _gpuLoadPriority = priority;
                            }
                            else if (priority == _gpuLoadPriority && val > data.GpuLoad)
                            {
                                data.GpuLoad = val;
                            }
                        }
                    }
                    else if (isMemory && sensor.Name == "Memory")
                    {
                        data.RamUsagePercent = val;
                    }
                }
                else if (sensor.SensorType == SensorType.Clock)
                {
                    if (type == HardwareType.Cpu && sensor.Name.Contains("Core"))
                    {
                        if (val > data.CpuClock) data.CpuClock = val;
                    }
                    else if (isGpu && (sensor.Name.Contains("GPU Core") || sensor.Name.Contains("Core")))
                    {
                        // Так само, як для навантаження: частота дискретної
                        // карти має приоритет над вбудованою графікою.
                        int priority = isDiscreteGpu ? 2 : 1;
                        if (priority > _gpuClockPriority)
                        {
                            data.GpuClock = val;
                            _gpuClockPriority = priority;
                        }
                        else if (priority == _gpuClockPriority && data.GpuClock == 0)
                        {
                            data.GpuClock = val;
                        }
                    }
                }
                else if (sensor.SensorType == SensorType.Power)
                {
                    // Ватти можуть бути дробовими (12.7 Вт): округлюємо,
                    // але нуль вважаємо відсутністю даних, а не реальним 0 Вт.
                    int watts = (int)Math.Round(sensor.Value.Value, MidpointRounding.AwayFromZero);
                    if (watts <= 0)
                    {
                        continue;
                    }

                    if (type == HardwareType.Cpu)
                    {
                        int priority = GetCpuPowerPriority(sensor.Name);
                        if (priority > _cpuPowerPriority ||
                            (priority == _cpuPowerPriority && priority > 0 && watts > data.CpuPowerWatts))
                        {
                            data.CpuPowerWatts = watts;
                            _cpuPowerPriority = priority;
                        }
                    }
                    else if (isGpu)
                    {
                        int priority = GetGpuPowerPriority(sensor.Name, isDiscreteGpu);
                        if (priority > _gpuPowerPriority ||
                            (priority == _gpuPowerPriority && priority > 0 && watts > data.GpuPowerWatts))
                        {
                            data.GpuPowerWatts = watts;
                            _gpuPowerPriority = priority;
                        }
                    }
                }
                else if (sensor.SensorType == SensorType.Data && isMemory)
                {
                    if (sensor.Name == "Memory Used")
                    {
                        data.RamUsedGB = Math.Round(sensor.Value.Value, 2);
                    }
                }
            }

            foreach (IHardware subHardware in hardware.SubHardware)
            {
                try
                {
                    subHardware.Update();
                }
                catch
                {
                    continue;
                }
                ReadHardwareRecursive(subHardware, data);
            }
        }
    }
}

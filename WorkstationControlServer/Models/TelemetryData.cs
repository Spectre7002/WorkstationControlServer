namespace WorkstationControlServer.Models
{
    public class TelemetryData
    {
        public int CpuTemperature { get; set; }
        public int CpuLoad { get; set; }
        public int CpuClock { get; set; }

        // Потужність у ватах. -1 означає "датчика немає" (типово для
        // ноутбуків та iGPU), і ESP тоді не показує блок ват.
        public int CpuPowerWatts { get; set; } = -1;

        public int GpuTemperature { get; set; }
        public int GpuLoad { get; set; }
        public int GpuClock { get; set; }
        public int GpuPowerWatts { get; set; } = -1;
        public bool GpuTempIsEstimated { get; set; }

        public int RamUsagePercent { get; set; }
        public double RamUsedGB { get; set; }
        public double RamTotalGB { get; set; }
        public int RamSpeedMts { get; set; }
    }
}

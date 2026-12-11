using System;
using WorkstationControlServer.Models;
using WorkstationControlServer.Statistics;
using Xunit;

namespace WorkstationControlServer.Tests
{
    public class SessionStatsTests
    {
        [Fact]
        public void StartsEmpty()
        {
            DateTime now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            SessionStats stats = new SessionStats(clock: () => now);

            Assert.Equal(now, stats.StartedAt);
            Assert.Equal(TimeSpan.Zero, stats.Elapsed);
            Assert.Equal(0, stats.SampleCount);
            Assert.Equal(0, stats.MaxCpuTemperature);
            Assert.Equal(0, stats.MaxGpuTemperature);
            Assert.Equal(0.0, stats.MaxRamUsedGb);
            Assert.Equal(0.0, stats.AvgCpuLoad);
            Assert.Equal(0.0, stats.AvgCpuTemperature);
            Assert.Equal(0.0, stats.AvgGpuTemperature);
            Assert.Empty(stats.CpuTemperatureHistory);
            Assert.Empty(stats.GpuTemperatureHistory);
            Assert.Empty(stats.LoadHistory);
        }

        [Fact]
        public void UpdatesMaxima()
        {
            SessionStats stats = new SessionStats();

            Feed(stats, cpuTemp: 55, gpuTemp: 50, ramGb: 8.5);
            Feed(stats, cpuTemp: 72, gpuTemp: 64, ramGb: 12.25);
            Feed(stats, cpuTemp: 60, gpuTemp: 81, ramGb: 11.0);

            Assert.Equal(3, stats.SampleCount);
            Assert.Equal(72, stats.MaxCpuTemperature);
            Assert.Equal(81, stats.MaxGpuTemperature);
            Assert.Equal(12.25, stats.MaxRamUsedGb);
        }

        [Fact]
        public void MissingTemperaturesDoNotAffectMaxima()
        {
            SessionStats stats = new SessionStats();

            Feed(stats, cpuTemp: 0, gpuTemp: 0);
            Feed(stats, cpuTemp: 65, gpuTemp: 70);
            Feed(stats, cpuTemp: 0, gpuTemp: 0);

            Assert.Equal(65, stats.MaxCpuTemperature);
            Assert.Equal(70, stats.MaxGpuTemperature);
            Assert.Equal(3, stats.CpuTemperatureHistory.Count);
        }

        [Fact]
        public void HistoryKeepsOnlyLastCapacitySamples()
        {
            SessionStats stats = new SessionStats();
            Assert.Equal(300, stats.HistoryCapacity);

            for (int i = 1; i <= 305; i++)
            {
                Feed(stats, cpuTemp: i, gpuTemp: i, cpuLoad: i % 101, gpuLoad: i % 101, ramPct: i % 101);
            }

            Assert.Equal(300, stats.CpuTemperatureHistory.Count);
            Assert.Equal(300, stats.GpuTemperatureHistory.Count);
            Assert.Equal(300, stats.LoadHistory.Count);

            Assert.Equal(6, stats.CpuTemperatureHistory[0]);
            Assert.Equal(305, stats.CpuTemperatureHistory[299]);
            Assert.Equal(6, stats.GpuTemperatureHistory[0]);
            Assert.Equal(2, stats.LoadHistory[299].CpuLoad);
            Assert.Equal(305, stats.SampleCount);
        }

        [Fact]
        public void MovingAveragesUseConfiguredWindow()
        {
            SessionStats stats = new SessionStats(historyCapacity: 10, averageWindow: 3);

            Feed(stats, cpuTemp: 40, gpuTemp: 30, cpuLoad: 10, gpuLoad: 5, ramPct: 20);
            Feed(stats, cpuTemp: 50, gpuTemp: 40, cpuLoad: 20, gpuLoad: 10, ramPct: 30);
            Feed(stats, cpuTemp: 60, gpuTemp: 50, cpuLoad: 30, gpuLoad: 15, ramPct: 40);
            Feed(stats, cpuTemp: 70, gpuTemp: 60, cpuLoad: 40, gpuLoad: 20, ramPct: 50);
            Feed(stats, cpuTemp: 80, gpuTemp: 70, cpuLoad: 50, gpuLoad: 25, ramPct: 60);

            Assert.Equal(40.0, stats.AvgCpuLoad, 3);   // (30+40+50)/3
            Assert.Equal(20.0, stats.AvgGpuLoad, 3);   // (15+20+25)/3
            Assert.Equal(50.0, stats.AvgRamLoad, 3);   // (40+50+60)/3
            Assert.Equal(70.0, stats.AvgCpuTemperature, 3); // (60+70+80)/3
            Assert.Equal(60.0, stats.AvgGpuTemperature, 3); // (50+60+70)/3
        }

        [Fact]
        public void TemperatureAveragesSkipMissingSensors()
        {
            SessionStats stats = new SessionStats(averageWindow: 3);

            Feed(stats, cpuTemp: 0, gpuTemp: 0);
            Feed(stats, cpuTemp: 60, gpuTemp: 80);
            Feed(stats, cpuTemp: 0, gpuTemp: 0);

            Assert.Equal(60.0, stats.AvgCpuTemperature, 3);
            Assert.Equal(80.0, stats.AvgGpuTemperature, 3);

            // Історія все одно містить нулі — графік покаже розрив датчика.
            Assert.Equal(new[] { 0, 60, 0 }, stats.CpuTemperatureHistory);
        }

        [Fact]
        public void ClampsInvalidTelemetry()
        {
            SessionStats stats = new SessionStats();

            stats.Update(new TelemetryData
            {
                CpuTemperature = -10,
                GpuTemperature = 200,
                CpuLoad = 150,
                GpuLoad = -20,
                RamUsagePercent = -5,
                RamUsedGB = -1.0
            });

            Assert.Equal(0, stats.CpuTemperatureHistory[0]);
            Assert.Equal(200, stats.GpuTemperatureHistory[0]);

            LoadSample load = stats.LoadHistory[0];
            Assert.Equal(100, load.CpuLoad);
            Assert.Equal(0, load.GpuLoad);
            Assert.Equal(0, load.RamLoad);
            Assert.Equal(0.0, stats.MaxRamUsedGb);
        }

        [Fact]
        public void ResetStartsNewSession()
        {
            DateTime now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            SessionStats stats = new SessionStats(clock: () => now);

            Feed(stats, cpuTemp: 70, gpuTemp: 60, cpuLoad: 55, gpuLoad: 45, ramPct: 65, ramGb: 10);
            now = now.AddSeconds(125);

            Assert.Equal(125, stats.ElapsedSeconds);
            Assert.Equal(1, stats.SampleCount);

            stats.Reset();

            Assert.Equal(now, stats.StartedAt);
            Assert.Equal(TimeSpan.Zero, stats.Elapsed);
            Assert.Equal(0, stats.SampleCount);
            Assert.Equal(0, stats.MaxCpuTemperature);
            Assert.Equal(0, stats.MaxGpuTemperature);
            Assert.Equal(0.0, stats.MaxRamUsedGb);
            Assert.Equal(0.0, stats.AvgCpuLoad);
            Assert.Empty(stats.CpuTemperatureHistory);
            Assert.Empty(stats.GpuTemperatureHistory);
            Assert.Empty(stats.LoadHistory);

            Feed(stats, cpuTemp: 40);
            Assert.Equal(1, stats.SampleCount);
        }

        [Fact]
        public void RejectsNullTelemetry()
        {
            SessionStats stats = new SessionStats();
            Assert.Throws<ArgumentNullException>(() => stats.Update(null!));
        }

        [Fact]
        public void RejectsInvalidConfiguration()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new SessionStats(historyCapacity: 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new SessionStats(averageWindow: 0));
        }

        private static void Feed(
            SessionStats stats,
            int cpuTemp = 0,
            int gpuTemp = 0,
            int cpuLoad = 0,
            int gpuLoad = 0,
            int ramPct = 0,
            double ramGb = 0)
        {
            stats.Update(new TelemetryData
            {
                CpuTemperature = cpuTemp,
                GpuTemperature = gpuTemp,
                CpuLoad = cpuLoad,
                GpuLoad = gpuLoad,
                RamUsagePercent = ramPct,
                RamUsedGB = ramGb
            });
        }
    }
}

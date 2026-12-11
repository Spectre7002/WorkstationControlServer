using System;
using WorkstationControlServer.Models;
using WorkstationControlServer.Statistics;
using Xunit;

namespace WorkstationControlServer.Tests
{
    public class SessionReportTests
    {
        [Fact]
        public void CsvContainsSummaryAndHistory()
        {
            DateTime start = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            DateTime now = start;
            SessionStats stats = new SessionStats(clock: () => now);

            stats.Update(new TelemetryData
            {
                CpuTemperature = 70,
                GpuTemperature = 65,
                CpuLoad = 50,
                GpuLoad = 40,
                RamUsagePercent = 60,
                RamUsedGB = 10.5
            });

            stats.Update(new TelemetryData
            {
                CpuTemperature = 80,
                GpuTemperature = 75,
                CpuLoad = 60,
                GpuLoad = 50,
                RamUsagePercent = 70,
                RamUsedGB = 11.0
            });

            now = start.AddSeconds(125);

            string csv = SessionReport.BuildCsv(stats, start.AddMinutes(2));

            Assert.Contains("Час сеансу;02:05", csv);
            Assert.Contains("Пік CPU, °C;80", csv);
            Assert.Contains("Пік GPU, °C;75", csv);
            Assert.Contains("Середнє навантаження CPU, %;55.0", csv);
            Assert.Contains("Пік RAM, ГБ;11.0", csv);
            Assert.Contains("Кількість замірів;2", csv);
            Assert.Contains("Індекс;Час, с;CPU, °C;GPU, °C;CPU, %;GPU, %;RAM, %", csv);
            // Другий (останній) замір — на 125-й секунді сеансу.
            Assert.Contains("1;125;80;75;60;50;70", csv);
            Assert.Contains("0;124;70;65;50;40;60", csv);
        }

        [Fact]
        public void TextContainsSummaryAndHistory()
        {
            DateTime start = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            SessionStats stats = new SessionStats(clock: () => start);
            stats.Update(new TelemetryData
            {
                CpuTemperature = 66,
                GpuTemperature = 58,
                CpuLoad = 25,
                GpuLoad = 15,
                RamUsagePercent = 45,
                RamUsedGB = 7.5
            });

            string text = SessionReport.BuildText(stats, start);

            Assert.Contains("=== ЗВІТ СЕАНСУ ===", text);
            Assert.Contains("Пік CPU: 66 °C", text);
            Assert.Contains("Пік GPU: 58 °C", text);
            Assert.Contains("Пік RAM: 7.5 ГБ", text);
            Assert.Contains("Кількість замірів: 1", text);
            Assert.Contains("#\tЧас, с\tCPU °C\tGPU °C\tCPU %\tGPU %\tRAM %", text);
            Assert.Contains("0\t0\t66\t58\t25\t15\t45", text);
        }

        [Fact]
        public void SuggestFileNameUsesTimestamp()
        {
            DateTime time = new DateTime(2026, 12, 10, 15, 30, 45, DateTimeKind.Utc);

            Assert.Equal("session_report_20261210_153045.csv", SessionReport.SuggestFileName(time));
        }

        [Fact]
        public void EmptySessionStillProducesValidReport()
        {
            SessionStats stats = new SessionStats();
            string csv = SessionReport.BuildCsv(stats, DateTime.UtcNow);
            string text = SessionReport.BuildText(stats, DateTime.UtcNow);

            Assert.Contains("Кількість замірів;0", csv);
            Assert.Contains("Індекс;Час, с", csv);
            Assert.Contains("Кількість замірів: 0", text);
        }

        [Fact]
        public void RejectsNullStats()
        {
            Assert.Throws<ArgumentNullException>(() => SessionReport.BuildCsv(null!, DateTime.UtcNow));
            Assert.Throws<ArgumentNullException>(() => SessionReport.BuildText(null!, DateTime.UtcNow));
        }
    }
}

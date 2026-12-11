using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace WorkstationControlServer.Statistics
{
    /// <summary>
    /// Формує звіт поточного сеансу у форматі CSV або простого тексту.
    /// Окремий клас без залежності від WinForms: його легко перевірити тестами.
    /// </summary>
    public static class SessionReport
    {
        private const char CsvSeparator = ';';

        public static string BuildCsv(SessionStats stats, DateTime generatedAt)
        {
            if (stats == null)
            {
                throw new ArgumentNullException(nameof(stats));
            }

            StringBuilder builder = new StringBuilder();
            builder.Append("Звіт сеансу").AppendLine();
            AppendCsvRow(builder, "Згенеровано", generatedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            AppendCsvRow(builder, "Час сеансу", FormatDuration(stats.Elapsed));
            AppendCsvRow(builder, "Пік CPU, °C", stats.MaxCpuTemperature.ToString(CultureInfo.InvariantCulture));
            AppendCsvRow(builder, "Пік GPU, °C", stats.MaxGpuTemperature.ToString(CultureInfo.InvariantCulture));
            AppendCsvRow(builder, "Середня температура CPU, °C", FormatNumber(stats.AvgCpuTemperature));
            AppendCsvRow(builder, "Середня температура GPU, °C", FormatNumber(stats.AvgGpuTemperature));
            AppendCsvRow(builder, "Середнє навантаження CPU, %", FormatNumber(stats.AvgCpuLoad));
            AppendCsvRow(builder, "Середнє навантаження GPU, %", FormatNumber(stats.AvgGpuLoad));
            AppendCsvRow(builder, "Середнє навантаження RAM, %", FormatNumber(stats.AvgRamLoad));
            AppendCsvRow(builder, "Пік RAM, ГБ", FormatNumber(stats.MaxRamUsedGb));
            AppendCsvRow(builder, "Кількість замірів", stats.SampleCount.ToString(CultureInfo.InvariantCulture));
            builder.AppendLine();

            builder.Append("Індекс").Append(CsvSeparator)
                .Append("Час, с").Append(CsvSeparator)
                .Append("CPU, °C").Append(CsvSeparator)
                .Append("GPU, °C").Append(CsvSeparator)
                .Append("CPU, %").Append(CsvSeparator)
                .Append("GPU, %").Append(CsvSeparator)
                .Append("RAM, %").AppendLine();

            AppendHistory(builder, stats, delegate (StringBuilder target, int index, int seconds, int cpuTemp, int gpuTemp, int cpuLoad, int gpuLoad, int ramLoad)
            {
                target.Append(index.ToString(CultureInfo.InvariantCulture)).Append(CsvSeparator)
                    .Append(seconds.ToString(CultureInfo.InvariantCulture)).Append(CsvSeparator)
                    .Append(cpuTemp.ToString(CultureInfo.InvariantCulture)).Append(CsvSeparator)
                    .Append(gpuTemp.ToString(CultureInfo.InvariantCulture)).Append(CsvSeparator)
                    .Append(cpuLoad.ToString(CultureInfo.InvariantCulture)).Append(CsvSeparator)
                    .Append(gpuLoad.ToString(CultureInfo.InvariantCulture)).Append(CsvSeparator)
                    .Append(ramLoad.ToString(CultureInfo.InvariantCulture)).AppendLine();
            });

            return builder.ToString();
        }

        public static string BuildText(SessionStats stats, DateTime generatedAt)
        {
            if (stats == null)
            {
                throw new ArgumentNullException(nameof(stats));
            }

            StringBuilder builder = new StringBuilder();
            builder.AppendLine("=== ЗВІТ СЕАНСУ ===");
            builder.AppendLine("Згенеровано: " + generatedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            builder.AppendLine("Час сеансу: " + FormatDuration(stats.Elapsed));
            builder.AppendLine("Пік CPU: " + stats.MaxCpuTemperature.ToString(CultureInfo.InvariantCulture) + " °C");
            builder.AppendLine("Пік GPU: " + stats.MaxGpuTemperature.ToString(CultureInfo.InvariantCulture) + " °C");
            builder.AppendLine("Середня температура CPU: " + FormatNumber(stats.AvgCpuTemperature) + " °C");
            builder.AppendLine("Середня температура GPU: " + FormatNumber(stats.AvgGpuTemperature) + " °C");
            builder.AppendLine("Середнє навантаження CPU: " + FormatNumber(stats.AvgCpuLoad) + " %");
            builder.AppendLine("Середнє навантаження GPU: " + FormatNumber(stats.AvgGpuLoad) + " %");
            builder.AppendLine("Середнє навантаження RAM: " + FormatNumber(stats.AvgRamLoad) + " %");
            builder.AppendLine("Пік RAM: " + FormatNumber(stats.MaxRamUsedGb) + " ГБ");
            builder.AppendLine("Кількість замірів: " + stats.SampleCount.ToString(CultureInfo.InvariantCulture));
            builder.AppendLine();
            builder.AppendLine("--- ІСТОРІЯ ЗАМІРІВ ---");
            builder.AppendLine("#\tЧас, с\tCPU °C\tGPU °C\tCPU %\tGPU %\tRAM %");

            AppendHistory(builder, stats, delegate (StringBuilder target, int index, int seconds, int cpuTemp, int gpuTemp, int cpuLoad, int gpuLoad, int ramLoad)
            {
                target.Append(index.ToString(CultureInfo.InvariantCulture)).Append('\t')
                    .Append(seconds.ToString(CultureInfo.InvariantCulture)).Append('\t')
                    .Append(cpuTemp.ToString(CultureInfo.InvariantCulture)).Append('\t')
                    .Append(gpuTemp.ToString(CultureInfo.InvariantCulture)).Append('\t')
                    .Append(cpuLoad.ToString(CultureInfo.InvariantCulture)).Append('\t')
                    .Append(gpuLoad.ToString(CultureInfo.InvariantCulture)).Append('\t')
                    .Append(ramLoad.ToString(CultureInfo.InvariantCulture)).AppendLine();
            });

            return builder.ToString();
        }

        public static string SuggestFileName(DateTime generatedAt)
        {
            return "session_report_" +
                generatedAt.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) +
                ".csv";
        }

        private static void AppendCsvRow(StringBuilder builder, string name, string value)
        {
            builder.Append(name).Append(CsvSeparator).Append(value).AppendLine();
        }

        private static void AppendHistory(
            StringBuilder builder,
            SessionStats stats,
            Action<StringBuilder, int, int, int, int, int, int, int> appendRow)
        {
            IReadOnlyList<int> cpuTemperatures = stats.CpuTemperatureHistory;
            IReadOnlyList<int> gpuTemperatures = stats.GpuTemperatureHistory;
            IReadOnlyList<LoadSample> loads = stats.LoadHistory;

            int count = Math.Min(cpuTemperatures.Count, Math.Min(gpuTemperatures.Count, loads.Count));
            int cpuOffset = cpuTemperatures.Count - count;
            int gpuOffset = gpuTemperatures.Count - count;
            int loadOffset = loads.Count - count;
            int elapsedSeconds = stats.ElapsedSeconds;

            for (int i = 0; i < count; i++)
            {
                int seconds = Math.Max(0, elapsedSeconds - (count - 1 - i));
                LoadSample load = loads[loadOffset + i];
                appendRow(
                    builder,
                    i,
                    seconds,
                    cpuTemperatures[cpuOffset + i],
                    gpuTemperatures[gpuOffset + i],
                    load.CpuLoad,
                    load.GpuLoad,
                    load.RamLoad);
            }
        }

        private static string FormatDuration(TimeSpan elapsed)
        {
            if (elapsed < TimeSpan.Zero)
            {
                elapsed = TimeSpan.Zero;
            }

            int hours = (int)elapsed.TotalHours;
            return hours > 0
                ? hours.ToString("00", CultureInfo.InvariantCulture) + elapsed.ToString(@"\:mm\:ss", CultureInfo.InvariantCulture)
                : elapsed.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
        }

        private static string FormatNumber(double value)
        {
            return value.ToString("0.0", CultureInfo.InvariantCulture);
        }
    }
}

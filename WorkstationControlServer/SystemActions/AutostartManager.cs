using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using WorkstationControlServer.Core;

namespace WorkstationControlServer.SystemActions
{
    // Автозапуск через Планировщик Windows.
    //
    // HKCU\Run не підходить: застосунок вимагає прав адміністратора
    // (app.manifest, requireAdministrator), а записи в Run запускаються
    // зі звичайними правами і UAC щоразу питав би підтвердження.
    // Задача з /RL HIGHEST стартує одразу підвищеною.
    public static class AutostartManager
    {
        public const string TaskName = "WorkstationControlServer";

        private const int TimeoutMs = 15000;

        public static bool IsEnabled()
        {
            List<string> output;
            int exitCode = Run(
                new[]
                {
                    "/Query",
                    "/TN", TaskName
                },
                out output);

            return exitCode == 0;
        }

        public static bool Enable(out string message)
        {
            string exePath = Environment.ProcessPath ?? string.Empty;
            if (string.IsNullOrEmpty(exePath))
            {
                message = "не вдалося визначити шлях до exe";
                return false;
            }

            // /TR приймає командний рядок, тому шлях у лапках: інакше пробіли
            // в "Program Files" розріжуть команду на аргументи.
            string taskRun = "\"" + exePath + "\"";

            List<string> output;
            int exitCode = Run(
                new[]
                {
                    "/Create",
                    "/TN", TaskName,
                    "/TR", taskRun,
                    "/SC", "ONLOGON",
                    "/RL", "HIGHEST",
                    "/F"
                },
                out output);

            if (exitCode != 0)
            {
                message = "schtasks /Create код " + exitCode.ToString(CultureInfo.InvariantCulture)
                    + ": " + string.Join(" ", output);
                return false;
            }

            message = "автозапуск увімкнено";
            return true;
        }

        public static bool Disable(out string message)
        {
            List<string> output;
            int exitCode = Run(
                new[]
                {
                    "/Delete",
                    "/TN", TaskName,
                    "/F"
                },
                out output);

            if (exitCode != 0)
            {
                message = "schtasks /Delete код " + exitCode.ToString(CultureInfo.InvariantCulture)
                    + ": " + string.Join(" ", output);
                return false;
            }

            message = "автозапуск вимкнено";
            return true;
        }

        private static int Run(string[] arguments, out List<string> output)
        {
            output = new List<string>();

            ProcessStartInfo startInfo = new ProcessStartInfo();
            startInfo.FileName = "schtasks.exe";
            startInfo.UseShellExecute = false;
            startInfo.CreateNoWindow = true;
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;

            for (int i = 0; i < arguments.Length; i++)
            {
                startInfo.ArgumentList.Add(arguments[i]);
            }

            try
            {
                using (Process process = Process.Start(startInfo))
                {
                    if (process == null)
                    {
                        output.Add("schtasks не запустився");
                        return -1;
                    }

                    string standardOutput = process.StandardOutput.ReadToEnd();
                    string standardError = process.StandardError.ReadToEnd();

                    if (!process.WaitForExit(TimeoutMs))
                    {
                        output.Add("schtasks не завершився за " +
                            TimeoutMs.ToString(CultureInfo.InvariantCulture) + " мс");
                        return -1;
                    }

                    if (!string.IsNullOrWhiteSpace(standardOutput))
                    {
                        output.AddRange(SplitLines(standardOutput));
                    }

                    if (!string.IsNullOrWhiteSpace(standardError))
                    {
                        output.AddRange(SplitLines(standardError));
                    }

                    return process.ExitCode;
                }
            }
            catch (Exception ex)
            {
                Log.Error("виклику schtasks", ex);
                output.Add(ex.Message);
                return -1;
            }
        }

        private static List<string> SplitLines(string text)
        {
            List<string> lines = new List<string>();
            string[] parts = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string trimmed = parts[i].Trim();
                if (trimmed.Length > 0)
                {
                    lines.Add(trimmed);
                }
            }

            return lines;
        }
    }
}

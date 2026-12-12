using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using WorkstationControlServer.Audio;
using WorkstationControlServer.Core;
using WorkstationControlServer.Models;
using WorkstationControlServer.ProcessManagement;
using WorkstationControlServer.Sensors;
using WorkstationControlServer.Statistics;
using WorkstationControlServer.StressTest;

namespace WorkstationControlServer.Communication
{
    public enum EspCommandType
    {
        Hello,
        Pong,
        Page,
        Volume,
        Mute,
        MicMute,
        AppVolume,
        AppMute,
        Media,
        Brightness,
        System,
        StressStart,
        StressStop,
        SessionReset
    }

    public sealed class EspCommand
    {
        public EspCommandType Type { get; init; }
        public string Action { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public int Value { get; init; }
        public bool Flag { get; init; }
    }

    // Один JSON-об'єкт на рядок, UTF-8. PC->ESP використовує поле "t", ESP->PC — "c".
    public static class Protocol
    {
        public const int Version = 1;
        public const int MaxLineBytes = 1024;

        // Сирі байти обкладинки на один шматок. base64 дає 684 символи,
        // разом із полями рядок укладається в MaxLineBytes з запасом.
        public const int ArtChunkBytes = 512;

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public static string Hello()
        {
            return JsonSerializer.Serialize(new { t = "hello", proto = Version }, JsonOptions);
        }

        public static string Ping()
        {
            return JsonSerializer.Serialize(new { t = "ping" }, JsonOptions);
        }

        public static string Error(string message)
        {
            return JsonSerializer.Serialize(new { t = "err", m = CutUtf8(message, 160) }, JsonOptions);
        }

        public static string Telemetry(TelemetryData data)
        {
            return Telemetry(data, string.Empty);
        }

        // time — "HH:mm" для годинника в статус-барі плати. Порожній рядок
        // означає "годинник не передаємо", тоді ESP показує свій локальний.
        //
        // cpu.p і gpu.p — потужність у ватах; -1 (або null) означає, що
        // датчика немає (ноутбук, iGPU) і ESP не показує блок ват.
        public static string Telemetry(TelemetryData data, string time)
        {
            object? cpuPower = data.CpuPowerWatts >= 0 ? data.CpuPowerWatts : (object?)null;
            object? gpuPower = data.GpuPowerWatts >= 0 ? data.GpuPowerWatts : (object?)null;

            object result = new
            {
                t = "tele",
                time = CutUtf8(time, 8),
                cpu = new
                {
                    temp = data.CpuTemperature,
                    load = data.CpuLoad,
                    clk = data.CpuClock,
                    p = cpuPower
                },
                gpu = new
                {
                    temp = data.GpuTemperature,
                    load = data.GpuLoad,
                    clk = data.GpuClock,
                    est = data.GpuTempIsEstimated ? 1 : 0,
                    p = gpuPower
                },
                ram = new
                {
                    pct = data.RamUsagePercent,
                    used = Math.Round(data.RamUsedGB, 1),
                    total = Math.Round(data.RamTotalGB, 1),
                    mts = data.RamSpeedMts
                }
            };

            return JsonSerializer.Serialize(result, JsonOptions);
        }

        // Пакет для вкладок «Стрес» і «Сеанс»: поточні навантаження,
        // пікові значення та ковзне середнє за сеанс. Надсилається раз
        // на секунду (у межах 500–1000 мс із плану).
        public static string StressTelemetry(
            TelemetryData data,
            SessionStats stats,
            string stressStatus,
            int sessionSeconds,
            string time = "")
        {
            if (data == null)
            {
                throw new ArgumentNullException(nameof(data));
            }

            if (stats == null)
            {
                throw new ArgumentNullException(nameof(stats));
            }

            string status = CutUtf8(stressStatus, 32);
            bool active = status.Length > 0 &&
                !string.Equals(status, StressManager.StatusNone, StringComparison.OrdinalIgnoreCase);

            // Пакет "stress" замінює звичайний "tele" на вкладках тестів і
            // сеансу, тому містить усі поля TelemetryView. Інакше прошивка
            // затирала б RAM %, частоти, потужність і годинник нулями.
            object? cpuPower = data.CpuPowerWatts >= 0 ? data.CpuPowerWatts : (object?)null;
            object? gpuPower = data.GpuPowerWatts >= 0 ? data.GpuPowerWatts : (object?)null;

            object result = new
            {
                t = "stress",
                time = CutUtf8(time, 8),
                cpu_load = Math.Clamp(data.CpuLoad, 0, 100),
                cpu_temp = Math.Max(0, data.CpuTemperature),
                cpu_clk = Math.Max(0, data.CpuClock),
                cpu_p = cpuPower,
                gpu_load = Math.Clamp(data.GpuLoad, 0, 100),
                gpu_temp = Math.Max(0, data.GpuTemperature),
                gpu_clk = Math.Max(0, data.GpuClock),
                gpu_est = data.GpuTempIsEstimated ? 1 : 0,
                gpu_p = gpuPower,
                ram_used = Math.Round(Math.Max(0.0, data.RamUsedGB), 1),
                ram_total = Math.Round(Math.Max(0.0, data.RamTotalGB), 1),
                ram_pct = Math.Clamp(data.RamUsagePercent, 0, 100),
                ram_mts = Math.Max(0, data.RamSpeedMts),
                stress_active = active ? 1 : 0,
                stress = status,
                session_sec = Math.Max(0, sessionSeconds),
                max_cpu_temp = stats.MaxCpuTemperature,
                max_gpu_temp = stats.MaxGpuTemperature,
                avg_cpu_load = Math.Round(stats.AvgCpuLoad, 1),
                avg_gpu_load = Math.Round(stats.AvgGpuLoad, 1)
            };

            return JsonSerializer.Serialize(result, JsonOptions);
        }

        public static string Network(
            string appName,
            string ip,
            int ping,
            string country,
            double downloadMBps,
            double uploadMBps)
        {
            string app = appName == NetworkMonitor.NoActiveApp ? string.Empty : CutUtf8(appName, 40);
            string address = ip == "-" ? string.Empty : CutUtf8(ip, 48);
            string countryName = country == "-" ? string.Empty : CutUtf8(country, 32);

            return JsonSerializer.Serialize(new
            {
                t = "net",
                app,
                ip = address,
                ping,
                country = countryName,
                dl = Math.Round(downloadMBps, 1),
                ul = Math.Round(uploadMBps, 1)
            }, JsonOptions);
        }

        public static string Volume(int volume, bool isMuted, bool isMicMuted)
        {
            return JsonSerializer.Serialize(new
            {
                t = "vol",
                v = Math.Clamp(volume, 0, 100),
                m = isMuted ? 1 : 0,
                mic = isMicMuted ? 1 : 0
            }, JsonOptions);
        }

        public static string Apps(List<AudioSessionInfo> sessions)
        {
            List<object> list = new List<object>();
            for (int i = 0; i < sessions.Count && i < 8; i++)
            {
                AudioSessionInfo session = sessions[i];
                list.Add(new
                {
                    n = CutUtf8(session.ProcessName, 40),
                    v = Math.Clamp((int)Math.Round(session.Volume), 0, 100),
                    m = session.IsMuted ? 1 : 0
                });
            }

            return JsonSerializer.Serialize(new { t = "apps", list }, JsonOptions);
        }

        public static string Media(TrackState track)
        {
            return Media(track, 0);
        }

        // art — номер вже відправленої обкладинки. 0 означає "обкладинки немає".
        // ESP показує зображення лише тоді, коли прийняв його повністю
        // і номер збігається з полем art у повідомленні media.
        public static string Media(TrackState track, int artId)
        {
            return JsonSerializer.Serialize(new
            {
                t = "media",
                title = CutUtf8(track.Title, 200),
                artist = CutUtf8(track.Artist, 120),
                play = track.IsPlaying ? 1 : 0,
                art = artId > 0 ? artId : 0
            }, JsonOptions);
        }

        // Заголовок обкладинки: id, розміри. w = 0 і h = 0 означають
        // "обкладинки немає, прибрати з екрана".
        public static string ArtBegin(int id, int width, int height)
        {
            return JsonSerializer.Serialize(new
            {
                t = "art_begin",
                id = id > 0 ? id : 0,
                w = Math.Max(0, width),
                h = Math.Max(0, height)
            }, JsonOptions);
        }

        // Шматок обкладинки: i — індекс з нуля, n — усього шматків.
        public static string ArtChunk(int id, int index, int total, byte[] payload, int offset, int count)
        {
            string data = Convert.ToBase64String(payload, offset, count);
            return JsonSerializer.Serialize(new
            {
                t = "art",
                id = id > 0 ? id : 0,
                i = index,
                n = total,
                d = data
            }, JsonOptions);
        }

        public static string Processes(List<ProcessInfo> processes)
        {
            List<object> list = new List<object>();
            for (int i = 0; i < processes.Count && i < 5; i++)
            {
                ProcessInfo process = processes[i];
                list.Add(new
                {
                    n = CutUtf8(process.Name, 40),
                    mb = process.RamBytes / 1024 / 1024
                });
            }

            return JsonSerializer.Serialize(new { t = "procs", list }, JsonOptions);
        }

        // Порожній рядок означає "ігнорувати", непорожній error — привід надіслати "err".
        public static bool TryParseCommand(string line, out EspCommand? command, out string error)
        {
            command = null;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(line))
            {
                return false;
            }

            if (Encoding.UTF8.GetByteCount(line) > MaxLineBytes)
            {
                error = "line too long";
                return false;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                error = "bad json";
                return false;
            }

            using (document)
            {
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    error = "not object";
                    return false;
                }

                if (!TryGetString(root, "c", out string commandName) || commandName.Length == 0)
                {
                    // Новий формат команд від ESP32: {"cmd":"stress_start",...}.
                    // Старий "c" підтримуємо паралельно, доки прошивка не
                    // перейде на cmd повністю.
                    if (!TryGetString(root, "cmd", out commandName) || commandName.Length == 0)
                    {
                        error = "missing c";
                        return false;
                    }
                }

                switch (commandName)
                {
                    case "hello":
                        command = new EspCommand { Type = EspCommandType.Hello };
                        return true;

                    case "pong":
                        command = new EspCommand { Type = EspCommandType.Pong };
                        return true;

                    case "page":
                        if (!TryGetString(root, "p", out string page))
                        {
                            error = "missing p";
                            return false;
                        }

                        page = page.Trim().ToLowerInvariant();
                        if (!ServerCore.IsValidPage(page))
                        {
                            error = "bad page";
                            return false;
                        }

                        command = new EspCommand { Type = EspCommandType.Page, Action = page };
                        return true;

                    case "vol":
                        if (!TryGetInt(root, "v", out int volume) || volume < 0 || volume > 100)
                        {
                            error = "bad volume";
                            return false;
                        }

                        command = new EspCommand { Type = EspCommandType.Volume, Value = volume };
                        return true;

                    case "mute":
                    case "micmute":
                        if (!TryGetInt(root, "m", out int mute) || (mute != 0 && mute != 1))
                        {
                            error = "bad mute";
                            return false;
                        }

                        command = new EspCommand
                        {
                            Type = commandName == "mute" ? EspCommandType.Mute : EspCommandType.MicMute,
                            Flag = mute == 1
                        };
                        return true;

                    case "app_vol":
                        if (!TryGetAppName(root, out string appName))
                        {
                            error = "bad app name";
                            return false;
                        }

                        if (!TryGetInt(root, "v", out int appVolume) || appVolume < 0 || appVolume > 100)
                        {
                            error = "bad volume";
                            return false;
                        }

                        command = new EspCommand
                        {
                            Type = EspCommandType.AppVolume,
                            Name = appName,
                            Value = appVolume
                        };
                        return true;

                    case "app_mute":
                        if (!TryGetAppName(root, out string muteAppName))
                        {
                            error = "bad app name";
                            return false;
                        }

                        if (!TryGetInt(root, "m", out int appMute) || (appMute != 0 && appMute != 1))
                        {
                            error = "bad mute";
                            return false;
                        }

                        command = new EspCommand
                        {
                            Type = EspCommandType.AppMute,
                            Name = muteAppName,
                            Flag = appMute == 1
                        };
                        return true;

                    case "media":
                        if (!TryGetString(root, "a", out string action) ||
                            (action != "prev" && action != "next" && action != "toggle"))
                        {
                            error = "bad media action";
                            return false;
                        }

                        command = new EspCommand { Type = EspCommandType.Media, Action = action };
                        return true;

                    case "bright":
                        if (!TryGetInt(root, "v", out int brightness) || brightness < 0 || brightness > 100)
                        {
                            error = "bad brightness";
                            return false;
                        }

                        command = new EspCommand { Type = EspCommandType.Brightness, Value = brightness };
                        return true;

                    case "sys":
                        if (!TryGetString(root, "a", out string systemAction) ||
                            (systemAction != "lock" && systemAction != "screenoff" &&
                             systemAction != "sleep" && systemAction != "shutdown"))
                        {
                            error = "bad system action";
                            return false;
                        }

                        command = new EspCommand { Type = EspCommandType.System, Action = systemAction };
                        return true;

                    case "stress_start":
                        if (!TryGetString(root, "target", out string stressTarget) || stressTarget.Length == 0)
                        {
                            error = "missing target";
                            return false;
                        }

                        stressTarget = stressTarget.Trim().ToUpperInvariant();
                        if (stressTarget != StressManager.TargetCpu &&
                            stressTarget != StressManager.TargetGpu &&
                            stressTarget != StressManager.TargetRam &&
                            stressTarget != StressManager.TargetAll)
                        {
                            error = "bad stress target";
                            return false;
                        }

                        command = new EspCommand { Type = EspCommandType.StressStart, Action = stressTarget };
                        return true;

                    case "stress_stop":
                        // target необов'язковий: без нього зупиняємо все,
                        // з ним - лише названий тест (перемикач на ESP).
                        if (root.TryGetProperty("target", out JsonElement stopTarget))
                        {
                            if (stopTarget.ValueKind != JsonValueKind.String)
                            {
                                error = "bad stress target";
                                return false;
                            }

                            string stopName = (stopTarget.GetString() ?? string.Empty).Trim().ToUpperInvariant();
                            if (stopName != StressManager.TargetCpu &&
                                stopName != StressManager.TargetGpu &&
                                stopName != StressManager.TargetRam &&
                                stopName != StressManager.TargetAll)
                            {
                                error = "bad stress target";
                                return false;
                            }

                            command = new EspCommand { Type = EspCommandType.StressStop, Action = stopName };
                        }
                        else
                        {
                            command = new EspCommand { Type = EspCommandType.StressStop };
                        }

                        return true;

                    case "session_reset":
                        command = new EspCommand { Type = EspCommandType.SessionReset };
                        return true;

                    default:
                        error = "unknown command";
                        return false;
                }
            }
        }

        private static bool TryGetString(JsonElement root, string property, out string value)
        {
            value = string.Empty;
            if (!root.TryGetProperty(property, out JsonElement element) ||
                element.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            value = element.GetString() ?? string.Empty;
            return true;
        }

        private static bool TryGetInt(JsonElement root, string property, out int value)
        {
            value = 0;
            return root.TryGetProperty(property, out JsonElement element) &&
                element.ValueKind == JsonValueKind.Number &&
                element.TryGetInt32(out value);
        }

        private static bool TryGetAppName(JsonElement root, out string name)
        {
            if (!TryGetString(root, "n", out name))
            {
                return false;
            }

            name = name.Trim();
            return name.Length > 0 && name.Length <= 64;
        }

        private static string CutUtf8(string? text, int maxBytes)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
            {
                return text;
            }

            int length = text.Length;
            // AsSpan замість Substring: підрахунок байтів без алокації
            // проміжних рядків на кожній ітерації циклу.
            while (length > 0 && Encoding.UTF8.GetByteCount(text.AsSpan(0, length)) > maxBytes)
            {
                length--;
            }

            // Якщо останній символ — високий сурогат (перша половина
            // сурогатної пари), пара розірвана: відкидаємо її.
            if (length > 0 && char.IsHighSurrogate(text[length - 1]))
            {
                length--;
            }

            return text.Substring(0, length);
        }
    }
}
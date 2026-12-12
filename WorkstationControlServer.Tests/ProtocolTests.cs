using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using WorkstationControlServer.Audio;
using WorkstationControlServer.Communication;
using WorkstationControlServer.Models;
using WorkstationControlServer.ProcessManagement;
using WorkstationControlServer.Sensors;
using WorkstationControlServer.Statistics;
using Xunit;

namespace WorkstationControlServer.Tests
{
    public class ProtocolTests
    {
        [Fact]
        public void ParsesHelloAndPong()
        {
            Assert.True(Protocol.TryParseCommand("{\"c\":\"hello\",\"fw\":\"0.1.0\",\"proto\":1}", out EspCommand? hello, out _));
            Assert.NotNull(hello);
            Assert.Equal(EspCommandType.Hello, hello!.Type);

            Assert.True(Protocol.TryParseCommand("{\"c\":\"pong\"}", out EspCommand? pong, out _));
            Assert.NotNull(pong);
            Assert.Equal(EspCommandType.Pong, pong!.Type);
        }

        [Theory]
        [InlineData("dashboard")]
        [InlineData("audio")]
        [InlineData("media")]
        [InlineData("system")]
        [InlineData("stress")]
        [InlineData("session")]
        [InlineData("all")]
        [InlineData("none")]
        public void ParsesEveryValidPage(string page)
        {
            string line = "{\"c\":\"page\",\"p\":\"" + page + "\"}";
            Assert.True(Protocol.TryParseCommand(line, out EspCommand? command, out _));
            Assert.NotNull(command);
            Assert.Equal(EspCommandType.Page, command!.Type);
            Assert.Equal(page, command.Action);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(55)]
        [InlineData(100)]
        public void ParsesVolumeInRange(int volume)
        {
            string line = "{\"c\":\"vol\",\"v\":" + volume + "}";
            Assert.True(Protocol.TryParseCommand(line, out EspCommand? command, out _));
            Assert.NotNull(command);
            Assert.Equal(EspCommandType.Volume, command!.Type);
            Assert.Equal(volume, command.Value);
        }

        [Fact]
        public void ParsesMuteAndMicMute()
        {
            Assert.True(Protocol.TryParseCommand("{\"c\":\"mute\",\"m\":1}", out EspCommand? mute, out _));
            Assert.NotNull(mute);
            Assert.Equal(EspCommandType.Mute, mute!.Type);
            Assert.True(mute.Flag);

            Assert.True(Protocol.TryParseCommand("{\"c\":\"micmute\",\"m\":0}", out EspCommand? mic, out _));
            Assert.NotNull(mic);
            Assert.Equal(EspCommandType.MicMute, mic!.Type);
            Assert.False(mic.Flag);
        }

        [Fact]
        public void ParsesAppCommands()
        {
            Assert.True(Protocol.TryParseCommand("{\"c\":\"app_vol\",\"n\":\"chrome\",\"v\":50}", out EspCommand? volume, out _));
            Assert.NotNull(volume);
            Assert.Equal(EspCommandType.AppVolume, volume!.Type);
            Assert.Equal("chrome", volume.Name);
            Assert.Equal(50, volume.Value);

            Assert.True(Protocol.TryParseCommand("{\"c\":\"app_mute\",\"n\":\"chrome\",\"m\":1}", out EspCommand? mute, out _));
            Assert.NotNull(mute);
            Assert.Equal(EspCommandType.AppMute, mute!.Type);
            Assert.True(mute.Flag);
        }

        [Theory]
        [InlineData("prev")]
        [InlineData("next")]
        [InlineData("toggle")]
        public void ParsesMediaActions(string action)
        {
            string line = "{\"c\":\"media\",\"a\":\"" + action + "\"}";
            Assert.True(Protocol.TryParseCommand(line, out EspCommand? command, out _));
            Assert.NotNull(command);
            Assert.Equal(EspCommandType.Media, command!.Type);
            Assert.Equal(action, command.Action);
        }

        [Theory]
        [InlineData("lock")]
        [InlineData("screenoff")]
        [InlineData("sleep")]
        [InlineData("shutdown")]
        public void ParsesSystemActions(string action)
        {
            string line = "{\"c\":\"sys\",\"a\":\"" + action + "\"}";
            Assert.True(Protocol.TryParseCommand(line, out EspCommand? command, out _));
            Assert.NotNull(command);
            Assert.Equal(EspCommandType.System, command!.Type);
            Assert.Equal(action, command.Action);
        }

        [Fact]
        public void ParsesBrightness()
        {
            Assert.True(Protocol.TryParseCommand("{\"c\":\"bright\",\"v\":70}", out EspCommand? command, out _));
            Assert.NotNull(command);
            Assert.Equal(EspCommandType.Brightness, command!.Type);
            Assert.Equal(70, command.Value);
        }

        [Theory]
        [InlineData("cpu", "CPU")]
        [InlineData("GPU", "GPU")]
        [InlineData(" ram ", "RAM")]
        [InlineData("all", "ALL")]
        public void ParsesStressStartWithTarget(string target, string expected)
        {
            string line = "{\"cmd\":\"stress_start\",\"target\":\"" + target + "\"}";
            Assert.True(Protocol.TryParseCommand(line, out EspCommand? command, out _));
            Assert.NotNull(command);
            Assert.Equal(EspCommandType.StressStart, command!.Type);
            Assert.Equal(expected, command.Action);
        }

        [Fact]
        public void ParsesStressStopAndSessionReset()
        {
            Assert.True(Protocol.TryParseCommand("{\"cmd\":\"stress_stop\"}", out EspCommand? stop, out _));
            Assert.NotNull(stop);
            Assert.Equal(EspCommandType.StressStop, stop!.Type);
            Assert.Equal(string.Empty, stop.Action);

            Assert.True(Protocol.TryParseCommand("{\"cmd\":\"stress_stop\",\"target\":\"gpu\"}", out EspCommand? stopGpu, out _));
            Assert.NotNull(stopGpu);
            Assert.Equal(EspCommandType.StressStop, stopGpu!.Type);
            Assert.Equal("GPU", stopGpu.Action);

            Assert.True(Protocol.TryParseCommand("{\"cmd\":\"session_reset\"}", out EspCommand? reset, out _));
            Assert.NotNull(reset);
            Assert.Equal(EspCommandType.SessionReset, reset!.Type);
        }

        [Fact]
        public void StressTelemetryCarriesSessionFields()
        {
            SessionStats stats = new SessionStats();
            TelemetryData data = new TelemetryData
            {
                CpuLoad = 75,
                CpuTemperature = 70,
                CpuClock = 4200,
                CpuPowerWatts = 65,
                GpuLoad = 50,
                GpuTemperature = 65,
                GpuClock = 1800,
                GpuPowerWatts = -1,
                GpuTempIsEstimated = true,
                RamUsedGB = 12.34,
                RamTotalGB = 32.0,
                RamUsagePercent = 39,
                RamSpeedMts = 6400
            };

            stats.Update(data);
            stats.Update(new TelemetryData
            {
                CpuLoad = 45,
                CpuTemperature = 88,
                GpuLoad = 30,
                GpuTemperature = 79,
                RamUsedGB = 10.0,
                RamTotalGB = 32.0
            });

            string line = Protocol.StressTelemetry(data, stats, "CPU+GPU", 95, "12:34");
            AssertValidLine(line);

            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            Assert.Equal("stress", root.GetProperty("t").GetString());
            Assert.Equal("12:34", root.GetProperty("time").GetString());
            Assert.Equal(75, root.GetProperty("cpu_load").GetInt32());
            Assert.Equal(70, root.GetProperty("cpu_temp").GetInt32());
            Assert.Equal(4200, root.GetProperty("cpu_clk").GetInt32());
            Assert.Equal(65, root.GetProperty("cpu_p").GetInt32());
            Assert.Equal(50, root.GetProperty("gpu_load").GetInt32());
            Assert.Equal(65, root.GetProperty("gpu_temp").GetInt32());
            Assert.Equal(1800, root.GetProperty("gpu_clk").GetInt32());
            Assert.Equal(1, root.GetProperty("gpu_est").GetInt32());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("gpu_p").ValueKind);
            Assert.Equal(12.3, root.GetProperty("ram_used").GetDouble(), 1);
            Assert.Equal(32.0, root.GetProperty("ram_total").GetDouble(), 1);
            Assert.Equal(39, root.GetProperty("ram_pct").GetInt32());
            Assert.Equal(6400, root.GetProperty("ram_mts").GetInt32());
            Assert.Equal(1, root.GetProperty("stress_active").GetInt32());
            Assert.Equal("CPU+GPU", root.GetProperty("stress").GetString());
            Assert.Equal(95, root.GetProperty("session_sec").GetInt32());
            Assert.Equal(88, root.GetProperty("max_cpu_temp").GetInt32());
            Assert.Equal(79, root.GetProperty("max_gpu_temp").GetInt32());
            Assert.Equal(60.0, root.GetProperty("avg_cpu_load").GetDouble(), 1);
            Assert.Equal(40.0, root.GetProperty("avg_gpu_load").GetDouble(), 1);
        }

        [Fact]
        public void StressTelemetryMarksInactiveSession()
        {
            SessionStats stats = new SessionStats();
            string line = Protocol.StressTelemetry(new TelemetryData(), stats, "NONE", 0);

            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            Assert.Equal(0, root.GetProperty("stress_active").GetInt32());
            Assert.Equal("NONE", root.GetProperty("stress").GetString());
            Assert.Equal(0, root.GetProperty("session_sec").GetInt32());
        }

        [Theory]
        [InlineData("{\"c\":\"vol\",\"v\":101}", "bad volume")]
        [InlineData("{\"c\":\"vol\",\"v\":-1}", "bad volume")]
        [InlineData("{\"c\":\"vol\",\"v\":50.5}", "bad volume")]
        [InlineData("{\"c\":\"mute\",\"m\":2}", "bad mute")]
        [InlineData("{\"c\":\"micmute\",\"m\":-1}", "bad mute")]
        [InlineData("{\"c\":\"page\",\"p\":\"nope\"}", "bad page")]
        [InlineData("{\"c\":\"page\",\"p\":\"\"}", "bad page")]
        [InlineData("{\"c\":\"app_vol\",\"n\":\"\",\"v\":50}", "bad app name")]
        [InlineData("{\"c\":\"app_vol\",\"n\":\"chrome\",\"v\":101}", "bad volume")]
        [InlineData("{\"c\":\"app_mute\",\"n\":\"chrome\",\"m\":2}", "bad mute")]
        [InlineData("{\"c\":\"media\",\"a\":\"stop\"}", "bad media action")]
        [InlineData("{\"c\":\"bright\",\"v\":101}", "bad brightness")]
        [InlineData("{\"c\":\"sys\",\"a\":\"reboot\"}", "bad system action")]
        [InlineData("{\"cmd\":\"stress_start\"}", "missing target")]
        [InlineData("{\"cmd\":\"stress_start\",\"target\":\"disk\"}", "bad stress target")]
        [InlineData("{\"cmd\":\"stress_stop\",\"target\":\"disk\"}", "bad stress target")]
        [InlineData("{\"cmd\":\"stress_stop\",\"target\":5}", "bad stress target")]
        [InlineData("{\"cmd\":\"wat\"}", "unknown command")]
        [InlineData("{\"c\":\"wat\"}", "unknown command")]
        [InlineData("{\"x\":1}", "missing c")]
        [InlineData("not json", "bad json")]
        [InlineData("[]", "not object")]
        public void RejectsBadCommandsWithError(string line, string expectedError)
        {
            Assert.False(Protocol.TryParseCommand(line, out EspCommand? command, out string error));
            Assert.Null(command);
            Assert.Equal(expectedError, error);
        }

        [Fact]
        public void IgnoresEmptyLines()
        {
            Assert.False(Protocol.TryParseCommand("", out EspCommand? command, out string error));
            Assert.Null(command);
            Assert.Equal(string.Empty, error);

            Assert.False(Protocol.TryParseCommand("   ", out command, out error));
            Assert.Null(command);
            Assert.Equal(string.Empty, error);
        }

        [Fact]
        public void RejectsTooLongLine()
        {
            string line = "{\"c\":\"raw\",\"d\":\"" + new string('a', Protocol.MaxLineBytes) + "\"}";
            Assert.False(Protocol.TryParseCommand(line, out EspCommand? command, out string error));
            Assert.Null(command);
            Assert.Equal("line too long", error);
        }

        [Fact]
        public void RejectsTooLongAppName()
        {
            string name = new string('a', 65);
            string line = "{\"c\":\"app_vol\",\"n\":\"" + name + "\",\"v\":50}";
            Assert.False(Protocol.TryParseCommand(line, out _, out string error));
            Assert.Equal("bad app name", error);
        }

        [Fact]
        public void TelemetryUsesInvariantNumbers()
        {
            TelemetryData data = new TelemetryData
            {
                CpuTemperature = 55,
                CpuLoad = 12,
                CpuClock = 4200,
                GpuTemperature = 60,
                GpuLoad = 30,
                GpuClock = 1800,
                GpuTempIsEstimated = false,
                RamUsagePercent = 48,
                RamUsedGB = 15.2,
                RamTotalGB = 32,
                RamSpeedMts = 3200
            };

            string line = Protocol.Telemetry(data);
            AssertValidLine(line);

            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            Assert.Equal("tele", root.GetProperty("t").GetString());
            Assert.Equal(55, root.GetProperty("cpu").GetProperty("temp").GetInt32());
            Assert.Equal(15.2, root.GetProperty("ram").GetProperty("used").GetDouble(), 1);
            Assert.Equal(0, root.GetProperty("gpu").GetProperty("est").GetInt32());
            Assert.Contains("15.2", line);
        }

        [Fact]
        public void TelemetryCarriesPcTime()
        {
            TelemetryData data = new TelemetryData();
            string line = Protocol.Telemetry(data, "07:45");

            using JsonDocument document = JsonDocument.Parse(line);
            Assert.Equal("07:45", document.RootElement.GetProperty("time").GetString());

            // Без часу поле лишається порожнім рядком: прошивка тоді
            // показує власний локальний годинник.
            using JsonDocument empty = JsonDocument.Parse(Protocol.Telemetry(data));
            Assert.Equal(string.Empty, empty.RootElement.GetProperty("time").GetString());
        }

        [Fact]
        public void TelemetrySendsPowerOrNull()
        {
            // Датчика немає: -1 у моделі означає null у JSON, і ESP
            // не показує блок ват.
            TelemetryData noPower = new TelemetryData();
            using (JsonDocument document = JsonDocument.Parse(Protocol.Telemetry(noPower)))
            {
                JsonElement root = document.RootElement;
                Assert.Equal(JsonValueKind.Null, root.GetProperty("cpu").GetProperty("p").ValueKind);
                Assert.Equal(JsonValueKind.Null, root.GetProperty("gpu").GetProperty("p").ValueKind);
            }

            TelemetryData withPower = new TelemetryData { CpuPowerWatts = 65, GpuPowerWatts = 120 };
            using (JsonDocument document = JsonDocument.Parse(Protocol.Telemetry(withPower)))
            {
                JsonElement root = document.RootElement;
                Assert.Equal(65, root.GetProperty("cpu").GetProperty("p").GetInt32());
                Assert.Equal(120, root.GetProperty("gpu").GetProperty("p").GetInt32());
            }

            // Нуль ват трактуємо як наявний датчик (0 Вт — валідне значення
            // простою), а не як "немає".
            TelemetryData zero = new TelemetryData { CpuPowerWatts = 0 };
            using (JsonDocument document = JsonDocument.Parse(Protocol.Telemetry(zero)))
            {
                Assert.Equal(0, document.RootElement.GetProperty("cpu").GetProperty("p").GetInt32());
            }
        }

        [Fact]
        public void NetworkClearsPlaceholders()
        {
            string line = Protocol.Network("Немає активних програм", "-", -1, "-", 1.25, 0.34);
            AssertValidLine(line);

            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            Assert.Equal(string.Empty, root.GetProperty("app").GetString());
            Assert.Equal(string.Empty, root.GetProperty("ip").GetString());
            Assert.Equal(string.Empty, root.GetProperty("country").GetString());
            Assert.Equal(-1, root.GetProperty("ping").GetInt32());
        }

        [Fact]
        public void MediaTruncatesLongTextWithoutBreakingUtf8()
        {
            TrackState track = new TrackState(new string('ї', 300), new string('ж', 200), null, true);
            string line = Protocol.Media(track);
            AssertValidLine(line);

            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            string title = root.GetProperty("title").GetString()!;
            string artist = root.GetProperty("artist").GetString()!;

            Assert.InRange(Encoding.UTF8.GetByteCount(title), 1, 200);
            Assert.InRange(Encoding.UTF8.GetByteCount(artist), 1, 120);
            Assert.Equal(1, root.GetProperty("play").GetInt32());
        }

        [Fact]
        public void ErrorTruncatesMessage()
        {
            string line = Protocol.Error(new string('ї', 500));
            AssertValidLine(line);

            using JsonDocument document = JsonDocument.Parse(line);
            string message = document.RootElement.GetProperty("m").GetString()!;
            Assert.InRange(Encoding.UTF8.GetByteCount(message), 1, 160);
        }

        [Fact]
        public void AppsLimitsCountAndClampsValues()
        {
            List<AudioSessionInfo> sessions = new List<AudioSessionInfo>();
            for (int i = 0; i < 12; i++)
            {
                sessions.Add(new AudioSessionInfo
                {
                    ProcessName = new string('a', 100),
                    Volume = i % 2 == 0 ? 150F : -20F,
                    IsMuted = i % 2 == 1
                });
            }

            string line = Protocol.Apps(sessions);
            AssertValidLine(line);

            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement list = document.RootElement.GetProperty("list");
            Assert.Equal(8, list.GetArrayLength());

            foreach (JsonElement item in list.EnumerateArray())
            {
                Assert.InRange(item.GetProperty("v").GetInt32(), 0, 100);
                Assert.InRange(Encoding.UTF8.GetByteCount(item.GetProperty("n").GetString()!), 1, 40);
            }
        }

        [Fact]
        public void ProcessesLimitCount()
        {
            List<ProcessInfo> processes = new List<ProcessInfo>();
            for (int i = 0; i < 10; i++)
            {
                processes.Add(new ProcessInfo
                {
                    Name = new string('p', 100),
                    RamBytes = 812L * 1024 * 1024
                });
            }

            string line = Protocol.Processes(processes);
            AssertValidLine(line);

            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement list = document.RootElement.GetProperty("list");
            Assert.Equal(5, list.GetArrayLength());
            Assert.Equal(812, list[0].GetProperty("mb").GetInt64());
        }

        [Fact]
        public void VolumeClampsToRange()
        {
            using JsonDocument high = JsonDocument.Parse(Protocol.Volume(150, false, false));
            Assert.Equal(100, high.RootElement.GetProperty("v").GetInt32());

            using JsonDocument low = JsonDocument.Parse(Protocol.Volume(-5, true, true));
            Assert.Equal(0, low.RootElement.GetProperty("v").GetInt32());
            Assert.Equal(1, low.RootElement.GetProperty("m").GetInt32());
            Assert.Equal(1, low.RootElement.GetProperty("mic").GetInt32());
        }

        [Fact]
        public void HelloAndPingAreValid()
        {
            AssertValidLine(Protocol.Hello());
            AssertValidLine(Protocol.Ping());
            Assert.Contains("\"proto\":1", Protocol.Hello());
        }

        private static void AssertValidLine(string line)
        {
            Assert.False(string.IsNullOrWhiteSpace(line));
            Assert.InRange(Encoding.UTF8.GetByteCount(line), 2, Protocol.MaxLineBytes);

            using JsonDocument document = JsonDocument.Parse(line);
            Assert.Equal(JsonValueKind.Object, document.RootElement.ValueKind);
            Assert.True(document.RootElement.TryGetProperty("t", out _));
        }
    }
}
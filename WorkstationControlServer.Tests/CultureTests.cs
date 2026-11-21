using System.Globalization;
using System.Text.Json;
using WorkstationControlServer.Communication;
using WorkstationControlServer.Models;
using Xunit;

namespace WorkstationControlServer.Tests
{
    public class CultureTests
    {
        [Theory]
        [InlineData("uk-UA")]
        [InlineData("ru-RU")]
        public void ProtocolNumbersIgnoreCurrentCulture(string cultureName)
        {
            CultureInfo previousCulture = CultureInfo.CurrentCulture;
            CultureInfo previousUiCulture = CultureInfo.CurrentUICulture;
            CultureInfo culture = CultureInfo.GetCultureInfo(cultureName);

            try
            {
                CultureInfo.CurrentCulture = culture;
                CultureInfo.CurrentUICulture = culture;

                TelemetryData data = new TelemetryData
                {
                    RamUsedGB = 15.2,
                    RamTotalGB = 29.5
                };

                string line = Protocol.Telemetry(data);
                Assert.Contains("\"used\":15.2", line);
                Assert.Contains("\"total\":29.5", line);

                using (JsonDocument document = JsonDocument.Parse(line))
                {
                    JsonElement ram = document.RootElement.GetProperty("ram");
                    Assert.Equal(15.2, ram.GetProperty("used").GetDouble(), 1);
                    Assert.Equal(29.5, ram.GetProperty("total").GetDouble(), 1);
                }

                // Крапка в числі — це розбір JSON, а не помилка формату рядка
                Assert.False(Protocol.TryParseCommand("{\"c\":\"vol\",\"v\":29.5}", out _, out string error));
                Assert.Equal("bad volume", error);
            }
            finally
            {
                CultureInfo.CurrentCulture = previousCulture;
                CultureInfo.CurrentUICulture = previousUiCulture;
            }
        }
    }
}

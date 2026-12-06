using System.IO;
using WorkstationControlServer.Core;
using Xunit;

namespace WorkstationControlServer.Tests
{
    public class SettingsTests
    {
        private static string FilePath
        {
            get { return Path.Combine(AppContext.BaseDirectory, "settings.json"); }
        }

        [Fact]
        public void DefaultsAllowPowerCommands()
        {
            Assert.True(new Settings().AllowPowerCommands);
        }

        // Відсутній settings.json має створитися сам під час Load.
        [Fact]
        public void LoadCreatesFileWhenMissing()
        {
            if (File.Exists(FilePath))
            {
                File.Delete(FilePath);
            }

            Settings settings = Settings.Load();

            Assert.True(File.Exists(FilePath));
            Assert.True(settings.AllowPowerCommands);
            Assert.Contains("\"allowPowerCommands\": true", File.ReadAllText(FilePath));

            // Значення переживають повторне читання файлу.
            Settings reloaded = Settings.Load();
            Assert.Equal(settings.Baud, reloaded.Baud);
            Assert.True(reloaded.AllowPowerCommands);
        }
    }
}

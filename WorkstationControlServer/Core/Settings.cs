using System;
using System.IO;
using System.Text.Json;

namespace WorkstationControlServer.Core
{
    public class Settings
    {
        public string Port { get; set; } = string.Empty;
        public int Baud { get; set; } = 921600;
        public bool AllowPowerCommands { get; set; }
        public bool AutoSwitchGameProfile { get; set; } = true;

        // Закриття вікна ховає програму в трей. Вихід — лише з меню трею.
        public bool CloseToTray { get; set; } = true;

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };

        private static string FilePath
        {
            get { return Path.Combine(AppContext.BaseDirectory, "settings.json"); }
        }

        public static Settings Load()
        {
            try
            {
                string path = FilePath;
                if (File.Exists(path))
                {
                    return JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), JsonOptions)
                        ?? new Settings();
                }
            }
            catch (Exception ex)
            {
                Log.Error("читання settings.json", ex);
            }

            return new Settings();
        }
    }
}

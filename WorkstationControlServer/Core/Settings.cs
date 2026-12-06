using System;
using System.IO;
using System.Text.Json;

namespace WorkstationControlServer.Core
{
    public class Settings
    {
        public string Port { get; set; } = string.Empty;
        public int Baud { get; set; } = 921600;
        public bool AllowPowerCommands { get; set; } = true;

        // Закриття вікна ховає програму в трей. Вихід — лише з меню трею.
        public bool CloseToTray { get; set; } = true;

        // CamelCase, як у наявному settings.json: інакше Save() змінив би
        // регістр ключів у файлі користувача.
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true
        };

        private static string FilePath
        {
            get { return Path.Combine(AppContext.BaseDirectory, "settings.json"); }
        }

        public static Settings Load()
        {
            string path = FilePath;

            if (!File.Exists(path))
            {
                // Перший запуск: файл створюється сам, поруч із .exe.
                Settings created = new Settings();
                created.Save();
                return created;
            }

            try
            {
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), JsonOptions)
                    ?? new Settings();
            }
            catch (Exception ex)
            {
                // Пошкоджений файл лишаємо як є: перезапис стер би
                // ручні правки. Працюємо на значеннях за замовчуванням.
                Log.Error("читання settings.json", ex);
                return new Settings();
            }
        }

        public void Save()
        {
            try
            {
                File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
            }
            catch (Exception ex)
            {
                Log.Error("запис settings.json", ex);
            }
        }
    }
}

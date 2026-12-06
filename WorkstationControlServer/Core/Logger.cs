using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace WorkstationControlServer.Core
{
    // Файловий лог із ротацією. WinExe не має консолі, а Console.WriteLine
    // у ній нікуди не потрапляє, тому Program підміняє Console.Out на
    // LogTextWriter: усі наявні повідомлення про помилки автоматично
    // осідають у logs\server-YYYYMMDD.log без правки кожного місця.
    public static class Log
    {
        private const long MaxBytesPerFile = 2L * 1024L * 1024L;
        private const int KeepRotatedFiles = 5;

        private static readonly object Sync = new object();
        private static string _directory = string.Empty;
        private static string _file = string.Empty;
        // Дата, зашита в ім'я поточного файлу: якщо під час роботи
        // настала нова доба, шлях оновлюється (server-YYYYMMDD.log).
        private static string _fileDate = string.Empty;
        private static bool _initialized;

        public static string DirectoryPath
        {
            get
            {
                EnsureInitialized();
                return _directory;
            }
        }

        public static string CurrentFilePath
        {
            get
            {
                EnsureInitialized();
                return _file;
            }
        }

        public static void EnsureInitialized()
        {
            if (_initialized)
            {
                return;
            }

            lock (Sync)
            {
                if (_initialized)
                {
                    return;
                }

                string directory = string.Empty;
                try
                {
                    directory = Path.Combine(AppContext.BaseDirectory, "logs");
                    System.IO.Directory.CreateDirectory(directory);
                }
                catch
                {
                    // Каталог поруч із exe може бути недоступний: пишемо в temp.
                    try
                    {
                        directory = Path.Combine(Path.GetTempPath(), "WorkstationControlServer-logs");
                        System.IO.Directory.CreateDirectory(directory);
                    }
                    catch
                    {
                        directory = Path.GetTempPath();
                    }
                }

                _directory = directory;
                _fileDate = TodayStamp();
                _file = BuildFileName(directory);
                _initialized = true;
            }
        }

        private static string TodayStamp()
        {
            return DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        }

        private static string BuildFileName(string directory)
        {
            string name = "server-" + TodayStamp() + ".log";
            return Path.Combine(directory, name);
        }

        // Після опівночі путь до файлу оновлюється: без цього весь
        // наступний день писався б у лог попередньої дати.
        private static void RotateForNewDay()
        {
            string today = TodayStamp();
            if (today == _fileDate)
            {
                return;
            }

            _fileDate = today;
            _file = BuildFileName(_directory);
        }

        private static string RotatedFileName(string file, int index)
        {
            string directory = Path.GetDirectoryName(file) ?? string.Empty;
            string baseName = Path.GetFileNameWithoutExtension(file);
            return Path.Combine(directory, baseName + "." +
                index.ToString(CultureInfo.InvariantCulture) + ".log");
        }

        private static void RotateIfNeeded()
        {
            try
            {
                FileInfo info = new FileInfo(_file);
                if (!info.Exists || info.Length < MaxBytesPerFile)
                {
                    return;
                }

                for (int i = KeepRotatedFiles - 1; i >= 1; i--)
                {
                    string from = RotatedFileName(_file, i);
                    string to = RotatedFileName(_file, i + 1);
                    if (File.Exists(from))
                    {
                        if (File.Exists(to))
                        {
                            File.Delete(to);
                        }

                        File.Move(from, to);
                    }
                }

                string first = RotatedFileName(_file, 1);
                if (File.Exists(first))
                {
                    File.Delete(first);
                }

                File.Move(_file, first);
            }
            catch
            {
                // Ротація не має зривати роботу програми.
            }
        }

        public static void WriteLine(string? text)
        {
            if (text == null)
            {
                return;
            }

            EnsureInitialized();

            string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                + "  " + text + Environment.NewLine;

            lock (Sync)
            {
                RotateForNewDay();
                RotateIfNeeded();

                try
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(line);
                    using (FileStream stream = new FileStream(_file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                    {
                        stream.Write(bytes, 0, bytes.Length);
                    }
                }
                catch
                {
                    // Диск може бути недоступним: лог не повинен кидати виняток.
                }
            }
        }

        public static void Info(string message)
        {
            WriteLine("[INFO] " + message);
        }

        public static void Error(string context, Exception exception)
        {
            WriteLine("[ERR] " + context + ": " + exception.GetType().Name + ": " + exception.Message);
        }
    }

    // Міст між Console.WriteLine і файловим логом: збирає рядок посимвольно,
    // щоб не втрачати часткові записи Console.Write.
    public sealed class LogTextWriter : TextWriter
    {
        private readonly object _sync = new object();
        private readonly StringBuilder _buffer = new StringBuilder(256);

        public override Encoding Encoding
        {
            get { return Encoding.UTF8; }
        }

        public override void Write(char value)
        {
            lock (_sync)
            {
                if (value == '\n')
                {
                    FlushBuffer();
                    return;
                }

                if (value == '\r')
                {
                    return;
                }

                _buffer.Append(value);

                // Захист від нескінченного рядка без переводу каретки.
                if (_buffer.Length >= 4096)
                {
                    FlushBuffer();
                }
            }
        }

        public override void Write(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            for (int i = 0; i < value.Length; i++)
            {
                Write(value[i]);
            }
        }

        public override void WriteLine(string? value)
        {
            Write(value);
            lock (_sync)
            {
                FlushBuffer();
            }
        }

        private void FlushBuffer()
        {
            if (_buffer.Length == 0)
            {
                return;
            }

            string text = _buffer.ToString();
            _buffer.Clear();
            Log.WriteLine(text);
        }

        public override void Flush()
        {
            lock (_sync)
            {
                FlushBuffer();
            }
        }
    }
}

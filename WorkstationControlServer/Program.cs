using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using WorkstationControlServer.Core;

namespace WorkstationControlServer
{
    internal static class Program
    {
        // Один екземпляр на сесію. Іменований м'ютекс живе в межах сеансу
        // користувача, тому другий запуск не створює друге вікно і другий
        // COM-обробник, а просто активує вже запущене.
        private const string SingleInstanceMutexName = @"Local\WorkstationControlServer.SingleInstance";

        /// <summary>
        ///  Головна точка входу в застосунок.
        /// </summary>
        [STAThread]
        static void Main()
        {
            using (Mutex mutex = new Mutex(true, SingleInstanceMutexName, out bool isFirstInstance))
            {
                if (!isFirstInstance)
                {
                    // Другий екземпляр не потрібен: повідомляємо користувача
                    // і виходимо, не чіпаючи порт і драйвери.
                    MessageBox.Show(
                        "Workstation Control Server вже запущено. Вікно програми — у треї.",
                        "Workstation Control Server",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                    return;
                }

                ApplicationConfiguration.Initialize();

                // У WinExe немає консолі: без цього всі повідомлення про
                // помилки (Console.WriteLine) зникають безслідно.
                Log.EnsureInitialized();
                Console.SetOut(new LogTextWriter());
                Log.Info("старт застосунку, лог: " + Log.CurrentFilePath);

                Application.ThreadException += (sender, args) => Log.Error("UI-потік", args.Exception);
                AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
                    Log.WriteLine("[ERR] критична помилка: " + args.ExceptionObject);

                // Драйвер потрібен для доступу до датчиків через PawnIO
                EnsurePawnIOInstalled();

                Application.Run(new Form1());

                Log.Info("вихід застосунку");
                GC.KeepAlive(mutex);
            }
        }

        private static void EnsurePawnIOInstalled()
        {
            string pawnIoPath = @"C:\Program Files\PawnIO\PawnIO.sys";
            string altPawnIoPath = @"C:\Windows\System32\drivers\pawnio.sys";

            // Якщо драйвер уже встановлено — нічого не робимо
            if (File.Exists(pawnIoPath) || File.Exists(altPawnIoPath))
            {
                return;
            }

            string targetInstallerPath = null;
            bool isTempFile = false;

            try
            {
                Assembly assembly = Assembly.GetExecutingAssembly();
                string resourceName = null;
                string[] resourceNames = assembly.GetManifestResourceNames();

                // 1. Шукаємо вбудований у збірку інсталятор драйвера
                for (int i = 0; i < resourceNames.Length; i++)
                {
                    if (resourceNames[i].EndsWith("PawnIO_Setup.exe", StringComparison.OrdinalIgnoreCase) ||
                        resourceNames[i].EndsWith("PawnIOSetup.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        resourceName = resourceNames[i];
                        break;
                    }
                }

                if (resourceName != null)
                {
                    string tempInstaller = Path.Combine(Path.GetTempPath(), "PawnIOSetup.exe");
                    using (Stream stream = assembly.GetManifestResourceStream(resourceName))
                    {
                        if (stream != null)
                        {
                            using (FileStream fileStream = new FileStream(tempInstaller, FileMode.Create))
                            {
                                stream.CopyTo(fileStream);
                            }
                            targetInstallerPath = tempInstaller;
                            isTempFile = true;
                        }
                    }
                }

                // 2. Інакше шукаємо інсталятор поруч із програмою
                if (string.IsNullOrEmpty(targetInstallerPath))
                {
                    string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                    string[] possiblePaths = new string[]
                    {
                        Path.Combine(baseDir, "Pawnio-pawniosetup", "PawnIOSetup.exe"),
                        Path.Combine(baseDir, "Pawnio-pawniosetup", "PawnIO_Setup.exe"),
                        Path.Combine(baseDir, "PawnIOSetup.exe"),
                        Path.Combine(baseDir, "PawnIO_Setup.exe")
                    };

                    for (int i = 0; i < possiblePaths.Length; i++)
                    {
                        if (File.Exists(possiblePaths[i]))
                        {
                            targetInstallerPath = possiblePaths[i];
                            break;
                        }
                    }
                }

                // 3. Запускаємо інсталятор і чекаємо завершення
                if (!string.IsNullOrEmpty(targetInstallerPath) && File.Exists(targetInstallerPath))
                {
                    ProcessStartInfo psi = new ProcessStartInfo();
                    psi.FileName = targetInstallerPath;
                    psi.Arguments = "-install -silent";
                    psi.UseShellExecute = true;

                    using (Process proc = Process.Start(psi))
                    {
                        proc?.WaitForExit();
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error("встановлення драйвера PawnIO", ex);
            }
            finally
            {
                // Тимчасовий інсталятор видаляємо завжди: навіть якщо запуск
                // драйвера упав або перервався, temp-файл не має лишатися.
                if (isTempFile && !string.IsNullOrEmpty(targetInstallerPath))
                {
                    try
                    {
                        if (File.Exists(targetInstallerPath))
                        {
                            File.Delete(targetInstallerPath);
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Error("видалення тимчасового інсталятора PawnIO", ex);
                    }
                }
            }
        }
    }
}

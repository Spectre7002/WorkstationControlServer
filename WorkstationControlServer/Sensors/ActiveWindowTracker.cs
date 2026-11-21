using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace WorkstationControlServer.Sensors
{
    public class ActiveWindowTracker
    {
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        public string GetActiveWindowTitle()
        {
            const int nChars = 256;
            StringBuilder buff = new StringBuilder(nChars);
            IntPtr handle = GetForegroundWindow();

            if (GetWindowText(handle, buff, nChars) > 0)
            {
                return buff.ToString();
            }
            return "Невідоме вікно";
        }

        public string GetActiveWindowProcessName()
        {
            IntPtr handle = GetForegroundWindow();
            if (handle == IntPtr.Zero)
            {
                return string.Empty;
            }

            uint pid;
            GetWindowThreadProcessId(handle, out pid);
            if (pid == 0)
            {
                return string.Empty;
            }

            try
            {
                using (Process process = Process.GetProcessById((int)pid))
                {
                    return process.ProcessName;
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        // Профіль визначаємо за процесом, а не за заголовком: слово "code" є в багатьох заголовках
        public string DetermineProfile(string processName)
        {
            if (string.IsNullOrEmpty(processName))
            {
                return "Стандартний (Головне меню)";
            }

            switch (processName.ToLowerInvariant())
            {
                case "cs2":
                case "valorant":
                case "rocketleague":
                case "snowrunner":
                case "doometernal":
                case "cod":
                case "modernwarfare":
                    return "Ігровий (Пінг, GPU, FPS)";

                case "devenv":
                case "code":
                case "rider":
                case "idea64":
                    return "Робочий (Медіа, ОЗП, CPU)";
            }

            return "Стандартний (Головне меню)";
        }
    }
}

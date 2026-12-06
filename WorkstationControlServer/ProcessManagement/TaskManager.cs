using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace WorkstationControlServer.ProcessManagement
{
    public class ProcessInfo
    {
        public int ProcessId;
        public string Name;
        public long RamBytes;
    }

    public class TaskManager
    {
        public List<ProcessInfo> GetTopProcesses(int count)
        {
            List<ProcessInfo> topProcesses = new List<ProcessInfo>();
            Process[] allProcs = Process.GetProcesses();
            try
            {
                // WorkingSet64 читаємо один раз на процес, а не на кожне
                // порівняння сортувальника: останнє бомбардувало ОС
                // запитами і брало зайві блокування.
                for (int i = 0; i < allProcs.Length; i++)
                {
                    Process p = allProcs[i];
                    try
                    {
                        if (p.Id == 0 || string.Equals(p.ProcessName, "idle", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        ProcessInfo info = new ProcessInfo();
                        info.ProcessId = p.Id;
                        info.Name = p.ProcessName;
                        info.RamBytes = p.WorkingSet64;

                        topProcesses.Add(info);
                    }
                    catch
                    {
                        // Процес завершився між переліком і читанням — пропускаємо.
                    }
                }

                // Сортуємо вже готовий список за полем RamBytes (за спаданням).
                topProcesses.Sort((a, b) => b.RamBytes.CompareTo(a.RamBytes));

                if (topProcesses.Count > count)
                {
                    topProcesses.RemoveRange(count, topProcesses.Count - count);
                }
            }
            catch (Exception ex) { Console.WriteLine("Помилка TaskManager: " + ex.Message); }
            finally
            {
                for (int i = 0; i < allProcs.Length; i++)
                {
                    allProcs[i].Dispose();
                }
            }

            return topProcesses;
        }

        public void KillProcess(int pid)
        {
            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    p.Kill();
                }
            }
            catch (Exception ex) { Console.WriteLine("Помилка завершення процесу: " + ex.Message); }
        }
    }
}

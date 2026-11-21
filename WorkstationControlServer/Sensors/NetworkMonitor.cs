using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

namespace WorkstationControlServer.Sensors
{
    public delegate void NetworkStatsUpdatedHandler(string appName, string ip, int ping, string country);

    public class NetworkMonitor : IDisposable
    {
        public event NetworkStatsUpdatedHandler NetworkStatsUpdated;

        private const int AF_INET = 2;
        private const int AF_INET6 = 23;
        private const int TCP_TABLE_OWNER_PID_ALL = 5;
        private const uint ERROR_INSUFFICIENT_BUFFER = 122;
        private const uint NO_ERROR = 0;
        private const uint TCP_STATE_ESTABLISHED = 5;
        private const int TableHeaderSize = 4;
        private const int IPv4RowSize = 24;
        private const int IPv6RowSize = 56;

        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };

        // Назви процесів без .exe, порівнюються точно
        private readonly HashSet<string> _games = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "cs2", "valorant", "trackmania", "rocketleague", "snowrunner", "phasmophobia",
            "doometernal", "wutheringwaves", "cod", "modernwarfare", "dota2", "leagueoflegends",
            "apex", "r5apex", "overwatch", "rainbowsix", "gta5", "fortniteclient-win64-shipping",
            "tslgame", "rustclient", "minecraft", "robloxplayerbeta", "genshinimpact", "warframe",
            "destiny2", "helldivers2", "worldoftanks"
        };

        private readonly HashSet<string> _apps = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "discord", "telegram", "chrome", "firefox", "msedge", "opera", "brave",
            "skype", "zoom", "teams", "ms-teams", "spotify", "steam", "epicgameslauncher", "battle.net"
        };

        private readonly Dictionary<string, string> _countryCache = new Dictionary<string, string>();

        private Thread _monitorThread;
        private bool _isRunning;

        [DllImport("iphlpapi.dll")]
        private static extern uint GetExtendedTcpTable(
            IntPtr tcpTable,
            ref int size,
            bool order,
            int addressFamily,
            int tableClass,
            uint reserved);

        public void Start()
        {
            _isRunning = true;
            _monitorThread = new Thread(new ThreadStart(MonitorLoop));
            _monitorThread.IsBackground = true;
            _monitorThread.Start();
        }

        public void Stop()
        {
            _isRunning = false;
        }

        private void MonitorLoop()
        {
            while (_isRunning)
            {
                try
                {
                    CheckConnections();
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Помилка мережевого монітора: " + ex.Message);
                }

                Thread.Sleep(4000);
            }
        }

        private void CheckConnections()
        {
            List<(string Name, string Ip)> candidates = new List<(string Name, string Ip)>();
            Dictionary<int, string?> pidNames = new Dictionary<int, string?>();

            CollectCandidates(AF_INET, pidNames, candidates);
            CollectCandidates(AF_INET6, pidNames, candidates);

            if (candidates.Count == 0)
            {
                if (NetworkStatsUpdated != null)
                {
                    NetworkStatsUpdated("Немає активних програм", "-", -1, "-");
                }
                return;
            }

            // Гра важливіша за браузер, який теж тримає з'єднання
            (string Name, string Ip) best = candidates[0];
            foreach ((string Name, string Ip) candidate in candidates)
            {
                if (_games.Contains(candidate.Name))
                {
                    best = candidate;
                    break;
                }
            }

            if (NetworkStatsUpdated != null)
            {
                NetworkStatsUpdated(best.Name, best.Ip, GetPing(best.Ip), GetCountry(best.Ip));
            }
        }

        private void CollectCandidates(
            int addressFamily,
            Dictionary<int, string?> pidNames,
            List<(string Name, string Ip)> candidates)
        {
            List<(int Pid, IPAddress Address)> connections = GetEstablishedConnections(addressFamily);

            foreach ((int Pid, IPAddress Address) connection in connections)
            {
                if (IsLocalAddress(connection.Address))
                {
                    continue;
                }

                if (!pidNames.TryGetValue(connection.Pid, out string? procName))
                {
                    procName = GetProcessName(connection.Pid);
                    pidNames[connection.Pid] = procName;
                }

                if (procName != null && (_games.Contains(procName) || _apps.Contains(procName)))
                {
                    candidates.Add((procName, connection.Address.ToString()));
                }
            }
        }

        private static List<(int Pid, IPAddress Address)> GetEstablishedConnections(int addressFamily)
        {
            List<(int Pid, IPAddress Address)> connections = new List<(int Pid, IPAddress Address)>();

            int size = 0;
            uint result = GetExtendedTcpTable(IntPtr.Zero, ref size, false, addressFamily, TCP_TABLE_OWNER_PID_ALL, 0);
            if (result != ERROR_INSUFFICIENT_BUFFER || size < TableHeaderSize)
            {
                return connections;
            }

            // Таблиця може вирости між викликами, тому до трьох спроб з новим розміром.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                IntPtr buffer = Marshal.AllocHGlobal(size);
                try
                {
                    result = GetExtendedTcpTable(buffer, ref size, false, addressFamily, TCP_TABLE_OWNER_PID_ALL, 0);
                    if (result == ERROR_INSUFFICIENT_BUFFER)
                    {
                        continue;
                    }

                    if (result == NO_ERROR)
                    {
                        ReadRows(buffer, size, addressFamily, connections);
                    }

                    break;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            return connections;
        }

        // Масив рядків читаємо за зміщеннями, структури не маршалимо цілком.
        private static void ReadRows(
            IntPtr buffer,
            int size,
            int addressFamily,
            List<(int Pid, IPAddress Address)> connections)
        {
            int rowSize = addressFamily == AF_INET ? IPv4RowSize : IPv6RowSize;
            int count = Marshal.ReadInt32(buffer);

            long needed = TableHeaderSize + (long)count * rowSize;
            if (needed > size)
            {
                count = (size - TableHeaderSize) / rowSize;
            }

            for (int i = 0; i < count; i++)
            {
                IntPtr row = IntPtr.Add(buffer, TableHeaderSize + i * rowSize);

                if (addressFamily == AF_INET)
                {
                    uint state = (uint)Marshal.ReadInt32(row, 0);
                    if (state != TCP_STATE_ESTABLISHED)
                    {
                        continue;
                    }

                    int remoteAddress = Marshal.ReadInt32(row, 12);
                    int pid = Marshal.ReadInt32(row, 20);
                    if (pid <= 0)
                    {
                        continue;
                    }

                    connections.Add((pid, new IPAddress(BitConverter.GetBytes(remoteAddress))));
                }
                else
                {
                    uint state = (uint)Marshal.ReadInt32(row, 48);
                    if (state != TCP_STATE_ESTABLISHED)
                    {
                        continue;
                    }

                    int pid = Marshal.ReadInt32(row, 52);
                    if (pid <= 0)
                    {
                        continue;
                    }

                    byte[] remoteAddress = new byte[16];
                    Marshal.Copy(IntPtr.Add(row, 24), remoteAddress, 0, remoteAddress.Length);
                    connections.Add((pid, new IPAddress(remoteAddress)));
                }
            }
        }

        private static bool IsLocalAddress(IPAddress ip)
        {
            // ::ffff:a.b.c.d перевіряємо як звичайний IPv4
            if (ip.IsIPv4MappedToIPv6)
            {
                ip = ip.MapToIPv4();
            }

            if (IPAddress.IsLoopback(ip))
            {
                return true;
            }

            byte[] bytes = ip.GetAddressBytes();

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                return bytes[0] == 0
                    || bytes[0] == 10
                    || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                    || (bytes[0] == 192 && bytes[1] == 168)
                    || (bytes[0] == 169 && bytes[1] == 254);
            }

            return ip.Equals(IPAddress.IPv6Any)
                || ip.Equals(IPAddress.IPv6None)
                || ip.IsIPv6LinkLocal
                || (bytes[0] & 0xFE) == 0xFC; // fc00::/7 (ULA)
        }

        private static string? GetProcessName(int pid)
        {
            try
            {
                using (Process proc = Process.GetProcessById(pid))
                {
                    return proc.ProcessName;
                }
            }
            catch
            {
                return null;
            }
        }

        // -1 означає, що ICMP заблоковано або хост не відповів (на екрані показуємо "N/A")
        private int GetPing(string ipAddress)
        {
            try
            {
                using (Ping pingSender = new Ping())
                {
                    PingReply reply = pingSender.Send(ipAddress, 1000);
                    if (reply.Status == IPStatus.Success)
                    {
                        return (int)reply.RoundtripTime;
                    }
                }
            }
            catch { }
            return -1;
        }

        private string GetCountry(string ipAddress)
        {
            if (_countryCache.ContainsKey(ipAddress))
            {
                return _countryCache[ipAddress];
            }

            try
            {
                // shortcut: безкоштовний ip-api.com працює лише по HTTP і має ліміт 45 запитів/хв;
                // відповіді кешуються на IP, тож при потребі замінити на платний HTTPS-план
                string country = Http.GetStringAsync("http://ip-api.com/line/" + ipAddress + "?fields=country")
                    .GetAwaiter().GetResult().Trim();

                if (!string.IsNullOrEmpty(country) && country != "fail")
                {
                    _countryCache.Add(ipAddress, country);
                    return country;
                }
            }
            catch { }

            return "Unknown";
        }

        public void Dispose()
        {
            Stop();
        }
    }
}

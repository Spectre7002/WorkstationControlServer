using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WorkstationControlServer.Sensors
{
    public delegate void NetworkStatsUpdatedHandler(string appName, string ip, int ping, string country);

    public class NetworkMonitor : IDisposable
    {
        // Публічна константа, щоб ПК-форма, Protocol та сам монітор
        // використовували один і той самий рядок "немає активності".
        public const string NoActiveApp = "Немає активних програм";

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

        private const int MaxCountryCache = 512;

        // GeoIP: HTTPS-сервіс, кеш обмеженого розміру, асинхронний резолвінг
        // у фоні (без блокування основного циклу моніторингу).
        private readonly Dictionary<string, string> _countryCache = new Dictionary<string, string>();
        private readonly Queue<string> _countryCacheOrder = new Queue<string>();
        private readonly HashSet<string> _countryPending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly object _countrySync = new object();
        private DateTime _geoIpBlockedUntil = DateTime.MinValue;

        // Браузери не опитуємо через GeoIP: звичайний вебсерфінг швидко
        // вичерпує rate-limit безкоштовних API за хвилину.
        private static readonly HashSet<string> Browsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "chrome", "firefox", "msedge", "brave"
        };

        private Thread? _monitorThread;
        private volatile bool _running;
        private readonly ManualResetEventSlim _stopEvent = new ManualResetEventSlim(false);

        // Один екземпляр Ping на весь час життя монітора: створення нового
        // об'єкта кожні 4 секунди тягне зайвий сокет і ресурси.
        private readonly Ping _ping = new Ping();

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
            // Ідемпотентно: ServerCore може викликати Start/Stop щосекунди,
            // залежно від видимості вікна та активної вкладки.
            if (_running)
            {
                return;
            }

            _running = true;
            _stopEvent.Reset();
            _monitorThread = new Thread(new ThreadStart(MonitorLoop));
            _monitorThread.IsBackground = true;
            _monitorThread.Name = "NetworkMonitor";
            _monitorThread.Start();
        }

        public void Stop()
        {
            _running = false;
            // Миттєве пробудження потоку замість очікування повних 4 с.
            _stopEvent.Set();
        }

        private void MonitorLoop()
        {
            while (_running)
            {
                // Захист від дублювання потоків при швидкому Stop()/Start():
                // старий потік, який ще не встиг вийти з циклу, бачить, що
                // _monitorThread уже вказує на новий потік, і завершується.
                if (!ReferenceEquals(_monitorThread, Thread.CurrentThread))
                {
                    return;
                }

                try
                {
                    CheckConnections();
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Помилка мережевого монітора: " + ex.Message);
                }

                // ManualResetEventSlim.Wait замість Thread.Sleep: Stop()
                // перериває очікування негайно.
                try
                {
                    _stopEvent.Wait(4000);
                }
                catch (ObjectDisposedException)
                {
                }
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
                    NetworkStatsUpdated(NoActiveApp, "-", -1, "-");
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

            // GeoIP запитуємо лише для ігор/програм, але не для браузерів,
            // і лише асинхронно: основний цикл не блокується на HTTP.
            if (!Browsers.Contains(best.Name))
            {
                ScheduleCountryResolve(best.Ip);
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
                PingReply reply = _ping.Send(ipAddress, 1000);
                if (reply.Status == IPStatus.Success)
                {
                    return (int)reply.RoundtripTime;
                }
            }
            catch { }
            return -1;
        }

        // Країна береться лише з кеша: сам резолвінг іде у фоні, тож
        // основний цикл моніторингу не чекає на мережу.
        private string GetCountry(string ipAddress)
        {
            lock (_countrySync)
            {
                if (_countryCache.TryGetValue(ipAddress, out string? cached))
                {
                    return cached;
                }
            }

            return "Unknown";
        }

        private void ScheduleCountryResolve(string ipAddress)
        {
            lock (_countrySync)
            {
                if (_countryCache.ContainsKey(ipAddress) || _countryPending.Contains(ipAddress))
                {
                    return;
                }

                // Після HTTP 429 деякий час не смикаємо сервіс.
                if (DateTime.UtcNow < _geoIpBlockedUntil)
                {
                    return;
                }

                _countryPending.Add(ipAddress);
            }

            _ = Task.Run(() => ResolveCountryAsync(ipAddress));
        }

        private async Task ResolveCountryAsync(string ipAddress)
        {
            try
            {
                using CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                using HttpResponseMessage response = await Http
                    .GetAsync("https://ipwho.is/" + ipAddress + "?fields=country", cts.Token)
                    .ConfigureAwait(false);

                if ((int)response.StatusCode == 429)
                {
                    // Rate-limit: пауза для всіх майбутніх GeoIP-запитів.
                    lock (_countrySync)
                    {
                        _geoIpBlockedUntil = DateTime.UtcNow + TimeSpan.FromMinutes(1);
                    }

                    return;
                }

                if (!response.IsSuccessStatusCode)
                {
                    return;
                }

                string body = await response.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                string country = ParseCountry(body);
                if (country.Length > 0)
                {
                    StoreCountry(ipAddress, country);
                }
            }
            catch
            {
                // Мережа могла зникнути: наступний цикл спробує знову.
            }
            finally
            {
                lock (_countrySync)
                {
                    _countryPending.Remove(ipAddress);
                }
            }
        }

        private static string ParseCountry(string body)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(body);
                JsonElement root = document.RootElement;

                if (root.TryGetProperty("success", out JsonElement success) &&
                    success.ValueKind == JsonValueKind.False)
                {
                    return string.Empty;
                }

                if (root.TryGetProperty("country", out JsonElement country) &&
                    country.ValueKind == JsonValueKind.String)
                {
                    return country.GetString() ?? string.Empty;
                }
            }
            catch
            {
                // Некоректна відповідь сервісу.
            }

            return string.Empty;
        }

        private void StoreCountry(string ipAddress, string country)
        {
            lock (_countrySync)
            {
                if (_countryCache.ContainsKey(ipAddress))
                {
                    return;
                }

                // Кеш обмежений: найстаріший запис витісняється.
                if (_countryCache.Count >= MaxCountryCache && _countryCacheOrder.Count > 0)
                {
                    string oldest = _countryCacheOrder.Dequeue();
                    _countryCache.Remove(oldest);
                }

                _countryCache[ipAddress] = country;
                _countryCacheOrder.Enqueue(ipAddress);
            }
        }

        public void Dispose()
        {
            Stop();

            try
            {
                _monitorThread?.Join(2000);
            }
            catch (ThreadStateException)
            {
            }

            try
            {
                _ping.Dispose();
            }
            catch
            {
            }

            _stopEvent.Dispose();
        }
    }
}

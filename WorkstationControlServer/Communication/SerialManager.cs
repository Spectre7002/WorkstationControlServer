using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO.Ports;
using System.Management;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace WorkstationControlServer.Communication
{
    public enum SendPriority
    {
        High,
        Normal,
        Low
    }

    public delegate void ConnectionChangedHandler(bool isConnected, string portName);
    public delegate void LineReceivedHandler(string line);
    public delegate void LineSentHandler(string line);

    public class SerialManager : IDisposable
    {
        private const int MaxLineBytes = 4096;

        public event ConnectionChangedHandler? ConnectionChanged;
        public event LineReceivedHandler? LineReceived;
        public event LineSentHandler? LineSent;

        private readonly object _sync = new object();
        private readonly BlockingCollection<string> _highQueue =
            new BlockingCollection<string>(new ConcurrentQueue<string>(), 1024);
        private readonly BlockingCollection<string> _normalQueue =
            new BlockingCollection<string>(new ConcurrentQueue<string>(), 1024);
        private readonly BlockingCollection<string> _lowQueue =
            new BlockingCollection<string>(new ConcurrentQueue<string>(), 2048);
        private readonly List<byte> _receiveBuffer = new List<byte>(MaxLineBytes);
        private readonly ManualResetEventSlim _stopEvent = new ManualResetEventSlim(false);

        private volatile Thread? _worker;
        private SerialPort? _port;
        private string _portName = string.Empty;
        private string _currentPort = string.Empty;
        private int _baudRate = 921600;
        private int _retryDelayMs = 1000;
        private bool _discardLine;
        private volatile bool _running;
        private volatile bool _connected;
        private volatile bool _disposed;

        public bool IsRunning
        {
            get { return _running; }
        }

        public bool IsConnected
        {
            get { return _connected; }
        }

        public void Start(string portName, int baudRate)
        {
            lock (_sync)
            {
                if (_disposed || _running)
                {
                    return;
                }

                _portName = (portName ?? string.Empty).Trim().ToUpperInvariant();
                _baudRate = baudRate > 0 ? baudRate : 921600;
                _retryDelayMs = 1000;
                _running = true;
                _stopEvent.Reset();

                _worker = new Thread(WorkerLoop);
                _worker.IsBackground = true;
                _worker.Name = "SerialManager";
                _worker.Start();
            }
        }

        public void Stop()
        {
            Thread? worker;
            lock (_sync)
            {
                _running = false;
                worker = _worker;
                _worker = null;
            }

            _stopEvent.Set();
            worker?.Join(2000);
            ClosePort();
            ClearQueues();
        }

        // Черга з пріоритетом: команди/відповіді, потім стан, потім шматки обкладинки.
        public bool SendLine(string line, SendPriority priority = SendPriority.Normal)
        {
            if (_disposed || string.IsNullOrWhiteSpace(line))
            {
                return false;
            }

            line = line.TrimEnd('\r', '\n');
            BlockingCollection<string> queue = GetQueue(priority);

            try
            {
                return queue.TryAdd(line);
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        public static string[] GetPortNames()
        {
            try
            {
                string[] names = SerialPort.GetPortNames();
                Array.Sort(names, StringComparer.OrdinalIgnoreCase);
                return names;
            }
            catch (Exception ex)
            {
                Console.WriteLine("Помилка переліку COM-портів: " + ex.Message);
                return Array.Empty<string>();
            }
        }

        // Автопошук плати на CH340: WMI PnP-ім'я містить "(COMx)".
        public static string? FindCh340Port()
        {
            try
            {
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                    "SELECT Name FROM Win32_PnPEntity WHERE Name LIKE '%CH340%'"))
                {
                    foreach (ManagementBaseObject item in searcher.Get())
                    {
                        using (ManagementBaseObject device = item)
                        {
                            string name = (device["Name"] as string) ?? string.Empty;
                            Match match = Regex.Match(name, @"\((COM\d+)\)", RegexOptions.IgnoreCase);
                            if (match.Success)
                            {
                                return match.Groups[1].Value.ToUpperInvariant();
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine("Помилка пошуку CH340: " + ex.Message);
            }

            return null;
        }

        private BlockingCollection<string> GetQueue(SendPriority priority)
        {
            if (priority == SendPriority.High)
            {
                return _highQueue;
            }

            if (priority == SendPriority.Low)
            {
                return _lowQueue;
            }

            return _normalQueue;
        }

        private void WorkerLoop()
        {
            Thread self = Thread.CurrentThread;

            while (_running && ReferenceEquals(_worker, self))
            {
                try
                {
                    if (_port == null)
                    {
                        if (!TryOpenPort())
                        {
                            WaitBeforeRetry();
                            _retryDelayMs = Math.Min(5000, _retryDelayMs + 1000);
                        }

                        continue;
                    }

                    ReadAvailable();
                    SendOne();
                    Thread.Sleep(5);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Помилка COM-порту: " + ex.Message);
                    ClosePort();
                    WaitBeforeRetry();
                    _retryDelayMs = Math.Min(5000, _retryDelayMs + 1000);
                }
            }
        }

        // Після Dispose подія може бути вже звільнена, а потік ще закриває порт.
        private void WaitBeforeRetry()
        {
            try
            {
                _stopEvent.Wait(_retryDelayMs);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private bool TryOpenPort()
        {
            string portName = ResolvePortName();
            if (string.IsNullOrEmpty(portName))
            {
                return false;
            }

            SerialPort port = new SerialPort(portName, _baudRate, Parity.None, 8, StopBits.One);
            port.Handshake = Handshake.None;
            port.DtrEnable = false;
            port.RtsEnable = false;
            port.ReadTimeout = 1000;
            port.WriteTimeout = 1000;

            try
            {
                port.Open();
            }
            catch (Exception ex)
            {
                Console.WriteLine("Не вдалося відкрити " + portName + ": " + ex.Message);
                port.Dispose();
                return false;
            }

            lock (_sync)
            {
                // Поки WMI/Open виконувались, користувач міг натиснути «Відключити».
                if (!_running || !ReferenceEquals(_worker, Thread.CurrentThread))
                {
                    port.Dispose();
                    return false;
                }

                _port = port;
                _currentPort = portName;
                _connected = true;
                _retryDelayMs = 1000;
                _receiveBuffer.Clear();
                _discardLine = false;
            }

            RaiseConnectionChanged(true, portName);
            return true;
        }

        private string ResolvePortName()
        {
            if (!string.IsNullOrEmpty(_portName))
            {
                return _portName;
            }

            string? found = FindCh340Port();
            return found ?? string.Empty;
        }

        private void ReadAvailable()
        {
            SerialPort? port = _port;
            if (port == null)
            {
                return;
            }

            int available = port.BytesToRead;
            if (available <= 0)
            {
                return;
            }

            if (available > MaxLineBytes)
            {
                available = MaxLineBytes;
            }

            byte[] buffer = new byte[available];
            int read = port.Read(buffer, 0, buffer.Length);
            for (int i = 0; i < read; i++)
            {
                ProcessByte(buffer[i]);
            }
        }

        private void ProcessByte(byte value)
        {
            if (value == (byte)'\n')
            {
                if (_discardLine)
                {
                    _discardLine = false;
                    _receiveBuffer.Clear();
                    return;
                }

                if (_receiveBuffer.Count == 0)
                {
                    return;
                }

                string line = Encoding.UTF8.GetString(_receiveBuffer.ToArray()).TrimEnd('\r');
                _receiveBuffer.Clear();

                if (line.Length > 0)
                {
                    RaiseLineReceived(line);
                }

                return;
            }

            if (_discardLine)
            {
                return;
            }

            if (_receiveBuffer.Count >= MaxLineBytes)
            {
                _receiveBuffer.Clear();
                _discardLine = true;
                return;
            }

            _receiveBuffer.Add(value);
        }

        private void SendOne()
        {
            SerialPort? port = _port;
            if (port == null)
            {
                return;
            }

            string? line;
            if (!_highQueue.TryTake(out line))
            {
                if (!_normalQueue.TryTake(out line))
                {
                    if (!_lowQueue.TryTake(out line))
                    {
                        return;
                    }
                }
            }

            byte[] bytes = Encoding.UTF8.GetBytes(line + "\n");
            port.Write(bytes, 0, bytes.Length);
            RaiseLineSent(line);
        }

        private void ClosePort()
        {
            SerialPort? port;
            bool wasConnected;
            string portName;

            lock (_sync)
            {
                port = _port;
                _port = null;
                wasConnected = _connected;
                portName = _currentPort;
                _connected = false;
                _receiveBuffer.Clear();
                _discardLine = false;
            }

            if (port != null)
            {
                try
                {
                    if (port.IsOpen)
                    {
                        port.Close();
                    }
                }
                catch
                {
                    // Порт міг зникнути під час закриття
                }

                port.Dispose();
            }

            // Після перепідключення DeviceBridge надішле свіжий снимок, старі рядки не потрібні.
            ClearQueues();

            if (wasConnected)
            {
                RaiseConnectionChanged(false, portName);
            }
        }

        private void ClearQueues()
        {
            Drain(_highQueue);
            Drain(_normalQueue);
            Drain(_lowQueue);
        }

        private static void Drain(BlockingCollection<string> queue)
        {
            try
            {
                while (queue.TryTake(out _))
                {
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void RaiseConnectionChanged(bool isConnected, string portName)
        {
            ConnectionChangedHandler? handler = ConnectionChanged;
            if (handler != null)
            {
                try
                {
                    handler(isConnected, portName);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Помилка обробника ConnectionChanged: " + ex.Message);
                }
            }
        }

        private void RaiseLineReceived(string line)
        {
            LineReceivedHandler? handler = LineReceived;
            if (handler != null)
            {
                try
                {
                    handler(line);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Помилка обробника LineReceived: " + ex.Message);
                }
            }
        }

        private void RaiseLineSent(string line)
        {
            LineSentHandler? handler = LineSent;
            if (handler != null)
            {
                try
                {
                    handler(line);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Помилка обробника LineSent: " + ex.Message);
                }
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            Stop();
            _disposed = true;

            _highQueue.Dispose();
            _normalQueue.Dispose();
            _lowQueue.Dispose();
            _stopEvent.Dispose();
        }
    }
}
using System;
using System.Collections.Concurrent;
using System.Configuration;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MultiTcpServer
{
    public partial class frm_Main : Form
    {

        private TcpListener _server;
        private volatile bool _isRunning = false;

        private const int MessageIdleTimeoutMs = 200;
        private const int ReceiveBufferSize = 1024;
        private const string FallbackTestClientHost = "127.0.0.1";
        private const int FallbackPort = 8900;
        private const int ListenRetryDelayMs = 5000;

        // Connected clients, tracked so StopServer() can close them
        private readonly ConcurrentDictionary<TcpClient, byte> _activeClients = new ConcurrentDictionary<TcpClient, byte>();

        // ใช้ ConcurrentDictionary เพื่อเก็บข้อมูล client ตาม IP
        private ConcurrentDictionary<string, string> _clientData = new ConcurrentDictionary<string, string>();

        // Every received message is written to this durable on-disk queue first, then a
        // background sender delivers it to SQL (see QueueDispatcher), so nothing is lost
        // when the database is unreachable or the program restarts.
        private readonly DurableMessageQueue _queue;
        private readonly QueueDispatcher _dispatcher;
        private readonly System.Windows.Forms.Timer _queueStatusTimer = new System.Windows.Forms.Timer { Interval = 1000 };

        private volatile bool _closing;
        private volatile bool _stopRequested; // set by the Stop button; ends the listen/retry loop
        private bool _serverActive;           // UI thread only: a listen loop is running (or retrying)

        public frm_Main()
        {
            InitializeComponent();
            txtPort.Text = GetDefaultPort().ToString();

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            _queue = new DurableMessageQueue(Path.Combine(baseDir, "Queue"));
            _dispatcher = new QueueDispatcher(_queue, new DatabaseMessageSink(), Path.Combine(baseDir, "Logs"), AppendLog);

            _queueStatusTimer.Tick += (s, e) => UpdateQueueStatus();
            Load += frm_Main_Load;
        }

        // The program starts listening on its own; there is nothing to start by hand.
        private void frm_Main_Load(object sender, EventArgs e)
        {
            if (_queue.RecoveredAtStartup > 0)
                AppendLog($"🛟 Recovery mode: {_queue.RecoveredAtStartup} message(s) left in the queue from the last run, sending to SQL");
            if (_queue.CorruptAtStartup > 0)
                AppendLog($"⚠️ {_queue.CorruptAtStartup} unreadable queue file(s) were renamed to *.bad in the Queue folder");

            InitAutoStartCheckbox();

            _dispatcher.Start();
            _queueStatusTimer.Start();
            UpdateQueueStatus();
            StartServer(GetDefaultPort());
        }

        // Shows whether the program starts with Windows; ticking/unticking changes it.
        private void InitAutoStartCheckbox()
        {
            try
            {
                AutoStart.Initialize();
                chkAutoStart.Checked = AutoStart.IsEnabled();
            }
            catch (Exception ex)
            {
                AppendLog($"⚠️ Auto start setup failed: {ex.Message}");
            }

            chkAutoStart.CheckedChanged += chkAutoStart_CheckedChanged;
        }

        private void chkAutoStart_CheckedChanged(object sender, EventArgs e)
        {
            try
            {
                AutoStart.SetEnabled(chkAutoStart.Checked);
                AppendLog(chkAutoStart.Checked
                    ? "🔁 Auto start with Windows: ON"
                    : "🔁 Auto start with Windows: OFF");
            }
            catch (Exception ex)
            {
                AppendLog($"⚠️ Could not change auto start: {ex.Message}");
                chkAutoStart.CheckedChanged -= chkAutoStart_CheckedChanged;
                chkAutoStart.Checked = !chkAutoStart.Checked;
                chkAutoStart.CheckedChanged += chkAutoStart_CheckedChanged;
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            _closing = true;
            _queueStatusTimer.Stop();
            StopServer();
            _dispatcher.Stop(); // queued messages stay on disk and are sent on the next start
            base.OnFormClosing(e);
        }

        private void UpdateQueueStatus()
        {
            QueueStatus s = _dispatcher.GetStatus();

            if (s.PendingCount == 0)
            {
                lblQueueStatus.ForeColor = System.Drawing.Color.SeaGreen;
                lblQueueStatus.Text = "Queue: 0 pending";
                return;
            }

            string age = FormatAge(DateTime.Now - s.OldestReceivedAt.Value);

            if (s.InRecovery)
            {
                string retry = s.NextRetryAt.HasValue
                    ? $", retry in {Math.Max(0, (int)Math.Ceiling((s.NextRetryAt.Value - DateTime.Now).TotalSeconds))}s"
                    : string.Empty;
                lblQueueStatus.ForeColor = System.Drawing.Color.IndianRed;
                lblQueueStatus.Text = $"RECOVERY MODE: {s.PendingCount} pending, oldest {age}{retry}\r\nSQL error: {s.LastError}";
            }
            else
            {
                lblQueueStatus.ForeColor = System.Drawing.Color.DarkOrange;
                lblQueueStatus.Text = $"Queue: {s.PendingCount} pending, oldest {age}";
            }
        }

        private static string FormatAge(TimeSpan age)
        {
            if (age < TimeSpan.Zero) age = TimeSpan.Zero;
            if (age.TotalHours >= 1) return $"{(int)age.TotalHours}h {age.Minutes}m";
            if (age.TotalMinutes >= 1) return $"{age.Minutes}m {age.Seconds}s";
            return $"{age.Seconds}s";
        }

        private static int GetDefaultPort()
        {
            int port;
            return int.TryParse(ConfigurationManager.AppSettings["DefaultPort"], out port) && port >= 1 && port <= 65535
                ? port
                : FallbackPort;
        }

        private static string GetTestClientHost()
        {
            string host = ConfigurationManager.AppSettings["TestClientHost"];
            return string.IsNullOrWhiteSpace(host) ? FallbackTestClientHost : host.Trim();
        }

        // Starts listening, retrying every few seconds if the port cannot be bound yet
        // (e.g. still held after a restart) so an unattended start never stays deaf.
        private void btnStart_Click(object sender, EventArgs e)
        {
            if (_serverActive) return;

            int port;
            if (!int.TryParse(txtPort.Text.Trim(), out port) || port < 1 || port > 65535)
            {
                AppendLog("⚠️ Invalid port. Enter a number between 1 and 65535.");
                return;
            }

            StartServer(port);
        }

        private void btnStop_Click(object sender, EventArgs e)
        {
            btnStop.Enabled = false; // Start re-enables once the listener has fully stopped
            StopServer();
        }

        private void SetRunningUi(bool running)
        {
            if (IsDisposed) return;
            txtPort.Enabled = !running;
            btnStart.Enabled = !running;
            btnStop.Enabled = running;
        }

        private async void StartServer(int port)
        {
            if (_serverActive) return;
            _serverActive = true;
            _stopRequested = false;
            SetRunningUi(true);

            try
            {
                await ListenAsync(port);
            }
            finally
            {
                _serverActive = false;
                SetRunningUi(false);
            }
        }

        private async Task ListenAsync(int port)
        {
            while (!_closing && !_stopRequested)
            {
                try
                {
                    _server = new TcpListener(IPAddress.Any, port);

                    // Enable SO_REUSEADDR to allow port reuse after restart
                    _server.Server.SetSocketOption(
                        System.Net.Sockets.SocketOptionLevel.Socket,
                        System.Net.Sockets.SocketOptionName.ReuseAddress,
                        true);

                    _server.Start();
                    _isRunning = true;
                }
                catch (Exception ex)
                {
                    _isRunning = false;
                    AppendLog($"❌ Error (start): {ex.Message} - retrying in {ListenRetryDelayMs / 1000}s");
                    await Task.Delay(ListenRetryDelayMs);
                    continue;
                }

                AppendLog($"🚀 Server started on port {port}");

                while (_isRunning)
                {
                    try
                    {
                        var client = await _server.AcceptTcpClientAsync();
                        _ = HandleClientAsync(client);
                    }
                    catch (ObjectDisposedException)
                    {
                        // เกิดขึ้นตอน StopServer() — ไม่ต้องแจ้ง error
                        break;
                    }
                    catch (Exception ex)
                    {
                        AppendLog($"❌ Error (accept): {ex.Message}");
                    }
                }
                return;
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            string clientIP = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString();
            AppendLog($"✅ Client connected: {clientIP}");
            _activeClients.TryAdd(client, 0);

            try
            {
                await ReceiveLoopAsync(client, clientIP);
            }
            catch (IOException ioEx)
            {
                LogIoError(clientIP, ioEx);
            }
            catch (ObjectDisposedException)
            {
                // เกิดตอน server หยุดหรือ client ปิด — เงียบได้เลย
            }
            catch (Exception ex)
            {
                AppendLog($"⚠️ Unexpected error ({clientIP}): {ex.Message}");
            }
            finally
            {
                byte ignored;
                _activeClients.TryRemove(client, out ignored);
                client.Close();
                AppendLog($"❎ Client disconnected: {clientIP}");
            }
        }

        // Reads until the client closes. Complete lines are handled immediately;
        // a partial line is handled once the line has been idle for MessageIdleTimeoutMs.
        private async Task ReceiveLoopAsync(TcpClient client, string clientIP)
        {
            NetworkStream stream = client.GetStream();
            var buffer = new byte[ReceiveBufferSize];
            var framer = new MessageFramer();
            Task<int> readTask = stream.ReadAsync(buffer, 0, buffer.Length);

            while (_isRunning)
            {
                if (framer.HasPending && await Task.WhenAny(readTask, Task.Delay(MessageIdleTimeoutMs)) != readTask)
                {
                    await HandleMessageAsync(clientIP, framer.Flush());
                    continue;
                }

                int bytesRead = await readTask;
                if (bytesRead == 0)
                {
                    await HandleMessageAsync(clientIP, framer.Flush());
                    return;
                }

                foreach (string message in framer.Append(buffer, bytesRead))
                    await HandleMessageAsync(clientIP, message);

                readTask = stream.ReadAsync(buffer, 0, buffer.Length);
            }
        }

        private async Task HandleMessageAsync(string clientIP, string message)
        {
            if (message == null) return;

            _clientData[clientIP] = message;
            AppendLog($"[{clientIP}] {message}");

            // Save off the UI thread so a slow database does not freeze the form
            await Task.Run(() => SaveDataFromClient(clientIP, message));
        }

        private void LogIoError(string clientIP, IOException ioEx)
        {
            if (!_isRunning) return; // socket was closed by StopServer()

            var socketEx = ioEx.InnerException as SocketException;
            if (socketEx == null)
            {
                AppendLog($"⚠️ IO error ({clientIP}): {ioEx.Message}");
                return;
            }

            switch (socketEx.SocketErrorCode)
            {
                case SocketError.ConnectionReset:
                    AppendLog($"❎ {clientIP} disconnected.");
                    break;
                case SocketError.TimedOut:
                    AppendLog($"⚠️ {clientIP} timed out.");
                    break;
                default:
                    AppendLog($"⚠️ Socket error ({clientIP}): {socketEx.SocketErrorCode}");
                    break;
            }
        }

        private void StopServer()
        {
            _stopRequested = true;
            _isRunning = false;

            try
            {
                if (_server != null)
                {
                    _server.Stop();
                    _server.Server.Close();
                    _server.Server.Dispose();
                }
            }
            catch { }

            foreach (TcpClient client in _activeClients.Keys)
                client.Close();

            AppendLog("🛑 Server stopped.");
        }


        private void AppendLog(string text)
        {
            string timestamp = DateTime.Now.ToString("HH:mm:ss");
            string logLine = $"{timestamp} - {text}{Environment.NewLine}";

            if (InvokeRequired)
            {
                // Called from the sender thread: never block it on the UI thread (the form may be closing)
                if (IsDisposed || !IsHandleCreated)
                {
                    WriteLogToFile(logLine);
                    return;
                }

                try
                {
                    BeginInvoke(new Action(() => ShowLog(logLine)));
                }
                catch (InvalidOperationException)
                {
                    WriteLogToFile(logLine);
                }
                return;
            }

            ShowLog(logLine);
        }

        private void ShowLog(string logLine)
        {
            // 🧹 ตรวจจำนวนบรรทัด ถ้าเกิน 200 ให้เคลียร์
            if (txtLog.Lines.Length > 200)
            {
                txtLog.Clear();
                txtLog.AppendText($"{DateTime.Now:HH:mm:ss} - 🧹 Log cleared automatically{Environment.NewLine}");
            }

            // แสดงบนหน้าจอ
            txtLog.AppendText(logLine);

            // ✍️ เขียนลงไฟล์ log ตามวัน
            WriteLogToFile(logLine);
        }


        private void txtSendData_Click(object sender, EventArgs e)
        {
            try
            {
                string message = "Hello from Client - " + DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss");
                byte[] data = Encoding.UTF8.GetBytes(message);

                int port = int.Parse(txtPort.Text.Trim());
                using (var client = new TcpClient(GetTestClientHost(), port))
                {
                    client.GetStream().Write(data, 0, data.Length);
                }
            }
            catch (Exception ex)
            {
                AppendLog($"⚠️ Send error: {ex.Message}");
            }
        }

        // Always write to the on-disk queue first; SQL delivery happens in the background.
        private void SaveDataFromClient(string ip, string message)
        {
            try
            {
                _queue.Enqueue(ip, message, DateTime.Now);
                _dispatcher.Notify();
            }
            catch (Exception ex)
            {
                // Could not even write the queue file (disk full / no permission): this message is lost.
                AppendLog($"❌ Could not queue message from {ip} (not saved): {ex.Message}");
            }
        }

        private void WriteLogToFile(string logLine)
        {
            try
            {
                string logDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs");
                if (!Directory.Exists(logDir))
                    Directory.CreateDirectory(logDir);

                string logFile = Path.Combine(logDir, $"Log_{DateTime.Now:yyyy-MM-dd}.log");

                // เปิดไฟล์แบบอนุญาตให้คนอื่นเปิดอ่าน/เขียนได้ด้วย
                using (var fs = new FileStream(logFile, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                using (var sw = new StreamWriter(fs, Encoding.UTF8))
                {
                    sw.WriteLine(logLine.TrimEnd());
                }
            }
            catch (Exception ex)
            {
                txtLog.AppendText($"{DateTime.Now:HH:mm:ss} - ⚠️ Write log file error: {ex.Message}{Environment.NewLine}");
            }
        }

    }
}

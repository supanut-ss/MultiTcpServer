using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MultiTcpServer
{
    /// <summary>Snapshot of the queue for display.</summary>
    public sealed class QueueStatus
    {
        public int PendingCount { get; set; }
        public DateTime? OldestReceivedAt { get; set; }

        /// <summary>True while delivery is failing and messages are being held for retry.</summary>
        public bool InRecovery { get; set; }

        public DateTime? NextRetryAt { get; set; }
        public string LastError { get; set; }
        public DateTime? LastErrorAt { get; set; }

        /// <summary>Client whose oldest message is stuck, with that message's last error.</summary>
        public int BlockedClients { get; set; }

    }

    /// <summary>
    /// Background worker that delivers queued messages to the sink. Each client's messages are
    /// sent strictly in order: if one fails, that client's later messages wait behind it (the SQL
    /// trigger rebuilds multi-part readings from the order), while other clients keep flowing.
    /// A message leaves the queue only after the sink confirms it.
    /// </summary>
    public sealed class QueueDispatcher
    {
        private static readonly TimeSpan IdlePollInterval = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);
        private const int ShortErrorLength = 220;

        // SQL error numbers meaning the server/connection itself is unusable (every message would fail)
        private static readonly HashSet<int> ConnectivityErrors = new HashSet<int>
        {
            -2, 2, 20, 40, 53, 64, 121, 233, 258, 1231, 4060, 10053, 10054, 10060, 10061, 18456
        };

        private readonly DurableMessageQueue _queue;
        private readonly Action<string> _log;
        private readonly string _errorLogDirectory;
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);
        private readonly object _stateLock = new object();
        private readonly object _errorLogLock = new object();
        private readonly Dictionary<string, string> _lastReportedError = new Dictionary<string, string>();

        private CancellationTokenSource _cts;
        private Task _loop;
        private readonly IMessageSink _sink;

        private bool _inRecovery;
        private int _deliveredInRecovery;
        private DateTime? _nextRetryAt;
        private string _lastError;
        private DateTime? _lastErrorAt;

        public QueueDispatcher(DurableMessageQueue queue, IMessageSink sink, string errorLogDirectory, Action<string> log)
        {
            _queue = queue;
            _sink = sink;
            _errorLogDirectory = errorLogDirectory;
            _log = log ?? (s => { });
        }

        public void Start()
        {
            if (_loop != null) return;
            _cts = new CancellationTokenSource();
            CancellationToken token = _cts.Token;
            _loop = Task.Factory.StartNew(() => Run(token), token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        public void Stop()
        {
            if (_loop == null) return;
            _cts.Cancel();
            _wake.Set();
            try { _loop.Wait(TimeSpan.FromSeconds(5)); }
            catch (AggregateException) { }
            _loop = null;
        }

        /// <summary>Tells the worker a new message is waiting.</summary>
        public void Notify()
        {
            _wake.Set();
        }

        public QueueStatus GetStatus()
        {
            PendingMessage[] items = _queue.Snapshot();
            var status = new QueueStatus
            {
                PendingCount = items.Length
            };

            if (items.Length > 0)
                status.OldestReceivedAt = items.Min(i => i.ReceivedAt);

            lock (_stateLock)
            {
                status.InRecovery = _inRecovery && items.Length > 0;
                status.NextRetryAt = _nextRetryAt;
                status.LastError = _lastError;
                status.LastErrorAt = _lastErrorAt;
            }

            status.BlockedClients = items.Where(i => i.LastError != null).Select(i => i.ClientIp).Distinct().Count();
            return status;
        }

        private void Run(CancellationToken token)
        {
            int consecutiveFailedPasses = 0;

            while (!token.IsCancellationRequested)
            {
                bool failed;
                try
                {
                    failed = DrainOnce(token);
                }
                catch (Exception ex)
                {
                    failed = true;
                    RecordError(null, ex);
                }

                if (failed)
                {
                    consecutiveFailedPasses++;
                    TimeSpan delay = Backoff(consecutiveFailedPasses);
                    lock (_stateLock) _nextRetryAt = DateTime.Now + delay;
                    token.WaitHandle.WaitOne(delay); // new messages do not shorten the wait
                }
                else
                {
                    consecutiveFailedPasses = 0;
                    lock (_stateLock) _nextRetryAt = null;
                    WaitHandle.WaitAny(new[] { token.WaitHandle, _wake }, IdlePollInterval);
                }
            }
        }

        // One pass over the queue. Returns true if any message could not be delivered.
        private bool DrainOnce(CancellationToken token)
        {
            var blockedClients = new HashSet<string>();
            bool anyFailed = false;

            foreach (PendingMessage item in _queue.Snapshot())
            {
                if (token.IsCancellationRequested) return anyFailed;
                if (blockedClients.Contains(item.ClientIp)) continue;

                try
                {
                    _sink.Save(item);
                }
                catch (Exception ex)
                {
                    anyFailed = true;
                    blockedClients.Add(item.ClientIp);
                    item.Attempts++;
                    item.LastAttemptAt = DateTime.Now;
                    item.LastError = Describe(ex);
                    RecordError(item, ex);

                    // Server/connection down: the remaining clients would only wait out the same timeout.
                    if (IsConnectivityError(ex)) return true;
                    continue;
                }

                _queue.Remove(item);
                OnDelivered(item);
            }

            if (!anyFailed) OnPassSucceeded();
            return anyFailed;
        }

        private void OnDelivered(PendingMessage item)
        {
            lock (_stateLock)
            {
                if (_inRecovery) _deliveredInRecovery++;
                _lastReportedError.Remove(item.ClientIp);
            }
        }

        private void OnPassSucceeded()
        {
            int delivered;
            lock (_stateLock)
            {
                if (!_inRecovery) return;
                delivered = _deliveredInRecovery;
                _inRecovery = false;
                _deliveredInRecovery = 0;
                _lastError = null;
                _lastErrorAt = null;
            }
            _log($"✅ Recovery complete: {delivered} queued message(s) delivered to SQL");
        }

        // Keeps the full detail in the SQL error log; the on-screen log only shows new/changed errors.
        private void RecordError(PendingMessage item, Exception ex)
        {
            string detail = Describe(ex);
            string shortError = Shorten(ex);
            bool enteredRecovery;
            bool report;

            lock (_stateLock)
            {
                enteredRecovery = !_inRecovery;
                _inRecovery = true;
                _lastError = shortError;
                _lastErrorAt = DateTime.Now;

                string key = item == null ? "(worker)" : item.ClientIp;
                string previous;
                report = !_lastReportedError.TryGetValue(key, out previous) || previous != shortError;
                if (report) _lastReportedError[key] = shortError;
            }

            WriteErrorLog(item, detail);

            if (enteredRecovery)
                _log($"🛟 Recovery mode: SQL delivery failing, {_queue.Count} message(s) held in the queue and will be retried automatically");

            if (report)
            {
                string who = item == null ? "queue worker" : $"[{item.ClientIp}] attempt {item.Attempts}";
                _log($"⚠️ SQL error ({who}): {shortError}");
            }
        }

        private void WriteErrorLog(PendingMessage item, string detail)
        {
            try
            {
                lock (_errorLogLock)
                {
                    Directory.CreateDirectory(_errorLogDirectory);
                    string file = Path.Combine(_errorLogDirectory, $"SqlErrors_{DateTime.Now:yyyy-MM-dd}.log");
                    string line = item == null
                        ? $"{DateTime.Now:HH:mm:ss} | worker | {detail}"
                        : $"{DateTime.Now:HH:mm:ss} | {item.ClientIp} | uid={item.MessageUid:N} | seq={item.Sequence} | received={item.ReceivedAt:yyyy-MM-dd HH:mm:ss} | attempt={item.Attempts} | message=\"{Truncate(item.Message, 200)}\" | {detail}";

                    using (var fs = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                    using (var sw = new StreamWriter(fs, Encoding.UTF8))
                        sw.WriteLine(line);
                }
            }
            catch (IOException)
            {
                // Error logging must never stop delivery.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private static TimeSpan Backoff(int failedPasses)
        {
            double seconds = 5 * Math.Pow(2, Math.Min(failedPasses - 1, 5));
            return TimeSpan.FromSeconds(Math.Min(seconds, MaxBackoff.TotalSeconds));
        }

        private static bool IsConnectivityError(Exception ex)
        {
            for (Exception e = ex; e != null; e = e.InnerException)
            {
                var sql = e as SqlException;
                if (sql != null && (sql.Class >= 20 || ConnectivityErrors.Contains(sql.Number)))
                    return true;
            }
            return false;
        }

        /// <summary>Full exception chain, including SQL error number/state/line/procedure.</summary>
        public static string Describe(Exception ex)
        {
            var sb = new StringBuilder();
            for (Exception e = ex; e != null; e = e.InnerException)
            {
                if (sb.Length > 0) sb.Append(" -> ");

                var sql = e as SqlException;
                if (sql != null)
                {
                    sb.Append($"{e.GetType().Name} #{sql.Number} (state {sql.State}, class {sql.Class}, line {sql.LineNumber}, proc {(string.IsNullOrEmpty(sql.Procedure) ? "-" : sql.Procedure)}): {OneLine(e.Message)}");
                }
                else
                {
                    sb.Append($"{e.GetType().Name}: {OneLine(e.Message)}");
                }
            }
            return sb.ToString();
        }

        // Innermost exception only: the part that explains the failure.
        private static string Shorten(Exception ex)
        {
            Exception root = ex;
            while (root.InnerException != null) root = root.InnerException;

            var sql = root as SqlException;
            string text = sql != null
                ? $"SQL #{sql.Number}: {OneLine(root.Message)}"
                : $"{root.GetType().Name}: {OneLine(root.Message)}";
            return Truncate(text, ShortErrorLength);
        }

        private static string OneLine(string text)
        {
            return (text ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
        }

        private static string Truncate(string text, int max)
        {
            text = OneLine(text);
            return text.Length <= max ? text : text.Substring(0, max) + "...";
        }
    }
}

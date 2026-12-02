using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace MultiTcpServer
{
    /// <summary>
    /// On-disk FIFO queue of raw messages. Each message is one file, written to disk
    /// before Enqueue returns and deleted only after the caller confirms delivery,
    /// so nothing is lost if the database is down or the program restarts.
    /// </summary>
    public sealed class DurableMessageQueue
    {
        private const string MessageExtension = ".msg";
        private const string TempExtension = ".tmp";
        private const string CorruptExtension = ".bad";
        private const int FormatVersion = 1;

        private readonly string _directory;
        private readonly object _lock = new object();
        private readonly List<PendingMessage> _items = new List<PendingMessage>();
        private long _lastSequence;

        public DurableMessageQueue(string directory)
        {
            _directory = directory;
            Directory.CreateDirectory(_directory);
            Load();
        }

        /// <summary>Messages found on disk from a previous run.</summary>
        public int RecoveredAtStartup { get; private set; }

        /// <summary>Unreadable queue files that were set aside as *.bad.</summary>
        public int CorruptAtStartup { get; private set; }

        public int Count
        {
            get { lock (_lock) return _items.Count; }
        }

        /// <summary>Writes the message to disk and adds it to the queue.</summary>
        public PendingMessage Enqueue(string clientIp, string message, DateTime receivedAt)
        {
            lock (_lock)
            {
                var item = new PendingMessage
                {
                    Sequence = Math.Max(_lastSequence + 1, DateTime.UtcNow.Ticks),
                    MessageUid = Guid.NewGuid(),
                    ClientIp = clientIp,
                    ReceivedAt = receivedAt,
                    Message = message
                };

                WriteFile(item);
                _lastSequence = item.Sequence;
                _items.Add(item);
                return item;
            }
        }

        /// <summary>Messages in delivery order (oldest first).</summary>
        public PendingMessage[] Snapshot()
        {
            lock (_lock) return _items.ToArray();
        }

        /// <summary>Removes a delivered message from memory and disk.</summary>
        public void Remove(PendingMessage item)
        {
            lock (_lock)
            {
                _items.Remove(item);
                try
                {
                    File.Delete(item.FilePath);
                }
                catch (IOException)
                {
                    // Stays on disk and is re-sent after a restart; SQL ignores it by MessageUid.
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }

        private void Load()
        {
            foreach (string temp in Directory.GetFiles(_directory, "*" + TempExtension))
                TryDelete(temp); // half-written file: the sender never got a confirmation for it

            foreach (string path in Directory.GetFiles(_directory, "*" + MessageExtension).OrderBy(p => p, StringComparer.Ordinal))
            {
                PendingMessage item;
                if (TryReadFile(path, out item))
                {
                    _items.Add(item);
                    _lastSequence = Math.Max(_lastSequence, item.Sequence);
                }
                else
                {
                    CorruptAtStartup++;
                    TryMove(path, path + CorruptExtension);
                }
            }

            _items.Sort((a, b) => a.Sequence.CompareTo(b.Sequence));
            RecoveredAtStartup = _items.Count;
        }

        private void WriteFile(PendingMessage item)
        {
            string path = Path.Combine(_directory, item.Sequence.ToString("D19") + "_" + item.MessageUid.ToString("N") + MessageExtension);
            string temp = path + TempExtension;

            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            using (var writer = new BinaryWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(FormatVersion);
                writer.Write(item.Sequence);
                writer.Write(item.MessageUid.ToString("D"));
                writer.Write(item.ClientIp ?? string.Empty);
                writer.Write(item.ReceivedAt.Ticks);
                writer.Write(item.Message ?? string.Empty);
                writer.Flush();
                stream.Flush(true); // force to disk before the message counts as accepted
            }

            File.Move(temp, path); // atomic: readers only ever see complete *.msg files
            item.FilePath = path;
        }

        private static bool TryReadFile(string path, out PendingMessage item)
        {
            item = null;
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var reader = new BinaryReader(stream, new UTF8Encoding(false)))
                {
                    if (reader.ReadInt32() != FormatVersion) return false;

                    item = new PendingMessage
                    {
                        Sequence = reader.ReadInt64(),
                        MessageUid = Guid.Parse(reader.ReadString()),
                        ClientIp = reader.ReadString(),
                        ReceivedAt = new DateTime(reader.ReadInt64()),
                        Message = reader.ReadString(),
                        FilePath = path
                    };
                    return true;
                }
            }
            catch (Exception ex)
            {
                if (ex is IOException || ex is FormatException || ex is ArgumentException || ex is UnauthorizedAccessException)
                    return false;
                throw;
            }
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private static void TryMove(string from, string to)
        {
            try { File.Move(from, to); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}

using System;

namespace MultiTcpServer
{
    /// <summary>
    /// A raw client message held in the durable queue until SQL confirms it was stored.
    /// </summary>
    public sealed class PendingMessage
    {
        /// <summary>Monotonic position in the queue; defines the delivery order.</summary>
        public long Sequence { get; set; }

        /// <summary>Unique id sent to SQL so a re-sent message is never stored twice.</summary>
        public Guid MessageUid { get; set; }

        public string ClientIp { get; set; }

        /// <summary>Local time the message was received; stored as data_time on delivery.</summary>
        public DateTime ReceivedAt { get; set; }

        public string Message { get; set; }

        // Runtime-only delivery state (not persisted)
        public int Attempts { get; set; }
        public DateTime? LastAttemptAt { get; set; }
        public string LastError { get; set; }

        internal string FilePath { get; set; }
    }
}

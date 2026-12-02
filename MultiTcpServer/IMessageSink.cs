namespace MultiTcpServer
{
    /// <summary>
    /// Final destination of queued messages (SQL Server in production).
    /// </summary>
    public interface IMessageSink
    {
        /// <summary>
        /// Stores the message. Returning normally means the destination confirmed it is saved
        /// (or already had it, judged by <see cref="PendingMessage.MessageUid"/>);
        /// any exception means it is not saved and must be retried.
        /// </summary>
        void Save(PendingMessage message);
    }
}

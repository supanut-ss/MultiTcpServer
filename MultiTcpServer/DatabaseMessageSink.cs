using System;
using System.Data;
using System.Data.Entity;
using System.Data.SqlClient;

namespace MultiTcpServer
{
    /// <summary>
    /// Saves queued messages to SQL Server. The message's uid is recorded in
    /// t_interface_lims_message_uid (Database/001_add_message_uid_table.sql) in the same
    /// transaction as the data row, so a retry after a lost confirmation finds the uid and
    /// skips the insert instead of creating a duplicate. If the insert (or its trigger) fails,
    /// both rows roll back and the message stays queued.
    /// </summary>
    public sealed class DatabaseMessageSink : IMessageSink
    {
        private const int DuplicateKeyIndex = 2601;
        private const int DuplicateKeyConstraint = 2627;

        private const string InsertSql = @"
SET XACT_ABORT ON;
BEGIN TRAN;
IF NOT EXISTS (SELECT 1 FROM dbo.t_interface_lims_message_uid WHERE message_uid = @uid)
BEGIN
    INSERT INTO dbo.t_interface_lims_message_uid (message_uid, received_at) VALUES (@uid, @time);
    INSERT INTO dbo.t_interface_lims_machine_client (client_ip, data_time, data_message)
    VALUES (@ip, @time, @msg);
END
COMMIT TRAN;";

        public void Save(PendingMessage message)
        {
            try
            {
                using (var model = new LIMS_BREntities())
                {
                    // The batch manages its own transaction, so EF must not open another one.
                    model.Database.ExecuteSqlCommand(
                        TransactionalBehavior.DoNotEnsureTransaction,
                        InsertSql,
                        new SqlParameter("@uid", SqlDbType.UniqueIdentifier) { Value = message.MessageUid },
                        new SqlParameter("@ip", SqlDbType.NVarChar, 50) { Value = (object)message.ClientIp ?? DBNull.Value },
                        new SqlParameter("@time", SqlDbType.DateTime) { Value = message.ReceivedAt },
                        new SqlParameter("@msg", SqlDbType.NVarChar, -1) { Value = (object)message.Message ?? DBNull.Value });
                }
            }
            catch (Exception ex)
            {
                // Lost a race against an earlier attempt that did reach SQL: already stored.
                if (!IsDuplicateKey(ex)) throw;
            }
        }

        private static bool IsDuplicateKey(Exception ex)
        {
            for (Exception e = ex; e != null; e = e.InnerException)
            {
                var sql = e as SqlException;
                if (sql != null && (sql.Number == DuplicateKeyIndex || sql.Number == DuplicateKeyConstraint))
                    return true;
            }
            return false;
        }
    }
}

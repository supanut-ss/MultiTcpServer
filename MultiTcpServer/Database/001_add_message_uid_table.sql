-- Records the unique id of every message the app has delivered, so a queued message that is
-- re-sent after a lost confirmation (SQL saved it but the app never heard back) is never stored twice.
-- The id is written in the same transaction as the data row. Existing tables are not altered.
-- Safe to run more than once. Run on every database the app writes to (LIMS_BR, LIMS_TEST).

IF OBJECT_ID('dbo.t_interface_lims_message_uid', 'U') IS NULL
    CREATE TABLE dbo.t_interface_lims_message_uid
    (
        message_uid  UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_t_interface_lims_message_uid PRIMARY KEY,
        received_at  DATETIME         NOT NULL,
        created_at   DATETIME         NOT NULL CONSTRAINT DF_t_interface_lims_message_uid_created DEFAULT (GETDATE())
    );
GO

-- Optional housekeeping: ids only need to outlive the longest possible outage, e.g.
-- DELETE FROM dbo.t_interface_lims_message_uid WHERE created_at < DATEADD(DAY, -30, GETDATE());

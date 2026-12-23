/*
202612181900001_IndexSentEmailRecipientAddresses
Run as dbo/db_owner, outside a transaction, after 202612181720001_RecordInstallLogOffset.manual.sql.
Adds the index the User Scope purge needs to check recipient references without scanning all sent-email links.
No backfill. Attempts online when supported, otherwise builds offline and can block sent-email writes.
Apply it before running the updated portal. Safe to re-run.
*/
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
IF @@TRANCOUNT > 0 OR OBJECT_ID(N'dbo.__MigrationHistory', N'U') IS NULL
BEGIN
    RAISERROR(N'IndexSentEmailRecipientAddresses: NOT stamped - run outside a transaction on an upgraded analytics database.', 16, 1);
    SET NOEXEC ON;
END;
GO

IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory
               WHERE MigrationId = N'202612181720001_RecordInstallLogOffset'
                 AND ContextKey = N'Common.Entities.Migrations.Configuration')
BEGIN
    RAISERROR(N'IndexSentEmailRecipientAddresses: NOT stamped - apply 202612181720001_RecordInstallLogOffset first.', 16, 1);
    SET NOEXEC ON;
END;
GO

DECLARE @recipientTable int = OBJECT_ID(N'dbo.sent_email_recipients', N'U');
IF @recipientTable IS NULL
    THROW 51000, N'IndexSentEmailRecipientAddresses: NOT applied - sent_email_recipients is missing.', 1;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = @recipientTable
               AND name = N'IX_sent_email_recipients_recipient_address_id')
BEGIN
    DECLARE @builtOnline bit = 0;
    IF CONVERT(int, SERVERPROPERTY('EngineEdition')) IN (3, 5, 8)
    BEGIN TRY
        RAISERROR(N'IndexSentEmailRecipientAddresses: building online.', 0, 1) WITH NOWAIT;
        EXEC(N'CREATE NONCLUSTERED INDEX IX_sent_email_recipients_recipient_address_id
               ON dbo.sent_email_recipients (recipient_address_id) WITH (ONLINE = ON);');
        SET @builtOnline = 1;
    END TRY
    BEGIN CATCH
        DECLARE @why nvarchar(2048) = CONCAT(N'IndexSentEmailRecipientAddresses: online build failed with error ', ERROR_NUMBER(), N' (', ERROR_MESSAGE(), N'); retrying offline.');
        RAISERROR(N'%s', 0, 1, @why) WITH NOWAIT;
    END CATCH;

    IF @builtOnline = 0
    BEGIN
        RAISERROR(N'IndexSentEmailRecipientAddresses: building offline.', 0, 1) WITH NOWAIT;
        CREATE NONCLUSTERED INDEX IX_sent_email_recipients_recipient_address_id
        ON dbo.sent_email_recipients (recipient_address_id);
    END;
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal = 1
    WHERE i.object_id = @recipientTable AND i.name = N'IX_sent_email_recipients_recipient_address_id'
      AND i.type = 2 AND i.is_disabled = 0 AND i.has_filter = 0
      AND COL_NAME(ic.object_id, ic.column_id) = N'recipient_address_id')
    THROW 51000, N'IndexSentEmailRecipientAddresses: NOT applied - expected an enabled, unfiltered index leading on recipient_address_id.', 1;
GO

-- sqlcmd and SSMS can continue after an error in the build batch.
IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal = 1
    WHERE i.object_id = OBJECT_ID(N'dbo.sent_email_recipients', N'U')
      AND i.name = N'IX_sent_email_recipients_recipient_address_id'
      AND i.type = 2 AND i.is_disabled = 0 AND i.has_filter = 0
      AND COL_NAME(ic.object_id, ic.column_id) = N'recipient_address_id')
    THROW 51000, N'IndexSentEmailRecipientAddresses: NOT stamped - expected an enabled, unfiltered index leading on recipient_address_id.', 1;

IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory
               WHERE MigrationId = N'202612181900001_IndexSentEmailRecipientAddresses'
                 AND ContextKey = N'Common.Entities.Migrations.Configuration')
BEGIN
    INSERT INTO dbo.__MigrationHistory (MigrationId, ContextKey, Model, ProductVersion)
    SELECT N'202612181900001_IndexSentEmailRecipientAddresses', ContextKey, Model, ProductVersion
    FROM dbo.__MigrationHistory
    WHERE MigrationId = N'202612181720001_RecordInstallLogOffset'
      AND ContextKey = N'Common.Entities.Migrations.Configuration';
END;
GO
SET NOEXEC OFF;
GO

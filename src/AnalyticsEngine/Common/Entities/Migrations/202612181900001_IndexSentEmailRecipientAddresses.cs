namespace Common.Entities.Migrations
{
    using System.Data.Entity.Migrations;

    /// <summary>
    /// Lets the purge check for remaining recipient references without scanning all links for every batch.
    /// The existing (sent_email_id, recipient_address_id) index serves message lookups but cannot seek by address.
    /// The index also lets the purge hold key-range locks just where a concurrent write would release or reuse an address.
    /// </summary>
    /// <remarks>
    /// LocalDB 17, read-committed snapshot, synthetic 200,000 users, 1 million messages and 2 million recipient links.
    /// Median of three warm runs of the address DELETE, including the native FK check: the existing scan/spool plan
    /// used 16,636 logical reads on the recipient table for both 100 and 1,000 released IDs (3,036 ms and 3,119 ms).
    /// With the index, the same query used seeks with 645 reads/2 ms and 6,237 reads/14 ms respectively. Taking key-range
    /// locks for correctness used the same reads and took 2 ms and 13 ms. The offline build on 2 million rows used
    /// 27 MiB and took 1.2–1.7 s, before accounting for production I/O limits or write contention.
    /// Azure SQL, Enterprise and Managed Instance try an online build first; other editions use an offline build.
    /// </remarks>
    public sealed partial class IndexSentEmailRecipientAddresses : DbMigration
    {
        public const string Up_Sql = @"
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
    THROW 51000, N'IndexSentEmailRecipientAddresses: NOT applied - expected an enabled, unfiltered index leading on recipient_address_id.', 1;";

        public override void Up() => Sql(Up_Sql, suppressTransaction: true);

        public override void Down() => Sql(@"
DROP INDEX IF EXISTS IX_sent_email_recipients_recipient_address_id ON dbo.sent_email_recipients;");
    }
}

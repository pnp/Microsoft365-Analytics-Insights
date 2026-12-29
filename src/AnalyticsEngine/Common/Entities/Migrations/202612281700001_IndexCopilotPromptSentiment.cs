namespace Common.Entities.Migrations
{
    using System.Data.Entity.Migrations;

    /// <summary>
    /// Covers weekly prompt sentiment and the people behind it (#957). The report resolves the prompt
    /// type at run time. Putting user before date lets a scope seek each person's window rather than
    /// reading everyone in the window and filtering afterwards. Unscored prompts count towards coverage.
    /// </summary>
    /// <remarks>
    /// LocalDB 2025, compatibility 150, 100M synthetic interactions over 400 days, 200k users; medians
    /// of three runs after warm-up, real report and scope SQL. All users: clustered scan to prompt-type
    /// seek (date still residual), 1,453,765 to 235,797 logical reads; 59,776 to 11,342 ms for one month
    /// and 80,509 to 22,326 ms for six. At 1% scope, six months: 2,000 user/date seeks plus lookups
    /// became 2,000 covering seeks, 2,538,328 to 13,641 reads and 16,022 to 101 ms. Results matched.
    /// Offline build: 293 s and 3,684 MiB at 100M rows. These are local measurements, not Azure estimates.
    /// </remarks>
    public sealed partial class IndexCopilotPromptSentiment : DbMigration
    {
        public const string Up_Sql = @"
DECLARE @interactions int = OBJECT_ID(N'dbo.copilot_interactions', N'U');
IF @interactions IS NULL
    THROW 51000, N'IndexCopilotPromptSentiment: NOT stamped - copilot_interactions is missing.', 1;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = @interactions AND name = N'IX_copilot_interactions_sentiment')
BEGIN
    DECLARE @create nvarchar(max) = N'CREATE NONCLUSTERED INDEX IX_copilot_interactions_sentiment
        ON dbo.copilot_interactions (interaction_type_id, user_id, created_utc) INCLUDE (sentiment_score)';
    DECLARE @builtOnline bit = 0;
    IF CONVERT(int, SERVERPROPERTY('EngineEdition')) IN (3, 5, 8)
    BEGIN TRY
        RAISERROR(N'IndexCopilotPromptSentiment: building online.', 0, 1) WITH NOWAIT;
        DECLARE @online nvarchar(max) = @create + N' WITH (ONLINE = ON);';
        EXEC sys.sp_executesql @online;
        SET @builtOnline = 1;
    END TRY
    BEGIN CATCH
        DECLARE @why nvarchar(2048) = CONCAT(N'IndexCopilotPromptSentiment: online build failed with error ', ERROR_NUMBER(), N': ', ERROR_MESSAGE(), N'; retrying offline.');
        RAISERROR(N'%s', 0, 1, @why) WITH NOWAIT;
    END CATCH;

    IF @builtOnline = 0
    BEGIN
        RAISERROR(N'IndexCopilotPromptSentiment: building offline.', 0, 1) WITH NOWAIT;
        EXEC sys.sp_executesql @create;
    END;
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes i
    JOIN sys.index_columns c ON c.object_id = i.object_id AND c.index_id = i.index_id
    WHERE i.object_id = @interactions AND i.name = N'IX_copilot_interactions_sentiment'
      AND i.type = 2 AND i.is_disabled = 0 AND i.is_hypothetical = 0 AND i.has_filter = 0
      AND INDEX_COL(N'dbo.copilot_interactions', i.index_id, 1) = N'interaction_type_id'
      AND INDEX_COL(N'dbo.copilot_interactions', i.index_id, 2) = N'user_id'
      AND INDEX_COL(N'dbo.copilot_interactions', i.index_id, 3) = N'created_utc'
      AND c.is_included_column = 1 AND COL_NAME(c.object_id, c.column_id) = N'sentiment_score')
    THROW 51000, N'IndexCopilotPromptSentiment: NOT stamped - expected an enabled, unfiltered index on (interaction_type_id, user_id, created_utc) including sentiment_score.', 1;";

        public override void Up() => Sql(Up_Sql, suppressTransaction: true);

        public override void Down() => Sql(@"
DROP INDEX IF EXISTS IX_copilot_interactions_sentiment ON dbo.copilot_interactions;");
    }
}

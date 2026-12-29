/*
202612281700001_IndexCopilotPromptSentiment
Run as dbo or a member of db_owner, outside a transaction, after
202612221200001_WidenCopilotInteractionIds.manual.sql. Safe to re-run.
Adds an index for weekly Copilot prompt sentiment, with no data or permission changes.
Use a maintenance window with the importer stopped: the build is offline unless ONLINE
succeeds on Enterprise, Azure SQL Database or Managed Instance.
*/
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
IF @@TRANCOUNT > 0 OR OBJECT_ID(N'dbo.__MigrationHistory', N'U') IS NULL
BEGIN
    RAISERROR(N'IndexCopilotPromptSentiment: NOT stamped - run outside a transaction on an upgraded analytics database.', 16, 1);
    SET NOEXEC ON;
END;
GO

IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory
               WHERE MigrationId = N'202612221200001_WidenCopilotInteractionIds'
                 AND ContextKey = N'Common.Entities.Migrations.Configuration')
BEGIN
    RAISERROR(N'IndexCopilotPromptSentiment: NOT stamped - apply 202612221200001_WidenCopilotInteractionIds first.', 16, 1);
    SET NOEXEC ON;
END;
GO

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
    THROW 51000, N'IndexCopilotPromptSentiment: NOT stamped - expected an enabled, unfiltered index on (interaction_type_id, user_id, created_utc) including sentiment_score.', 1;

-- Same batch as the schema guard: a failed build must never fall through to a later stamp batch.
IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory
               WHERE MigrationId = N'202612281700001_IndexCopilotPromptSentiment'
                 AND ContextKey = N'Common.Entities.Migrations.Configuration')
BEGIN
    INSERT dbo.__MigrationHistory (MigrationId, ContextKey, Model, ProductVersion)
    SELECT N'202612281700001_IndexCopilotPromptSentiment', ContextKey, Model, ProductVersion
    FROM dbo.__MigrationHistory
    WHERE MigrationId = N'202612221200001_WidenCopilotInteractionIds'
      AND ContextKey = N'Common.Entities.Migrations.Configuration';
    IF @@ROWCOUNT <> 1
        THROW 51000, N'IndexCopilotPromptSentiment: NOT stamped - predecessor missing.', 1;
END;
GO
SET NOEXEC OFF;
GO

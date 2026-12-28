-- Upgrade only. Automatic removal of analytics history stays off until enabled in Administration.
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
IF @@TRANCOUNT > 0 OR OBJECT_ID(N'dbo.__MigrationHistory', N'U') IS NULL
BEGIN
    RAISERROR(N'DatabaseMaintenance: NOT stamped - run outside a transaction on an upgraded analytics database.', 16, 1);
    SET NOEXEC ON;
END;
GO
IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory
               WHERE MigrationId = N'202612221200001_WidenCopilotInteractionIds'
                 AND ContextKey = N'Common.Entities.Migrations.Configuration')
BEGIN
    RAISERROR(N'DatabaseMaintenance: NOT stamped - apply 202612221200001_WidenCopilotInteractionIds first.', 16, 1);
    SET NOEXEC ON;
END;
GO

IF OBJECT_ID(N'dbo.database_maintenance', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.database_maintenance
    (
        id tinyint NOT NULL PRIMARY KEY CHECK (id = 1),
        cleanup_enabled bit NOT NULL,
        retention_days int NOT NULL CHECK (retention_days BETWEEN 30 AND 3650),
        revision int NOT NULL,
        last_started_utc datetime2(0) NULL,
        last_completed_utc datetime2(0) NULL,
        last_result varchar(20) NULL,
        pruned_before date NULL
    );
END;
IF NOT EXISTS (SELECT 1 FROM dbo.database_maintenance WHERE id = 1)
    INSERT dbo.database_maintenance (id, cleanup_enabled, retention_days, revision) VALUES (1, 0, 365, 0);
GO

IF OBJECT_ID(N'conversation_content.prune_interaction_history', N'P') IS NULL
EXEC(N'CREATE PROCEDURE conversation_content.prune_interaction_history
    @cutoff date, @batch int, @removed int OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    IF ISNULL(IS_MEMBER(N''db_owner''), 0) <> 1
        THROW 51000, N''Only a database owner can prune interaction history.'', 1;
    DELETE TOP (@batch) i
    FROM dbo.copilot_interactions i
    WHERE i.created_utc < @cutoff
      AND NOT EXISTS (SELECT 1 FROM conversation_content.interaction_bodies b WITH (HOLDLOCK) WHERE b.interaction_id = i.id)
      AND NOT EXISTS (SELECT 1 FROM conversation_content.response_summaries s WITH (HOLDLOCK) WHERE s.interaction_id = i.id);
    SET @removed = @@ROWCOUNT;
END;');
GO

IF COL_LENGTH(N'dbo.database_maintenance', N'id') IS NULL
   OR COL_LENGTH(N'dbo.database_maintenance', N'cleanup_enabled') IS NULL
   OR COL_LENGTH(N'dbo.database_maintenance', N'retention_days') IS NULL
   OR COL_LENGTH(N'dbo.database_maintenance', N'revision') IS NULL
   OR COL_LENGTH(N'dbo.database_maintenance', N'last_started_utc') IS NULL
   OR COL_LENGTH(N'dbo.database_maintenance', N'last_completed_utc') IS NULL
   OR COL_LENGTH(N'dbo.database_maintenance', N'last_result') IS NULL
   OR COL_LENGTH(N'dbo.database_maintenance', N'pruned_before') IS NULL
   OR OBJECT_ID(N'conversation_content.prune_interaction_history', N'P') IS NULL
    THROW 51000, N'DatabaseMaintenance: NOT stamped - the maintenance schema is missing.', 1;

IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory
               WHERE MigrationId = N'202612281500001_DatabaseMaintenance'
                 AND ContextKey = N'Common.Entities.Migrations.Configuration')
BEGIN
    INSERT dbo.__MigrationHistory (MigrationId, ContextKey, Model, ProductVersion)
    SELECT N'202612281500001_DatabaseMaintenance', ContextKey, Model, ProductVersion
    FROM dbo.__MigrationHistory
    WHERE MigrationId = N'202612221200001_WidenCopilotInteractionIds'
      AND ContextKey = N'Common.Entities.Migrations.Configuration';
END;
GO
SET NOEXEC OFF;

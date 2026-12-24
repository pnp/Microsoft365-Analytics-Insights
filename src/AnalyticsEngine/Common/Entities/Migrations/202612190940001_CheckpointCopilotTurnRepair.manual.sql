/*
202612190940001_CheckpointCopilotTurnRepair
Run as dbo/db_owner outside a transaction, after 202612190930001_MatchRenderedConversationWords.manual.sql.
Creates an empty checkpoint table. Does not scan, rewrite or index either Copilot table.
*/
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
IF @@TRANCOUNT > 0 OR OBJECT_ID(N'dbo.__MigrationHistory', N'U') IS NULL
BEGIN
    RAISERROR(N'CheckpointCopilotTurnRepair: NOT stamped - run outside a transaction on an upgraded analytics database.', 16, 1);
    SET NOEXEC ON;
END;
GO

IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory
               WHERE MigrationId = N'202612190930001_MatchRenderedConversationWords'
                 AND ContextKey = N'Common.Entities.Migrations.Configuration')
BEGIN
    RAISERROR(N'CheckpointCopilotTurnRepair: NOT stamped - apply 202612190930001_MatchRenderedConversationWords first.', 16, 1);
    SET NOEXEC ON;
END;
GO

IF OBJECT_ID(N'dbo.copilot_turn_repair_checkpoint', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.copilot_turn_repair_checkpoint
    (
        id tinyint NOT NULL CONSTRAINT PK_copilot_turn_repair_checkpoint PRIMARY KEY
            CONSTRAINT CK_copilot_turn_repair_checkpoint_singleton CHECK (id = 1),
        after_event_id uniqueidentifier NULL,
        through_event_id uniqueidentifier NULL,
        next_sweep_utc datetime2(0) NULL
    );
    RAISERROR(N'CheckpointCopilotTurnRepair: created the repair checkpoint table.', 0, 1) WITH NOWAIT;
END;
GO

IF COL_LENGTH(N'dbo.copilot_turn_repair_checkpoint', N'id') IS NULL
   OR COL_LENGTH(N'dbo.copilot_turn_repair_checkpoint', N'after_event_id') IS NULL
   OR COL_LENGTH(N'dbo.copilot_turn_repair_checkpoint', N'through_event_id') IS NULL
   OR COL_LENGTH(N'dbo.copilot_turn_repair_checkpoint', N'next_sweep_utc') IS NULL
    THROW 51000, N'CheckpointCopilotTurnRepair: NOT stamped - the checkpoint schema is missing.', 1;

IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory
               WHERE MigrationId = N'202612190940001_CheckpointCopilotTurnRepair'
                 AND ContextKey = N'Common.Entities.Migrations.Configuration')
BEGIN
    INSERT dbo.__MigrationHistory (MigrationId, ContextKey, Model, ProductVersion)
    SELECT N'202612190940001_CheckpointCopilotTurnRepair', ContextKey, Model, ProductVersion
    FROM dbo.__MigrationHistory
    WHERE MigrationId = N'202612190930001_MatchRenderedConversationWords'
      AND ContextKey = N'Common.Entities.Migrations.Configuration';
END;
GO

SET NOEXEC OFF;

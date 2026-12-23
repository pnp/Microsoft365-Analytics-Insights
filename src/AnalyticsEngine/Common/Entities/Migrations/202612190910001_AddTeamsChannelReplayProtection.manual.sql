-- Add the empty Teams channel replay tables and stamp the unchanged EF model.
-- Stop the activity importer before deploying the replay-aware WebJob; do not overlap old and new writers.

SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
IF @@TRANCOUNT > 0 OR OBJECT_ID(N'dbo.__MigrationHistory', N'U') IS NULL
BEGIN
    RAISERROR(N'AddTeamsChannelReplayProtection: NOT stamped - run outside a transaction on an upgraded analytics database.', 16, 1);
    SET NOEXEC ON;
END;
GO

IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory
               WHERE MigrationId = N'202612182125001_PreserveConversationKeywordCandidates'
                 AND ContextKey = N'Common.Entities.Migrations.Configuration')
BEGIN
    RAISERROR(N'AddTeamsChannelReplayProtection: NOT stamped - run 202612182125001_PreserveConversationKeywordCandidates first.', 16, 1);
    SET NOEXEC ON;
END;
GO

IF OBJECT_ID(N'dbo.teams_channel_import_boundaries', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.teams_channel_import_boundaries
    (
        channel_id int NOT NULL CONSTRAINT PK_teams_channel_import_boundaries PRIMARY KEY,
        legacy_counted_through_utc datetime2(7) NULL,
        CONSTRAINT FK_teams_channel_import_boundaries_channel FOREIGN KEY (channel_id)
            REFERENCES dbo.teams_channels(id) ON DELETE CASCADE
    );
END;

IF OBJECT_ID(N'dbo.teams_channel_import_items', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.teams_channel_import_items
    (
        channel_id int NOT NULL,
        item_key binary(32) NOT NULL,
        CONSTRAINT PK_teams_channel_import_items PRIMARY KEY (channel_id, item_key),
        CONSTRAINT FK_teams_channel_import_items_boundary FOREIGN KEY (channel_id)
            REFERENCES dbo.teams_channel_import_boundaries(channel_id) ON DELETE CASCADE
    );
END;

IF OBJECT_ID(N'dbo.teams_channel_reaction_import_items', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.teams_channel_reaction_import_items
    (
        channel_id int NOT NULL,
        item_key binary(32) NOT NULL,
        reaction_fact_id int NOT NULL,
        CONSTRAINT PK_teams_channel_reaction_import_items PRIMARY KEY (channel_id, item_key),
        CONSTRAINT UQ_teams_channel_reaction_import_items_fact UNIQUE (reaction_fact_id),
        CONSTRAINT FK_teams_channel_reaction_import_items_fact FOREIGN KEY (reaction_fact_id)
            REFERENCES dbo.teams_user_channel_reactions(id) ON DELETE CASCADE
    );
END;
GO

IF COL_LENGTH(N'dbo.teams_channel_import_boundaries', N'legacy_counted_through_utc') IS NULL
   OR COL_LENGTH(N'dbo.teams_channel_import_items', N'item_key') IS NULL
   OR COL_LENGTH(N'dbo.teams_channel_reaction_import_items', N'reaction_fact_id') IS NULL
BEGIN
    RAISERROR(N'AddTeamsChannelReplayProtection: NOT stamped - the replay table schema was not created.', 16, 1);
END
ELSE
BEGIN
    INSERT dbo.__MigrationHistory (MigrationId, ContextKey, Model, ProductVersion)
        SELECT N'202612190910001_AddTeamsChannelReplayProtection', p.ContextKey, p.Model, p.ProductVersion
        FROM dbo.__MigrationHistory AS p
        WHERE p.MigrationId = N'202612182125001_PreserveConversationKeywordCandidates'
          AND p.ContextKey = N'Common.Entities.Migrations.Configuration'
          AND NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory AS n
              WHERE n.MigrationId = N'202612190910001_AddTeamsChannelReplayProtection' AND n.ContextKey = p.ContextKey);
END;
GO
SET NOEXEC OFF;
GO

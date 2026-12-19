namespace Common.Entities.Migrations
{
    using System.Data.Entity.Migrations;

    /// <summary>Creates empty runtime tables. No historical facts are changed or used to invent item identities.</summary>
    public sealed partial class AddTeamsChannelReplayProtection : DbMigration
    {
        public const string Up_Sql = @"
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
END;";

        public const string Down_Sql = @"
IF OBJECT_ID(N'dbo.teams_channel_reaction_import_items', N'U') IS NOT NULL
    DROP TABLE dbo.teams_channel_reaction_import_items;
IF OBJECT_ID(N'dbo.teams_channel_import_items', N'U') IS NOT NULL
    DROP TABLE dbo.teams_channel_import_items;
IF OBJECT_ID(N'dbo.teams_channel_import_boundaries', N'U') IS NOT NULL
    DROP TABLE dbo.teams_channel_import_boundaries;";

        public override void Up() => Sql(Up_Sql, suppressTransaction: true);

        public override void Down() => Sql(Down_Sql);
    }
}

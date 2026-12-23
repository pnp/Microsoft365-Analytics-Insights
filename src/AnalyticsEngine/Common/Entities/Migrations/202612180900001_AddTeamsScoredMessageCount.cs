namespace Common.Entities.Migrations
{
    using System.Data.Entity.Migrations;

    /// <summary>Adds the denominator of the channel-day sentiment mean, without backfilling unknown counts.</summary>
    public sealed partial class AddTeamsScoredMessageCount : DbMigration
    {
        public const string Up_Sql = @"
IF OBJECT_ID(N'dbo.teams_channel_stats_log', N'U') IS NULL
    THROW 51000, N'AddTeamsScoredMessageCount: NOT applied - teams_channel_stats_log is missing.', 1;

IF COL_LENGTH(N'dbo.teams_channel_stats_log', N'scored_messages_count') IS NULL
BEGIN
    ALTER TABLE dbo.teams_channel_stats_log ADD scored_messages_count int NULL;
    RAISERROR(N'AddTeamsScoredMessageCount: added the nullable scored message count.', 0, 1) WITH NOWAIT;
END;

IF NOT EXISTS (SELECT 1 FROM sys.columns
               WHERE object_id = OBJECT_ID(N'dbo.teams_channel_stats_log')
                 AND name = N'scored_messages_count' AND user_type_id = TYPE_ID(N'int')
                 AND is_nullable = 1 AND default_object_id = 0)
    THROW 51000, N'AddTeamsScoredMessageCount: NOT applied - expected scored_messages_count int NULL with no default.', 1;";

        public override void Up() => Sql(Up_Sql, suppressTransaction: true);

        public override void Down() => Sql(@"
IF COL_LENGTH(N'dbo.teams_channel_stats_log', N'scored_messages_count') IS NOT NULL
    ALTER TABLE dbo.teams_channel_stats_log DROP COLUMN scored_messages_count;");
    }
}

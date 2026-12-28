using System.Data.Entity.Migrations;

namespace Common.Entities.Migrations
{
    public sealed partial class DatabaseMaintenance : DbMigration
    {
        public const string Up_Sql = @"IF OBJECT_ID(N'dbo.database_maintenance', N'U') IS NULL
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
    INSERT dbo.database_maintenance (id, cleanup_enabled, retention_days, revision) VALUES (1, 0, 365, 0);";

        // Only a module owned by the protected schema can check for bodies and summaries without granting
        // the maintenance identity access to their text. Both foreign keys would otherwise cascade.
        public const string Interaction_Sql = @"IF OBJECT_ID(N'conversation_content.prune_interaction_history', N'P') IS NULL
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
END;');";

        public override void Up()
        {
            Sql(Up_Sql, suppressTransaction: true);
            Sql(Interaction_Sql, suppressTransaction: true);
        }

        public override void Down()
        {
            Sql("DROP PROCEDURE IF EXISTS conversation_content.prune_interaction_history;");
            Sql("DROP TABLE IF EXISTS dbo.database_maintenance;");
        }
    }
}

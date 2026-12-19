using System.Data.Entity.Migrations;

namespace Common.Entities.Migrations
{
    /// <summary>
    /// Adds a single-row checkpoint for the legacy time-only mapping repair (#847).
    /// No index build or data rewrite on the Copilot tables is required.
    /// On 1M synthetic mappings, an empty due page used 323 logical reads (25 ms) instead of
    /// 4,884 (96 ms); a cooldown cycle used two checkpoint reads and did not access the mappings.
    /// </summary>
    public sealed partial class CheckpointCopilotTurnRepair : DbMigration
    {
        public const string Up_Sql = @"IF OBJECT_ID(N'dbo.copilot_turn_repair_checkpoint', N'U') IS NULL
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
END;";

        public override void Up() => Sql(Up_Sql, suppressTransaction: true);

        public override void Down() => Sql(@"IF OBJECT_ID(N'dbo.copilot_turn_repair_checkpoint', N'U') IS NOT NULL
    DROP TABLE dbo.copilot_turn_repair_checkpoint;", suppressTransaction: true);
    }
}

namespace Common.Entities.Migrations
{
    using System.Data.Entity.Migrations;

    /// <summary>Records the offset for future installs without interpreting historical wall-clock readings.</summary>
    public sealed partial class RecordInstallLogOffset : DbMigration
    {
        public const string Up_Sql = @"
IF OBJECT_ID(N'dbo.sys_configs', N'U') IS NULL
    THROW 51000, N'RecordInstallLogOffset: NOT applied - sys_configs is missing.', 1;

IF COL_LENGTH(N'dbo.sys_configs', N'date_applied_with_offset') IS NULL
    ALTER TABLE dbo.sys_configs ADD date_applied_with_offset datetimeoffset(7) NULL;

IF NOT EXISTS (SELECT 1 FROM sys.columns
               WHERE object_id = OBJECT_ID(N'dbo.sys_configs')
                 AND name = N'date_applied_with_offset' AND user_type_id = TYPE_ID(N'datetimeoffset')
                 AND scale = 7 AND is_nullable = 1 AND default_object_id = 0)
    THROW 51000, N'RecordInstallLogOffset: NOT applied - expected date_applied_with_offset datetimeoffset(7) NULL with no default.', 1;";

        public override void Up() => Sql(Up_Sql, suppressTransaction: true);

        public override void Down() => Sql(@"
IF COL_LENGTH(N'dbo.sys_configs', N'date_applied_with_offset') IS NOT NULL
    ALTER TABLE dbo.sys_configs DROP COLUMN date_applied_with_offset;");
    }
}

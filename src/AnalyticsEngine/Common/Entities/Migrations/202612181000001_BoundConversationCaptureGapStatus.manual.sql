/*
202612181000001_BoundConversationCaptureGapStatus
Run as dbo/db_owner, outside a transaction, after 202612180900001_AddTeamsScoredMessageCount.manual.sql.
Bounds the work to check capture gaps. When the cap is reached, counts are lower bounds, not proof of full coverage.
No table rewrite, index build, storage growth or permission changes.
Usually seconds at any table size; active readers can delay the procedure's schema lock.
Pause portal reads, apply the upgrade, and deploy the matching portal before resuming reads. Safe to re-run.
*/
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET XACT_ABORT ON;
IF @@TRANCOUNT > 0 OR OBJECT_ID(N'dbo.__MigrationHistory', N'U') IS NULL
BEGIN
 RAISERROR(N'BoundConversationCaptureGapStatus: NOT stamped - run outside a transaction on an upgraded analytics database.', 16, 1);
 SET NOEXEC ON;
END;
IF ISNULL(HAS_PERMS_BY_NAME(NULL, N'DATABASE', N'CONTROL'), 0) <> 1
BEGIN
 RAISERROR(N'BoundConversationCaptureGapStatus: NOT stamped - CONTROL on the database is required.', 16, 1);
 SET NOEXEC ON;
END;
GO

IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory
               WHERE MigrationId = N'202612180900001_AddTeamsScoredMessageCount'
                 AND ContextKey = N'Common.Entities.Migrations.Configuration')
BEGIN
 RAISERROR(N'BoundConversationCaptureGapStatus: NOT stamped - apply 202612180900001_AddTeamsScoredMessageCount first.', 16, 1);
 SET NOEXEC ON;
END;
GO

BEGIN TRY
IF NOT EXISTS (
 SELECT 1 FROM sys.indexes i
 JOIN sys.index_columns k ON k.object_id = i.object_id AND k.index_id = i.index_id AND k.key_ordinal = 1
 WHERE i.object_id = OBJECT_ID(N'conversation_content.capture_gaps', N'U')
  AND i.name = N'IX_conversation_content_capture_gaps_newest_created_utc'
  AND i.type = 2 AND i.is_unique = 0 AND i.is_disabled = 0 AND i.is_hypothetical = 0 AND i.has_filter = 0
  AND k.column_id = COLUMNPROPERTY(i.object_id, N'newest_created_utc', 'ColumnId') AND k.is_descending_key = 0
  AND NOT EXISTS (SELECT 1 FROM sys.index_columns c
   WHERE c.object_id = i.object_id AND c.index_id = i.index_id AND c.key_ordinal > 1)
  AND EXISTS (SELECT 1 FROM sys.index_columns c
   WHERE c.object_id = i.object_id AND c.index_id = 1 AND c.key_ordinal = 1 AND c.is_descending_key = 0
    AND COL_NAME(c.object_id, c.column_id) = N'id')
  AND NOT EXISTS (SELECT 1 FROM sys.index_columns c
   WHERE c.object_id = i.object_id AND c.index_id = 1 AND c.key_ordinal > 1)
  AND 3 = (SELECT COUNT(*) FROM sys.index_columns c
   WHERE c.object_id = i.object_id AND c.index_id = i.index_id AND c.is_included_column = 1
    AND COL_NAME(c.object_id, c.column_id) IN (N'content_kind', N'oldest_created_utc', N'items')))
 THROW 51100, N'BoundConversationCaptureGapStatus: NOT stamped - the capture_gaps covering index is missing or has changed.', 1;
END TRY
BEGIN CATCH
 DECLARE @error nvarchar(2048) = ERROR_MESSAGE();
 RAISERROR(N'%s', 16, 1, @error);
 SET NOEXEC ON;
END CATCH;
GO

CREATE OR ALTER PROCEDURE conversation_content.get_content_status
 @from_utc datetime = NULL,
 @to_utc datetime = NULL,
 @user_id int = NULL
AS
BEGIN
 SET NOCOUNT ON;
 DECLARE @is_reader bit = CASE WHEN ISNULL(IS_MEMBER(N'conversation_content_reader'), 0) = 1
                                 OR DATABASE_PRINCIPAL_ID() = 1 THEN 1 ELSE 0 END;
 DECLARE @is_auditor bit = CASE WHEN ISNULL(IS_MEMBER(N'conversation_content_auditor'), 0) = 1 THEN 1 ELSE 0 END;
 DECLARE @is_service bit = CASE WHEN ISNULL(IS_MEMBER(N'conversation_content_service'), 0) = 1
                                  OR ISNULL(IS_MEMBER(N'db_owner'), 0) = 1 THEN 1 ELSE 0 END;
 IF @is_reader = 0 AND @is_auditor = 0 AND @is_service = 0
  THROW 51161, N'get_content_status: needs membership of conversation_content_reader, conversation_content_auditor or conversation_content_service.', 1;
 IF (@from_utc IS NULL AND @to_utc IS NOT NULL) OR (@from_utc IS NOT NULL AND (@to_utc IS NULL OR @to_utc <= @from_utc))
  THROW 51162, N'get_content_status: give both @from_utc and @to_utc, with @from_utc first, or neither.', 1;
 DECLARE @now datetime2(0) = SYSUTCDATETIME();
 DECLARE @oldest_body datetime = (SELECT MIN(created_utc) FROM conversation_content.interaction_bodies);
 DECLARE @oldest_summary datetime = (SELECT MIN(created_utc) FROM conversation_content.response_summaries);
 DECLARE @oldest_content datetime = CASE WHEN @oldest_body IS NULL OR @oldest_summary < @oldest_body
                                         THEN @oldest_summary ELSE @oldest_body END;
 DECLARE @oldest_audit datetime2(3) = (SELECT MIN(requested_utc) FROM conversation_content.read_audit);
 -- Read capture_state and gap counts in one statement so a completed pass cannot overtake the gap check under RCSI.
 SELECT
  CAST(CASE WHEN c.singleton IS NULL THEN 0 ELSE 1 END AS bit) AS state_recorded,
  CAST(ISNULL(c.full_capture_enabled, 0) AS bit) AS full_capture_enabled,
  CAST(ISNULL(c.summaries_enabled, 0) AS bit) AS summaries_enabled,
  c.retention_days, c.full_capture_since_utc, c.summaries_since_utc, c.summary_model_deployment,
  c.audit_retention_days, c.last_cycle_utc, c.covered_from_utc, c.last_expiry_utc, c.last_audit_expiry_utc,
  ISNULL(c.failed_bodies, 0) AS failed_bodies, ISNULL(c.failed_summaries, 0) AS failed_summaries,
  c.last_capture_failure_utc,
  CASE WHEN c.content_lost_before_utc > DATEADD(DAY, -c.retention_days, @now) THEN c.content_lost_before_utc
       ELSE CAST(DATEADD(DAY, -c.retention_days, @now) AS datetime2(7)) END AS retained_from_utc,
  @oldest_body AS oldest_body_utc,
  (SELECT MAX(created_utc) FROM conversation_content.interaction_bodies) AS newest_body_utc,
  @oldest_summary AS oldest_summary_utc,
  (SELECT MAX(created_utc) FROM conversation_content.response_summaries) AS newest_summary_utc,
  CASE WHEN c.retention_days IS NULL OR @oldest_content IS NULL
            OR @oldest_content >= DATEADD(DAY, -c.retention_days, @now) THEN 0
       ELSE DATEDIFF(HOUR, @oldest_content, DATEADD(DAY, -c.retention_days, @now)) END AS content_overdue_hours,
  @oldest_audit AS oldest_audit_utc,
  CASE WHEN ISNULL(c.audit_retention_days, 0) = 0 OR @oldest_audit IS NULL
            OR @oldest_audit >= DATEADD(DAY, -c.audit_retention_days, @now) THEN 0
       ELSE DATEDIFF(HOUR, @oldest_audit, DATEADD(DAY, -c.audit_retention_days, @now)) END AS audit_overdue_hours,
  CASE WHEN @from_utc IS NOT NULL THEN g.body_items END AS period_body_gap_items,
  CASE WHEN @from_utc IS NOT NULL THEN g.summary_items END AS period_summary_gap_items,
  ur.read_from_utc AS user_read_from_utc, ur.read_to_utc AS user_read_to_utc,
  @is_reader AS caller_is_reader, @is_auditor AS caller_is_auditor, @is_service AS caller_is_service,
  CAST(CASE WHEN g.candidates = 4097 THEN 1 ELSE 0 END AS bit) AS period_gap_items_lower_bound
 FROM (SELECT 1 AS one) AS o
 LEFT JOIN conversation_content.capture_state c ON c.singleton = 1
 LEFT JOIN conversation_content.user_reads ur ON ur.user_id = @user_id
 CROSS JOIN (
  SELECT COUNT(*) AS candidates,
   ISNULL(SUM(CASE WHEN s.content_kind = 1 AND s.oldest_created_utc < @to_utc
                   THEN CAST(s.items AS bigint) ELSE 0 END), 0) AS body_items,
   ISNULL(SUM(CASE WHEN s.content_kind = 2 AND s.oldest_created_utc < @to_utc
                   THEN CAST(s.items AS bigint) ELSE 0 END), 0) AS summary_items
  FROM (
   -- Apply the overlap test after TOP so a sparse window cannot force the seek to read past the cap.
   SELECT TOP (CASE WHEN @from_utc IS NULL THEN 0 ELSE 4097 END) content_kind, oldest_created_utc, items
   FROM conversation_content.capture_gaps WITH (FORCESEEK (IX_conversation_content_capture_gaps_newest_created_utc (newest_created_utc)))
   WHERE newest_created_utc >= @from_utc
   ORDER BY newest_created_utc, id
  ) s
 ) g OPTION (MAXDOP 1);
END;
GO

IF OBJECT_DEFINITION(OBJECT_ID(N'conversation_content.get_content_status', N'P')) IS NULL
 OR OBJECT_DEFINITION(OBJECT_ID(N'conversation_content.get_content_status', N'P')) NOT LIKE N'%AS period_gap_items_lower_bound%'
BEGIN
 RAISERROR(N'BoundConversationCaptureGapStatus: NOT stamped - the bounded status procedure was not installed.', 16, 1);
 SET NOEXEC ON;
END;
GO

IF NOT EXISTS (SELECT 1 FROM dbo.__MigrationHistory
               WHERE MigrationId = N'202612181000001_BoundConversationCaptureGapStatus'
                 AND ContextKey = N'Common.Entities.Migrations.Configuration')
 INSERT dbo.__MigrationHistory (MigrationId, ContextKey, Model, ProductVersion)
 SELECT N'202612181000001_BoundConversationCaptureGapStatus', ContextKey, Model, ProductVersion
 FROM dbo.__MigrationHistory WHERE MigrationId = N'202612180900001_AddTeamsScoredMessageCount'
 AND ContextKey = N'Common.Entities.Migrations.Configuration';
GO
SET NOEXEC OFF;

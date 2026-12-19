-- Bounded, restart-safe repairs supported by persisted facts (#639 / #699).
-- Safe to run manually or once per importer cycle; no parameters and no schema changes.
-- Turn repair needs the CheckpointCopilotTurnRepair migration. For a manual sweep, rerun
-- while ScannedTurnMappings is 50,000, even if RestoredTurns is zero.
-- Origin is recoverable only for recognised stored identities. A bare GUID, SPO_ id, display
-- name or a legacy false flag cannot prove Microsoft origin. Leave those states untouched.
-- No credit totals are computed here: old zero-estimate JSON omitted response counts, and
-- Messages may survive in audit_events.event_data (CopilotEventData only); the original top-level
-- AppIdentity / AgentPlatform do not. CopilotHistoricalRepair can replay the retained subset in
-- explicit bounded UTC windows, but only prices agents whose kind is still provable.
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @classified int = 0, @restored int = 0, @scanned int = 0;

IF OBJECT_ID('dbo.copilot_agents', 'U') IS NOT NULL
BEGIN
    UPDATE TOP (1000) a
    SET is_custom_agent = CASE WHEN k.agent_id LIKE N'Copilot.M365Copilot.%' THEN 0 ELSE 1 END
    FROM dbo.copilot_agents AS a
    CROSS APPLY (SELECT LTRIM(RTRIM(a.agent_id)) COLLATE Latin1_General_CI_AS AS agent_id) AS k
    WHERE a.is_custom_agent IS NULL
      AND (k.agent_id LIKE N'CopilotStudio.%'
           OR k.agent_id LIKE N'Copilot.Studio.%'
           OR k.agent_id LIKE N'Copilot.M365Copilot.%');
    SET @classified = @@ROWCOUNT;
END

IF OBJECT_ID('dbo.copilot_chat_duplicates', 'U') IS NOT NULL
BEGIN
    IF OBJECT_ID(N'dbo.copilot_turn_repair_checkpoint', N'U') IS NULL
        THROW 51000, 'Historical Copilot turn repair requires the CheckpointCopilotTurnRepair database upgrade.', 1;

    -- A same-host record within ten seconds is not proof of an extra record of one turn.
    -- Restore its count, without moving/deleting chats or resources. Already-deleted DLP copies
    -- cannot be recovered from these mappings; replay source records if still retained.
    DECLARE @ownTransaction bit = IIF(@@TRANCOUNT = 0, 1, 0);
    BEGIN TRY
        IF @ownTransaction = 1 BEGIN TRANSACTION;

        DECLARE @lock int;
        EXEC @lock = sys.sp_getapplock @Resource = N'HistoricalCopilotTurnRepair',
            @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 0;
        IF @lock < -1
            THROW 51000, 'Could not lock the historical Copilot turn repair checkpoint.', 1;

        IF @lock >= 0
        BEGIN
            DECLARE @after uniqueidentifier, @through uniqueidentifier, @nextSweepUtc datetime2(0);
            SELECT @after = after_event_id, @through = through_event_id, @nextSweepUtc = next_sweep_utc
            FROM dbo.copilot_turn_repair_checkpoint WHERE id = 1;

            IF @nextSweepUtc IS NULL OR @nextSweepUtc <= SYSUTCDATETIME()
            BEGIN
                -- Walk the clustered event-id key, not matching rows. A fixed upper key lets the
                -- pass finish while writers run. The next pass catches inserts behind the cursor,
                -- including reason-2 rows committed by older writers during a rolling upgrade.
                IF @through IS NULL
                    SELECT TOP (1) @through = event_id FROM dbo.copilot_chat_duplicates ORDER BY event_id DESC;

                DECLARE @pageEnd uniqueidentifier, @matches int;
                IF @through IS NOT NULL
                BEGIN
                    -- Keep the start bound seekable even when there is no cursor. The residual
                    -- excludes at most the single prior key, while a first page includes GUID zero.
                    DECLARE @from uniqueidentifier = COALESCE(@after, '00000000-0000-0000-0000-000000000000');
                    SELECT @pageEnd = MAX(event_id), @scanned = COUNT(*),
                           @matches = COALESCE(SUM(CASE WHEN reason = 2 THEN 1 ELSE 0 END), 0)
                    FROM (
                        SELECT TOP (50000) event_id, reason
                        FROM dbo.copilot_chat_duplicates WITH (FORCESEEK)
                        WHERE event_id >= @from AND event_id <= @through
                          AND (@after IS NULL OR event_id <> @after)
                        ORDER BY event_id
                    ) AS page
                    OPTION (RECOMPILE, MAXDOP 1);

                    IF @matches > 0
                    BEGIN
                        -- Bound the delete's reads as well as its writes, and check reason again:
                        -- a concurrent import can promote an old mapping to a supported pair.
                        ;WITH page AS (
                            SELECT TOP (50000) reason
                            FROM dbo.copilot_chat_duplicates
                            WHERE event_id >= @from AND event_id <= @pageEnd
                              AND (@after IS NULL OR event_id <> @after)
                            ORDER BY event_id
                        )
                        DELETE FROM page WHERE reason = 2
                        OPTION (RECOMPILE, MAXDOP 1);
                        SET @restored = @@ROWCOUNT;
                    END;
                END;

                IF @scanned < 50000 OR @pageEnd = @through
                BEGIN
                    SET @pageEnd = NULL;
                    SET @through = NULL;
                    SET @nextSweepUtc = DATEADD(day, 1, SYSUTCDATETIME());
                END
                ELSE
                    SET @nextSweepUtc = NULL;

                UPDATE dbo.copilot_turn_repair_checkpoint
                SET after_event_id = @pageEnd, through_event_id = @through, next_sweep_utc = @nextSweepUtc
                WHERE id = 1;
                IF @@ROWCOUNT = 0
                    INSERT dbo.copilot_turn_repair_checkpoint (id, after_event_id, through_event_id, next_sweep_utc)
                    VALUES (1, @pageEnd, @through, @nextSweepUtc);
            END;
        END;

        IF @ownTransaction = 1 COMMIT;
    END TRY
    BEGIN CATCH
        IF @ownTransaction = 1 AND XACT_STATE() <> 0 ROLLBACK;
        THROW;
    END CATCH;
END

SELECT @classified AS ClassifiedAgents, @restored AS RestoredTurns, @scanned AS ScannedTurnMappings;

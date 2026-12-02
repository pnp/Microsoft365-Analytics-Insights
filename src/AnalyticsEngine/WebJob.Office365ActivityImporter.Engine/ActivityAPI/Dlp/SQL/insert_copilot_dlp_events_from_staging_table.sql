-- Merge staged Copilot DLP policy matches into normalised tables.
--
-- Source: the PolicyDetails / Status carried on AccessedResources inside a CopilotInteraction audit
-- record. This is the ONLY place a DLP block can be attributed to a specific Copilot agent - DLP
-- policies scoped to the "Microsoft 365 Copilot and Copilot Chat" location do not emit standalone
-- DlpRuleMatch records on the DLP.All feed, and those that do emit carry no agent identity.
-- https://learn.microsoft.com/en-us/purview/audit-copilot
--
-- is_blocked arrives already decided (see CopilotDlpRules / CopilotDlpLogTempEntity). This script
-- deliberately contains NO classification logic, so there is exactly one implementation of
-- "what counts as a block" and it is the unit-tested C# one.
--
-- The importer only runs this script when it has staged rows, so a missing table means the database is behind
-- the importer: fail the batch rather than discard the rows. A failed batch's content blob is not checkpointed,
-- so these interactions are imported again once the database has been upgraded. (This used to skip the rows
-- silently; the batch then counted as saved and its blob was checkpointed, which made the loss permanent.)
IF OBJECT_ID('dbo.copilot_dlp_events', 'U') IS NULL
   OR OBJECT_ID('dbo.dlp_policies', 'U') IS NULL
   OR OBJECT_ID('dbo.dlp_rules', 'U') IS NULL
   OR OBJECT_ID('dbo.dlp_actions', 'U') IS NULL
   OR OBJECT_ID('dbo.copilot_chat_duplicates', 'U') IS NULL
BEGIN
    ;THROW 50001, N'Database upgrade required: a Copilot DLP table (copilot_dlp_events, dlp_policies, dlp_rules, dlp_actions or copilot_chat_duplicates) is missing, so this batch''s Copilot DLP policy matches cannot be saved. Upgrade the database with the installer; the affected audit content is retried automatically and nothing is lost while it is within the import look-back window.', 1;
END

-- 1. Upsert policies. LEFT() to the column widths so an unexpectedly long name truncates rather than
--    failing the whole batch: losing the tail of a policy name is recoverable, losing the import is not.
INSERT INTO dlp_policies (policy_id, [name])
SELECT d.policy_id, d.policy_name
FROM (
    SELECT LEFT(i.policy_id, 200) AS policy_id,
           MAX(LEFT(i.policy_name, 400)) AS policy_name
    FROM [${STAGING_TABLE_ACTIVITY}] i
    WHERE i.policy_id IS NOT NULL
    GROUP BY LEFT(i.policy_id, 200)
) d
WHERE NOT EXISTS (SELECT 1 FROM dlp_policies p WHERE p.policy_id = d.policy_id);


-- 2. Backfill a policy display-name that arrived empty the first time we saw the policy.
UPDATE p
SET [name] = d.policy_name
FROM dlp_policies p
INNER JOIN (
    SELECT LEFT(i.policy_id, 200) AS policy_id,
           MAX(LEFT(i.policy_name, 400)) AS policy_name
    FROM [${STAGING_TABLE_ACTIVITY}] i
    WHERE i.policy_id IS NOT NULL AND i.policy_name IS NOT NULL
    GROUP BY LEFT(i.policy_id, 200)
) d ON d.policy_id = p.policy_id
WHERE p.[name] IS NULL;


-- 3. Upsert rules, linked to their policy.
INSERT INTO dlp_rules (rule_id, [name], dlp_policy_id, severity, rule_mode)
SELECT d.rule_id, d.rule_name, p.id, d.severity, d.rule_mode
FROM (
    SELECT LEFT(i.rule_id, 200) AS rule_id,
           MAX(LEFT(i.rule_name, 400)) AS rule_name,
           MAX(LEFT(i.policy_id, 200)) AS policy_id,
           MAX(LEFT(i.severity, 50)) AS severity,
           MAX(LEFT(i.rule_mode, 50)) AS rule_mode
    FROM [${STAGING_TABLE_ACTIVITY}] i
    WHERE i.rule_id IS NOT NULL
    GROUP BY LEFT(i.rule_id, 200)
) d
LEFT JOIN dlp_policies p ON p.policy_id = d.policy_id
WHERE NOT EXISTS (SELECT 1 FROM dlp_rules r WHERE r.rule_id = d.rule_id);


-- 4. Keep rule metadata current. An admin can retune a rule - most importantly switching it between
--    "Audit only" and "Enforce" - and the newest observation is the truthful one.
UPDATE r
SET [name] = COALESCE(d.rule_name, r.[name]),
    severity = COALESCE(d.severity, r.severity),
    rule_mode = COALESCE(d.rule_mode, r.rule_mode),
    dlp_policy_id = COALESCE(r.dlp_policy_id, p.id)
FROM dlp_rules r
INNER JOIN (
    SELECT LEFT(i.rule_id, 200) AS rule_id,
           MAX(LEFT(i.rule_name, 400)) AS rule_name,
           MAX(LEFT(i.policy_id, 200)) AS policy_id,
           MAX(LEFT(i.severity, 50)) AS severity,
           MAX(LEFT(i.rule_mode, 50)) AS rule_mode
    FROM [${STAGING_TABLE_ACTIVITY}] i
    WHERE i.rule_id IS NOT NULL
    GROUP BY LEFT(i.rule_id, 200)
) d ON d.rule_id = r.rule_id
LEFT JOIN dlp_policies p ON p.policy_id = d.policy_id;


-- 5. Upsert the small action lookup ("BlockAccess", "NotifyUser", ...).
INSERT INTO dlp_actions ([name])
SELECT DISTINCT LEFT(i.action_name, 100)
FROM [${STAGING_TABLE_ACTIVITY}] i
WHERE i.action_name IS NOT NULL
  AND NOT EXISTS (SELECT 1 FROM dlp_actions a WHERE a.[name] = LEFT(i.action_name, 100));


-- 6. Insert the match rows.
--
--    INNER JOIN copilot_chats: the FK requires the interaction to exist. It normally does - this script
--    runs after the shared Copilot merge that creates the chat rows from the same batch - but joining
--    rather than assuming means a chat that was filtered out upstream (out-of-scope user, say) drops its
--    DLP rows quietly instead of failing the batch on a foreign-key violation.
--
--    The resource dimensions are LEFT JOINed, never inserted here: the same accessed resources were
--    already dimensioned by the shared Copilot merge for this batch, so re-inserting them would be a
--    second, divergent implementation of that upsert.
--
--    De-duplicated on the full tuple with a NULL-safe INTERSECT, keyed on copilot_chat_id so the check
--    seeks the handful of rows for one interaction rather than scanning the table. The importer re-reads
--    a rolling look-back window, so the same interaction comes back through this merge on later cycles
--    and MUST NOT accumulate duplicate rows - every count on this table is a COUNT of these rows.
--
--    And once per TURN (issue #699). Both audit records of one Microsoft 365 Copilot turn with a Copilot
--    Studio agent can carry the same AccessedResources entry, and so the same block. The Copilot merge,
--    which runs first, records which record is an extra record of a turn in copilot_chat_duplicates. A
--    match already stored on another record of the same turn is not stored again, and when both records
--    arrive in this batch the one counted as the turn keeps it. A match only one record carries is kept.
SELECT DISTINCT
        i.event_id,
        p.id AS dlp_policy_id,
        r.id AS dlp_rule_id,
        a.id AS dlp_action_id,
        rname.id AS resource_name_id,
        rtype.id AS resource_type_id,
        slabel.id AS sensitivity_label_id,
        i.is_blocked,
        -- Keep the raw staging name: it proves which old NULL-name projection this replay can replace.
        CASE WHEN rname.[name] <> i.resource_name THEN 1 ELSE 0 END AS name_was_normalised
    INTO #staged_copilot_dlp
    FROM [${STAGING_TABLE_ACTIVITY}] i
    INNER JOIN copilot_chats c ON c.event_id = i.event_id
    LEFT JOIN dlp_policies p ON p.policy_id = LEFT(i.policy_id, 200)
    LEFT JOIN dlp_rules r ON r.rule_id = LEFT(i.rule_id, 200)
    LEFT JOIN dlp_actions a ON a.[name] = LEFT(i.action_name, 100)
    -- Exactly the shared Copilot merge's Unicode-preserving normalisation; never convert to varchar.
    LEFT JOIN copilot_event_accessed_resource_names rname ON rname.[name] = LEFT(i.resource_name, 850)
    LEFT JOIN copilot_event_accessed_resource_types rtype ON rtype.[name] = i.resource_type
    LEFT JOIN sensitivity_labels slabel ON slabel.label_id = i.sensitivity_label_id;

CREATE CLUSTERED INDEX IX_staged_copilot_dlp_event ON #staged_copilot_dlp (event_id);

BEGIN TRY
BEGIN TRANSACTION;

-- Older builds resolved an overlong name to NULL. Merely fixing the join would add a second match
-- on replay. The manager stages all matches from each source event, so retire only that event's old
-- NULL projection when its raw payload now proves the long-name match, with every other tuple key
-- unchanged. If this payload also contains a genuinely unresolved/unnamed match of that tuple, keep
-- the NULL row: unknown is not a wildcard. Never infer attribution from a non-replayed turn mate.
-- This is bounded by the staged event ids and their copilot_chat_id-indexed matches, not tenant history.
DELETE x
FROM #staged_copilot_dlp s
INNER JOIN copilot_dlp_events x ON x.copilot_chat_id = s.event_id
WHERE s.name_was_normalised = 1
  AND x.resource_name_id IS NULL
  AND EXISTS (
      SELECT x.dlp_policy_id, x.dlp_rule_id, x.dlp_action_id,
             x.resource_type_id, x.sensitivity_label_id, x.is_blocked
      INTERSECT
      SELECT s.dlp_policy_id, s.dlp_rule_id, s.dlp_action_id,
             s.resource_type_id, s.sensitivity_label_id, s.is_blocked
  )
  AND NOT EXISTS (
      SELECT 1 FROM #staged_copilot_dlp unresolved
      WHERE unresolved.event_id = s.event_id AND unresolved.resource_name_id IS NULL
        AND EXISTS (
            SELECT unresolved.dlp_policy_id, unresolved.dlp_rule_id, unresolved.dlp_action_id,
                   unresolved.resource_type_id, unresolved.sensitivity_label_id, unresolved.is_blocked
            INTERSECT
            SELECT s.dlp_policy_id, s.dlp_rule_id, s.dlp_action_id,
                   s.resource_type_id, s.sensitivity_label_id, s.is_blocked
        )
  );

;WITH per_turn AS (
    SELECT s.*,
           ROW_NUMBER() OVER (
               PARTITION BY COALESCE(dup.counted_event_id, s.event_id),
                            s.dlp_policy_id, s.dlp_rule_id, s.dlp_action_id,
                            s.resource_name_id, s.resource_type_id, s.sensitivity_label_id, s.is_blocked
               ORDER BY CASE WHEN dup.event_id IS NULL THEN 0 ELSE 1 END, s.event_id) AS turn_copy
    FROM #staged_copilot_dlp s
    LEFT JOIN copilot_chat_duplicates dup ON dup.event_id = s.event_id
)
INSERT INTO copilot_dlp_events
    (copilot_chat_id, dlp_policy_id, dlp_rule_id, dlp_action_id,
     resource_name_id, resource_type_id, sensitivity_label_id, is_blocked)
SELECT s.event_id, s.dlp_policy_id, s.dlp_rule_id, s.dlp_action_id,
       s.resource_name_id, s.resource_type_id, s.sensitivity_label_id, s.is_blocked
FROM per_turn s
WHERE s.turn_copy = 1
  AND NOT EXISTS (
    SELECT 1
    FROM copilot_dlp_events x
    WHERE x.copilot_chat_id = s.event_id
      AND EXISTS (
          SELECT x.dlp_policy_id, x.dlp_rule_id, x.dlp_action_id,
                 x.resource_name_id, x.resource_type_id, x.sensitivity_label_id, x.is_blocked
          INTERSECT
          SELECT s.dlp_policy_id, s.dlp_rule_id, s.dlp_action_id,
                 s.resource_name_id, s.resource_type_id, s.sensitivity_label_id, s.is_blocked
      )
)
  -- The other records of the same turn: the record it is counted on and its other extra records, or,
  -- for the counted record, its extra records.
  AND NOT EXISTS (
    SELECT 1
    FROM (
        SELECT d.counted_event_id AS mate_event_id
        FROM copilot_chat_duplicates d
        WHERE d.event_id = s.event_id
        UNION ALL
        SELECT other.event_id
        FROM copilot_chat_duplicates d
        INNER JOIN copilot_chat_duplicates other ON other.counted_event_id = d.counted_event_id
        WHERE d.event_id = s.event_id AND other.event_id <> s.event_id
        UNION ALL
        SELECT d.event_id
        FROM copilot_chat_duplicates d
        WHERE d.counted_event_id = s.event_id
    ) AS mates
    INNER JOIN copilot_dlp_events x ON x.copilot_chat_id = mates.mate_event_id
    WHERE EXISTS (
          SELECT x.dlp_policy_id, x.dlp_rule_id, x.dlp_action_id,
                 x.resource_name_id, x.resource_type_id, x.sensitivity_label_id, x.is_blocked
          INTERSECT
          SELECT s.dlp_policy_id, s.dlp_rule_id, s.dlp_action_id,
                 s.resource_name_id, s.resource_type_id, s.sensitivity_label_id, s.is_blocked
      )
);

COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;

DROP TABLE #staged_copilot_dlp;

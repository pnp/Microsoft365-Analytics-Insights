using System.Data.Entity.Migrations;

namespace Common.Entities.Migrations
{
    /// <summary>
    /// #1000. Add a conservative rendered-text trigram filter to each newly captured eligible body.
    /// A metadata-only nullable column, not an index build or a backfill. No independent lifetime or access path.
    /// </summary>
    /// <remarks>
    /// Synthetic LocalDB, 20k retained messages, median of three warm store + renderer runs (#1000).
    /// The date and clustered body seeks remain. For an absent word, 2k messages: 144,781 to 64,689
    /// logical reads, 2,234 to 186 ms; 20k: 1,543,187 to 672,463 reads, 22,960 to 1,431 ms.
    /// At 20k a rare word took 880,365 reads / 3,445 ms instead of 1,543,187 / 23,567 ms.
    /// Verified hits matched. Body storage grew from 27,632 to 32,768 KiB; no existing rows rewritten.
    /// </remarks>
    public sealed partial class FilterConversationSearch : DbMigration
    {
        public const string MigrationId = "202612282000001_FilterConversationSearch";

        public const string Prepare_Sql = @"
IF ISNULL(HAS_PERMS_BY_NAME(NULL, N'DATABASE', N'CONTROL'), 0) <> 1
 OR OBJECT_ID(N'conversation_content.capture_interaction_bodies', N'P') IS NULL
 OR OBJECT_ID(N'conversation_content.list_threads', N'P') IS NULL
 OR OBJECT_ID(N'conversation_content.validate_install', N'P') IS NULL
BEGIN
 RAISERROR(N'FilterConversationSearch: NOT stamped - run as dbo or db_owner after IndexCopilotPromptSentiment.', 16, 1);
 SET NOEXEC ON;
END;
";

        public const string Column_Sql = @"
RAISERROR(N'FilterConversationSearch: adding the optional search filter without rewriting retained messages.', 0, 1) WITH NOWAIT;
IF COL_LENGTH(N'conversation_content.interaction_bodies', N'search_filter_v1') IS NULL
 EXEC (N'ALTER TABLE conversation_content.interaction_bodies ADD search_filter_v1 varbinary(256) NULL;') AS USER = 'dbo';
IF TYPE_ID(N'conversation_content.search_filter_list') IS NULL
 EXEC (N'CREATE TYPE conversation_content.search_filter_list AS TABLE
  (interaction_id bigint NOT NULL PRIMARY KEY, bits binary(256) NOT NULL);');
GRANT EXECUTE, REFERENCES ON TYPE::conversation_content.search_filter_list TO conversation_content_service;
";

        // The optional, keyed TVP is empty for an old importer. Only the existing atomic body insert writes a filter.
        public static readonly string CaptureBodies_Sql = WidenCopilotInteractionIds.CaptureBodies_Sql
            .Replace("@captured int = NULL OUTPUT", @"@captured int = NULL OUTPUT,
 @filters_v1 conversation_content.search_filter_list READONLY")
            .Replace("char_count, body, capture_version)", "char_count, body, capture_version, search_filter_v1)")
            .Replace("b.body, @capture_version", "b.body, @capture_version, f.bits")
            .Replace("FROM @bodies b", @"FROM @bodies b
 LEFT JOIN @filters_v1 f ON f.interaction_id = b.interaction_id");

        private const string Probe_Sql = @"
 -- Search filter contract v1. Only this portal candidate mode uses the derived bits.
 -- ConversationSearchFilter projects ASCII onto the letters a=1..z=26, ignoring everything else.
 -- Probe up to four trigrams, but check the ENTIRE term for non-ASCII before enabling any rejection.
 DECLARE @first int = 0, @second int = 0, @letter int, @pos int = 1, @gram int, @grams int = 0,
  @g1 int = NULL, @g2 int = NULL, @g3 int = NULL, @g4 int = NULL;
 IF @render_candidates = 1
 WHILE @pos <= DATALENGTH(@needle) / 2
 BEGIN
  SET @letter = UNICODE(SUBSTRING(@needle COLLATE Latin1_General_100_BIN2, @pos, 1));
  IF @letter > 127
  BEGIN
   SET @g1 = NULL;
   BREAK;
  END;
  SET @pos += 1;
  SET @letter = (@letter | 32) - 96;
  IF @letter NOT BETWEEN 1 AND 26 CONTINUE;
  IF @first <> 0 AND @grams < 4
  BEGIN
   SET @gram = ((@first * 31 + @second) * 31 + @letter) % 2048;
   SET @grams += 1;
   IF @grams = 1 SET @g1 = @gram;
   IF @grams = 2 SET @g2 = @gram;
   IF @grams = 3 SET @g3 = @gram;
   IF @grams = 4 SET @g4 = @gram;
  END;
  SELECT @first = @second, @second = @letter;
 END;
";

        private const string Filter_Sql = @"
    OUTER APPLY (SELECT CASE WHEN @g1 IS NOT NULL AND DATALENGTH(b.search_filter_v1) = 256 AND
      ((CONVERT(int, SUBSTRING(b.search_filter_v1, @g1 / 8 + 1, 1)) & POWER(2, @g1 % 8)) = 0
       OR (CONVERT(int, SUBSTRING(b.search_filter_v1, @g2 / 8 + 1, 1)) & POWER(2, @g2 % 8)) = 0
       OR (CONVERT(int, SUBSTRING(b.search_filter_v1, @g3 / 8 + 1, 1)) & POWER(2, @g3 % 8)) = 0
       OR (CONVERT(int, SUBSTRING(b.search_filter_v1, @g4 / 8 + 1, 1)) & POWER(2, @g4 % 8)) = 0)
      THEN 1 ELSE 0 END AS rejected) probe
    OUTER APPLY (SELECT CASE WHEN probe.rejected = 0 AND (@render_candidates = 0 OR b.content_format NOT IN (2, 3))";

        // Keep the existing raw SQL modes, pinned keyset, byte and rendering budgets and independent summaries.
        public static readonly string ListThreads_Sql = WidenCopilotInteractionIds.ListThreads_Sql
            .Replace(" -- The search text as stored", Probe_Sql + "\n -- The search text as stored")
            .Replace("CASE WHEN b.interaction_id IS NULL THEN 0", "CASE WHEN b.interaction_id IS NULL OR probe.rejected = 1 THEN 0")
            .Replace("    OUTER APPLY (SELECT CASE WHEN @render_candidates = 0 OR b.content_format NOT IN (2, 3)", Filter_Sql)
            .Replace("SELECT @cut = f.first_seq", @"-- Do not probe another chunk just to find thread 51 when this candidate page is already full.
   -- As at the scan limit, resume after the last key; the next page can be empty or contain repeats.
   SELECT @cut = MIN(CASE WHEN f.n > @max_threads THEN f.first_seq ELSE @scanned + @got + 1 END)")
            .Replace("WHERE f.n = @max_threads + 1;", @"WHERE f.n = @max_threads + 1
      OR (@g1 IS NOT NULL AND @got = @take AND f.n = @max_threads);")
            .Replace("matched = 1 AND body_format IN (2, 3)", "in_body = 1 AND body_format IN (2, 3)")
            .Replace("s.matched = 1 AND s.body_format IN (2, 3)", "s.in_body = 1 AND s.body_format IN (2, 3)");

        public static readonly string ValidateInstall_Sql = WidenCopilotInteractionIds.ValidateInstall_Sql
            .Replace("(N'interaction_bodies', N'capture_version'", @"(N'interaction_bodies', N'search_filter_v1', N'varbinary', 256, 1, NULL, NULL),
  (N'search_filter_list', N'interaction_id', N'bigint', 8, 0, NULL, NULL),
  (N'search_filter_list', N'bits', N'binary', 256, 0, NULL, NULL),
  (N'interaction_bodies', N'capture_version'")
            .Replace("INSERT @grants (class, securable, grantee, permission_name) VALUES", @"INSERT @grants (class, securable, grantee, permission_name) VALUES
  (6, N'conversation_content.search_filter_list', N'conversation_content_service', N'EXECUTE'),
  (6, N'conversation_content.search_filter_list', N'conversation_content_service', N'REFERENCES'),")
            .Replace("WidenCopilotInteractionIds: NOT finished", "FilterConversationSearch: NOT finished");

        public const string Validate_Sql = @"
IF ISNULL(CHARINDEX(N'Search filter contract v1.', OBJECT_DEFINITION(OBJECT_ID(N'conversation_content.list_threads'))), 0) = 0
 OR ISNULL(CHARINDEX(N'search_filter_v1', OBJECT_DEFINITION(OBJECT_ID(N'conversation_content.capture_interaction_bodies'))), 0) = 0
 OR ISNULL(CHARINDEX(N'search_filter_v1', OBJECT_DEFINITION(OBJECT_ID(N'conversation_content.validate_install'))), 0) = 0
 THROW 51240, N'FilterConversationSearch: NOT stamped - incomplete procedure upgrade.', 1;
EXEC conversation_content.validate_install;
";

        public override void Up()
        {
            Sql(Prepare_Sql, suppressTransaction: true);
            Sql(Column_Sql, suppressTransaction: true);
            Sql(CaptureBodies_Sql, suppressTransaction: true);
            Sql(ListThreads_Sql, suppressTransaction: true);
            Sql(ValidateInstall_Sql, suppressTransaction: true);
            Sql(Validate_Sql, suppressTransaction: true);
        }

        public override void Down()
        {
            Sql(WidenCopilotInteractionIds.ListThreads_Sql, suppressTransaction: true);
            Sql(WidenCopilotInteractionIds.CaptureBodies_Sql, suppressTransaction: true);
            Sql(WidenCopilotInteractionIds.ValidateInstall_Sql, suppressTransaction: true);
            Sql(@"
IF TYPE_ID(N'conversation_content.search_filter_list') IS NOT NULL DROP TYPE conversation_content.search_filter_list;
IF COL_LENGTH(N'conversation_content.interaction_bodies', N'search_filter_v1') IS NOT NULL
 EXEC (N'ALTER TABLE conversation_content.interaction_bodies DROP COLUMN search_filter_v1;') AS USER = 'dbo';
", suppressTransaction: true);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Common.Entities.TeamsExplorer
{
    /// <summary>
    /// Every SQL statement the Teams Explorer runs, as constants.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Base tables only.</b> None of these read the <c>vwTeams*</c> views. Those views are what the
    /// archived Power BI report was built on and they are being removed - they join through
    /// <c>dimDate</c>, materialise whole tables and do not scale past a small tenant. Every aggregate
    /// here is computed in SQL against the base tables, and nothing materialises a per-user or
    /// per-event row set into memory.
    /// </para>
    /// <para>
    /// <b>One parameter set for every query.</b> All statements are executed with the same list of
    /// parameters even when they use only a few of them. SQL Server accepts declared-but-unused
    /// parameters, and a single shared list is the only way to guarantee the SQL shown in the UI's
    /// popover declares exactly what the executed command supplied - a per-query list drifts the
    /// moment someone edits one and not the other.
    /// </para>
    /// <para>
    /// <b>Thresholds live in C#, not here.</b> Queries return raw distributions (active-day counts,
    /// attendee counts) and <see cref="TeamsExplorerScoring"/> turns them into segments and bands. If
    /// the segment boundaries were written into these statements they would exist in two places and
    /// could not be unit-tested.
    /// </para>
    /// <para>
    /// <b>Day arithmetic, never DATEPART(WEEKDAY).</b> 1900-01-01 was a Monday, so
    /// <c>DATEDIFF(DAY, 0, col) % 7</c> is 0 on Mondays and 5/6 at the weekend regardless of the
    /// connection's <c>DATEFIRST</c> or language. <c>DATEPART(WEEKDAY, ...)</c> is session-dependent
    /// and would silently produce different answers for different callers.
    /// </para>
    /// </remarks>
    public static class TeamsExplorerSql
    {
        /// <summary>
        /// Per-query command timeout. A single slow aggregate would otherwise run until Azure App
        /// Service kills the request (~230s) and return a 500; capping it degrades one section to an
        /// error message instead.
        /// </summary>
        public const int CommandTimeoutSeconds = 25;

        /// <summary>
        /// A user did something in Teams on a given day. Summed rather than tested column-by-column
        /// because a report row does not by itself mean the user did any of these things.
        /// </summary>
        /// <remarks>
        /// <para>
        /// The importer reads Graph's Teams user-activity report one date at a time
        /// (<c>getTeamsUserActivityUserDetail(date=...)</c>), and Microsoft documents that form as returning
        /// the users who performed any activity on that date. So the table is POSITIVE-ONLY: somebody who did
        /// nothing that day has no row at all, and a row whose counts below are all zero belongs to someone
        /// whose only activity was something these columns leave out (ad hoc meetings, call or screen-share
        /// time, other actions). Absence of a row is therefore never evidence on its own - see
        /// <see cref="UsageCoverageDeclarations"/> for when it is - and nothing here assumes Graph writes a row
        /// for every licensed user.
        /// </para>
        /// <para>
        /// Six of these eight columns are carried by <c>NCCI_teams_user_activity_log_metrics</c>;
        /// <c>calls_count</c> and <c>urgent_messages</c> are not, which is why the migration
        /// <c>WidenTeamsUsageColumnstore</c> exists. They are included anyway because a user whose only
        /// Teams activity was a 1:1 call genuinely is an active user, and quietly excluding them to
        /// suit an index would make the headline reach figure wrong.
        /// </para>
        /// </remarks>
        public const string ActivitySum =
            "(t.private_chat_count + t.team_chat_count + t.post_messages + t.reply_messages"
            + " + t.meetings_attended_count + t.meetings_organized_count + t.calls_count + t.urgent_messages)";

        /// <summary>
        /// Messages posted where the whole team can see them. Microsoft's team chat count already includes
        /// the posts and replies it also reports on their own, so adding <c>post_messages</c> and
        /// <c>reply_messages</c> would count each of them twice (#851).
        /// </summary>
        public const string ChannelMessageSum = "t.team_chat_count";

        /// <summary>
        /// Directory users the reach percentage is measured against. Users with an unknown
        /// <c>account_enabled</c> are counted: treating unknown as disabled would silently shrink the
        /// denominator and inflate reach.
        /// </summary>
        public const string EnabledUsersPredicate = "(u.account_enabled IS NULL OR u.account_enabled = 1)";

        /// <summary>
        /// The user aliased <paramref name="userAlias"/> holds a licence that gives them Teams
        /// (<see cref="TeamsLicences"/>). The part numbers are this build's constants, written in as literals.
        /// </summary>
        public static string TeamsLicensed(string userAlias)
        {
            return "EXISTS (SELECT 1 FROM dbo.user_license_type_lookups AS owned"
                + " INNER JOIN dbo.license_types AS licence ON licence.id = owned.license_type_id"
                + " WHERE owned.user_id = " + userAlias + ".id AND licence.sku_id IN (" + TeamsSkuList.Value + "))";
        }

        private static readonly Lazy<string> TeamsSkuList = new Lazy<string>(() =>
        {
            var partNumbers = TeamsLicences.EmbeddedSkuPartNumbers;
            // An empty IN list is a syntax error; NULL matches nothing, which is the honest answer.
            return partNumbers.Count == 0
                ? "NULL"
                : string.Join(", ", partNumbers.Select(p => "N'" + p.Replace("'", "''") + "'"));
        });

        #region Scope markers

        // Where each statement is narrowed to the people the report's scope covers - the administrator's
        // global filter. Markers are comments: with no filter they are removed and the statement is exactly
        // what it was (see Common.Entities.UserFilters.ReportScopeSql). The rules:
        //  - usage and device rows belong to the person they describe;
        //  - a call belongs to the person who ORGANISED it, so every call figure is about calls organised by
        //    people in scope, and an attendance belongs to its attendee, so attendee head-counts and the
        //    top-attendees list count only people in scope - a list never names anyone outside it;
        //  - teams, channels and their conversation statistics belong to no one person, so the Collaboration
        //    and Conversations tabs are tenant-wide by design and say so (TenantWideMarker).

        /// <summary>Narrows <c>dbo.teams_user_activity_log</c>, aliased <c>t</c>.</summary>
        public const string UsageScope = "/*scope: AND t.user_id IN {scopeUsers}*/";

        /// <summary>Narrows <c>dbo.teams_user_device_usage_log</c>, aliased <c>d</c>.</summary>
        public const string DeviceScope = "/*scope: AND d.user_id IN {scopeUsers}*/";

        /// <summary>Narrows <c>dbo.users</c>, aliased <c>u</c> - the reach denominators.</summary>
        public const string DirectoryScope = "/*scope: AND u.id IN {scopeUsers}*/";

        /// <summary>Narrows <c>dbo.call_records</c>, aliased <c>c</c>, to calls organised by people in scope.</summary>
        public const string CallScope = "/*scope: AND c.organizer_id IN {scopeUsers}*/";

        /// <summary><see cref="CallScope"/> for a statement that aliases <c>dbo.call_records</c> differently.</summary>
        public static string CallScopeAs(string alias) => "/*scope: AND " + alias + ".organizer_id IN {scopeUsers}*/";

        /// <summary>Narrows <c>dbo.call_sessions</c>, aliased <c>s</c>, to attendances by people in scope.</summary>
        public const string AttendeeScope = "/*scope: AND s.attendee_user_id IN {scopeUsers}*/";

        /// <summary>
        /// Joins <c>dbo.call_sessions</c>, aliased <c>s</c>, to the people in scope as <c>scope_attendees</c> -
        /// for an aggregate that keeps every attendance of a call in one figure (its size) while another
        /// figure, wrapped in <see cref="InScopeAttendeeOpen"/> and <see cref="InScopeAttendeeClose"/>, counts
        /// only the attendances of people in scope. A subquery cannot sit inside an aggregate, so the join.
        /// </summary>
        public const string AttendeeScopeJoin =
            "/*scope:\r\n        LEFT JOIN {scopeUsers} AS scope_attendees ON scope_attendees.user_id = s.attendee_user_id*/";

        /// <summary>Opens an expression that counts only the attendances of people in scope - see <see cref="AttendeeScopeJoin"/>.</summary>
        public const string InScopeAttendeeOpen = "/*scope:CASE WHEN scope_attendees.user_id IS NULL THEN 0 ELSE */";

        /// <summary>Closes <see cref="InScopeAttendeeOpen"/>.</summary>
        public const string InScopeAttendeeClose = "/*scope: END*/";

        /// <summary>
        /// Marks a statement about teams and channels, which no people filter can narrow. Run unchanged
        /// under a scope; the page labels the section tenant-wide.
        /// </summary>
        public const string TenantWide = Common.Entities.UserFilters.ReportScopeSql.TenantWideMarker;

        #endregion

        #region Population markers

        // For a reader without See PII, the usage-report figures are read over the directory population (#844, S4-1): the
        // enabled (or unknown) directory users that reach is measured against and the Adoption breakdown is made of. A usage
        // or device row of an account disabled since is otherwise counted in the totals, the trend, the rhythm, the
        // lifecycle and the people per platform, but never in the breakdown - so a total less the breakdown's rows was those
        // accounts' own activity, one person's when one account was disabled. Like the scope markers these are comments, and
        // unless the query asks for the directory population (TeamsExplorerQuery.WithDirectoryPopulation) they are removed:
        // a reader with See PII runs exactly the statement they always did. The predicate is EnabledUsersPredicate's.
        //
        // Measured at synthetic scale (200,000 people, 5% of them disabled, 20 million usage and 20 million device rows over
        // 400 days; LocalDB, serial plans; medians of five runs): each statement reads dbo.users once more (6,076 pages, about
        // 1.5% more logical reads) and is within noise on the 28-day window. On a 365-day window the statements that add each
        // person's usage up first - the totals, the lifecycle, the platforms and, narrowed after that, the engagement trend -
        // stay within 7%; the weekly trend, in OverviewTrendOverDirectory's per-person shape, takes about 1.3 s more (7.5 s to
        // 8.8 s, where narrowing every row took 3-4 s more); and the rhythm, which still narrows every row, about 2 s more
        // (7.8 s to 9.8 s). NOT EXISTS against the disabled accounts measured no better row by row and worse per person.

        private const string PopulationMarkerOpen = "/*population:";
        private const string PopulationMarkerClose = "*/";

        /// <summary>Narrows <c>dbo.teams_user_activity_log</c>, aliased <c>t</c>, to the directory population.</summary>
        public const string UsagePopulation =
            "/*population: AND EXISTS (SELECT 1 FROM dbo.users AS pop WHERE pop.id = t.user_id AND (pop.account_enabled IS NULL OR pop.account_enabled = 1))*/";

        /// <summary>Narrows <c>dbo.teams_user_device_usage_log</c>, aliased <c>d</c>, to the directory population.</summary>
        public const string DevicePopulation =
            "/*population: AND EXISTS (SELECT 1 FROM dbo.users AS pop WHERE pop.id = d.user_id AND (pop.account_enabled IS NULL OR pop.account_enabled = 1))*/";

        /// <summary>A per-person row aliased <c>p</c> - usage already added up by <c>user_id</c> - is in the directory population.</summary>
        private const string DirectoryPerson =
            "EXISTS (SELECT 1 FROM dbo.users AS pop WHERE pop.id = p.user_id AND (pop.account_enabled IS NULL OR pop.account_enabled = 1))";

        /// <summary>
        /// Narrows a per-person row aliased <c>p</c> to the directory population, once each person's usage is added up rather
        /// than row by row: the same people, and measurably cheaper where the rows are added up per person and week.
        /// </summary>
        public const string PerPersonPopulation = "/*population: AND " + DirectoryPerson + "*/";

        /// <summary>
        /// Narrows a row already joined to <c>dbo.users</c>, aliased <c>u</c>, to the directory population - the same people as
        /// <see cref="PerPersonPopulation"/>, without reading <c>dbo.users</c> again. On <see cref="ChampionsByDepartment"/>, whose
        /// departments add up to the Power segment the Overview and Adoption tabs publish over that population (#844, P4-1).
        /// </summary>
        public const string JoinedUserPopulation = "/*population: AND " + EnabledUsersPredicate + "*/";

        /// <summary>
        /// The statement read over the directory population when <paramref name="directoryPopulation"/> is true - each
        /// population marker's text uncommented - and otherwise with the markers removed, exactly as it was written before them.
        /// </summary>
        public static string ApplyPopulation(string sql, bool directoryPopulation)
        {
            if (sql == null) throw new ArgumentNullException(nameof(sql));

            var builder = new StringBuilder(sql.Length);
            var position = 0;
            while (true)
            {
                var open = sql.IndexOf(PopulationMarkerOpen, position, StringComparison.Ordinal);
                if (open < 0) break;

                var close = sql.IndexOf(PopulationMarkerClose, open + PopulationMarkerOpen.Length, StringComparison.Ordinal);
                if (close < 0) throw new ArgumentException("A population marker is not closed.", nameof(sql));

                builder.Append(sql, position, open - position);
                if (directoryPopulation)
                {
                    builder.Append(sql, open + PopulationMarkerOpen.Length, close - open - PopulationMarkerOpen.Length);
                }

                position = close + PopulationMarkerClose.Length;
            }

            builder.Append(sql, position, sql.Length - position);
            return builder.ToString();
        }

        #endregion

        /// <summary>Buckets a datetime column to the Monday on or before it.</summary>
        public static string WeekBucket(string column)
        {
            return $"DATEADD(DAY, -(DATEDIFF(DAY, 0, {column}) % 7), CAST({column} AS date))";
        }

        /// <summary>Day of week as 0 = Monday ... 6 = Sunday, independent of DATEFIRST.</summary>
        public static string DayOfWeek(string column)
        {
            return $"(DATEDIFF(DAY, 0, {column}) % 7)";
        }

        /// <summary>True when a call started outside the assumed working window, or at the weekend.</summary>
        public static string OutOfHours(string column)
        {
            return $"(CASE WHEN DATEPART(HOUR, {column}) < @workStart OR DATEPART(HOUR, {column}) >= @workEnd"
                + $" OR {DayOfWeek(column)} >= 5 THEN 1 ELSE 0 END)";
        }

        #region Overview

        /// <summary>
        /// Tenant-wide usage-report totals and the active/known user counts behind reach.
        /// </summary>
        /// <remarks>
        /// Reach compares like with like: <c>ActiveUsers</c> counts only enabled (or unknown) directory users,
        /// the same people <c>KnownUsers</c> counts. Counting everyone with activity instead let somebody who
        /// was active early in the window and disabled since add to the numerator but not the denominator,
        /// and push reach past 100% in a narrowly scoped report. The message, meeting and call-time totals
        /// still include them: that activity happened. <c>ActiveUserMeetingsAttended</c> is the enabled active
        /// users' own meetings, so meetings per active user divides like by like too.
        /// </remarks>
        public const string OverviewUsage = @"
WITH PerUser AS (
    SELECT
        t.user_id,
        SUM(CASE WHEN " + ActivitySum + @" > 0 THEN 1 ELSE 0 END) AS ActiveDays,
        SUM(CAST(" + ChannelMessageSum + @" AS bigint))          AS ChannelMessages,
        SUM(CAST(t.private_chat_count AS bigint))                AS PrivateMessages,
        SUM(CAST(t.meetings_attended_count AS bigint))           AS MeetingsAttended,
        SUM(CAST(t.meetings_organized_count AS bigint))          AS MeetingsOrganised,
        SUM(CAST(t.audio_duration_seconds AS bigint))            AS AudioSeconds,
        SUM(CAST(t.video_duration_seconds AS bigint))            AS VideoSeconds,
        SUM(CAST(t.screenshare_duration_seconds AS bigint))      AS ScreenShareSeconds
    FROM dbo.teams_user_activity_log AS t
    WHERE t.[date] >= @usageFrom AND t.[date] < @usageTo" + UsageScope + UsagePopulation + @"
    GROUP BY t.user_id
)
SELECT
    (SELECT COUNT(*) FROM dbo.users AS u WHERE " + EnabledUsersPredicate + DirectoryScope + @") AS KnownUsers,
    ISNULL(SUM(CASE WHEN p.ActiveDays > 0 AND " + EnabledUsersPredicate + @" THEN 1 ELSE 0 END), 0) AS ActiveUsers,
    ISNULL(SUM(CASE WHEN p.ActiveDays > 0 AND " + EnabledUsersPredicate + @" THEN p.MeetingsAttended ELSE 0 END), 0) AS ActiveUserMeetingsAttended,
    ISNULL(SUM(p.ChannelMessages), 0)                 AS ChannelMessages,
    ISNULL(SUM(p.PrivateMessages), 0)                 AS PrivateMessages,
    ISNULL(SUM(p.MeetingsAttended), 0)                AS MeetingsAttended,
    ISNULL(SUM(p.MeetingsOrganised), 0)               AS MeetingsOrganised,
    ISNULL(SUM(p.AudioSeconds), 0)                    AS AudioSeconds,
    ISNULL(SUM(p.VideoSeconds), 0)                    AS VideoSeconds,
    ISNULL(SUM(p.ScreenShareSeconds), 0)              AS ScreenShareSeconds
FROM PerUser AS p
INNER JOIN dbo.users AS u ON u.id = p.user_id
OPTION (RECOMPILE);";

        /// <summary>
        /// Works out, at the top of a batch, whether the usage reports can prove somebody did nothing in the
        /// window - the condition for calling a licensed person with no activity dormant.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Graph's per-date Teams report lists only the people active that day, so somebody with no row has
        /// either done nothing or was never looked at. Only these rule out the second, and every one must hold
        /// (<c>@dormancyKnown</c>):
        /// </para>
        /// <list type="bullet">
        /// <item>Every day of the window has a report imported - any row at all, from anyone
        /// (<c>@importedDays = @usageDays</c>). A missing day is a hole in the evidence for everyone. One
        /// <c>TOP (1)</c>-style seek of <c>IX_date</c> per day, at most 365, the idea Licence activity's
        /// coverage spine uses. Not narrowed to the reader's scope: whether a day was imported is a fact about
        /// the import.</item>
        /// <item>The usage import is not narrowed to a group (<c>@groupFiltered = 0</c>): the directory can
        /// hold people outside the group, who are never looked at.</item>
        /// <item>The reports carry real names (<c>@namesConcealed = 0</c>), tested as
        /// <see cref="ObfuscationProbe"/> does. With the admin centre's concealment on, nobody's activity
        /// lands on their directory record, and everyone would look dormant.</item>
        /// <item>Somebody in the scope holds a licence that includes Teams (<c>@teamsLicensedUsers &gt; 0</c>).
        /// Without the licence import there is no population to be dormant in.</item>
        /// </list>
        /// </remarks>
        public static string UsageCoverageDeclarations => @"
SET NOCOUNT ON;
DECLARE @usageDays int = DATEDIFF(DAY, @usageFrom, @usageTo);
DECLARE @importedDays int;
WITH WindowDays AS (
    SELECT 0 AS n
    UNION ALL
    SELECT n + 1 FROM WindowDays WHERE n + 1 < @usageDays
)
SELECT @importedDays = COUNT(*)
FROM WindowDays AS d
WHERE EXISTS (
    SELECT 1 FROM dbo.teams_user_activity_log AS imported
    WHERE imported.[date] >= DATEADD(DAY, d.n, @usageFrom)
      AND imported.[date] < DATEADD(DAY, d.n + 1, @usageFrom))
OPTION (MAXRECURSION 0);
DECLARE @sampled int, @withAddress int;
SELECT @sampled = COUNT(*), @withAddress = ISNULL(SUM(CASE WHEN sampled.user_name LIKE N'%@%' THEN 1 ELSE 0 END), 0)
FROM (
    SELECT DISTINCT TOP (200) reported.user_id
    FROM dbo.teams_user_activity_log AS reported
    WHERE reported.[date] >= @usageFrom AND reported.[date] < @usageTo
) AS sample
INNER JOIN dbo.users AS sampled ON sampled.id = sample.user_id;
DECLARE @namesConcealed bit = CASE WHEN @sampled > 0 AND @withAddress = 0 THEN 1 ELSE 0 END;
DECLARE @teamsLicensedUsers int = (
    SELECT COUNT(*) FROM dbo.users AS u
    WHERE " + EnabledUsersPredicate + DirectoryScope + @" AND " + TeamsLicensed("u") + @");
DECLARE @dormancyKnown bit = CASE
    WHEN @importedDays = @usageDays AND @groupFiltered = 0 AND @namesConcealed = 0 AND @teamsLicensedUsers > 0
    THEN 1 ELSE 0 END;
";

        /// <summary>The facts behind <c>@dormancyKnown</c>, so the page can say why dormancy is or is not shown.</summary>
        public static string UsageCoverage => UsageCoverageDeclarations + @"
SELECT
    @usageDays                    AS ExpectedDays,
    @importedDays                 AS ImportedDays,
    CAST(@groupFiltered AS bit)   AS GroupFiltered,
    @namesConcealed               AS NamesConcealed,
    @teamsLicensedUsers           AS TeamsLicensedUsers;";

        /// <summary>
        /// Call volume and out-of-hours share in the live window, with the same attendee population as
        /// <see cref="CallKpis"/> when needed for the floor. The privileged view only reads call records.
        /// </summary>
        /// <remarks>
        /// The attendees are counted in one read of the sessions, reduced to a row per person: all of them, those of a call
        /// outside working hours, those of one within them, and those of one outside them before the night, which the finding
        /// worded from the share is floored for (#844).
        /// </remarks>
        public static string OverviewCalls(bool includeAttendees = false)
        {
            if (!includeAttendees)
            {
                return $@"
SELECT
    COUNT_BIG(*)                                  AS Calls,
    ISNULL(SUM({OutOfHours("c.[start]")}), 0)     AS OutOfHoursCalls,
    CAST(NULL AS int) AS DistinctAttendees,
    CAST(NULL AS int) AS OutOfHoursAttendees,
    CAST(NULL AS int) AS InHoursAttendees,
    CAST(NULL AS int) AS OutOfHoursBeforeNightAttendees
FROM dbo.call_records AS c
WHERE c.[start] >= @from AND c.[start] < @to{CallScope}
OPTION (RECOMPILE);";
            }

            var beforeNight = string.Format(
                CultureInfo.InvariantCulture, "CASE WHEN DATEPART(HOUR, c.[start]) <= {0} THEN {1} ELSE 0 END",
                TeamsCallBuckets.LastHourBeforeNight, OutOfHours("c.[start]"));

            return $@"
SELECT k.Calls, k.OutOfHoursCalls, p.DistinctAttendees, p.OutOfHoursAttendees, p.InHoursAttendees, p.OutOfHoursBeforeNightAttendees
FROM (
    SELECT COUNT_BIG(*) AS Calls, ISNULL(SUM({OutOfHours("c.[start]")}), 0) AS OutOfHoursCalls
    FROM dbo.call_records AS c
    WHERE c.[start] >= @from AND c.[start] < @to{CallScope}
) AS k
CROSS JOIN (
    SELECT COUNT(*)                          AS DistinctAttendees,
           ISNULL(SUM(a.OutOfHours), 0)      AS OutOfHoursAttendees,
           ISNULL(SUM(a.InHours), 0)         AS InHoursAttendees,
           ISNULL(SUM(a.BeforeNight), 0)     AS OutOfHoursBeforeNightAttendees
    FROM (
        SELECT s.attendee_user_id,
               MAX({OutOfHours("c.[start]")})     AS OutOfHours,
               MAX(1 - {OutOfHours("c.[start]")}) AS InHours,
               MAX({beforeNight})                 AS BeforeNight
        FROM dbo.call_sessions AS s
        INNER JOIN dbo.call_records AS c ON c.id = s.call_record_id
        WHERE c.[start] >= @from AND c.[start] < @to{CallScope}{AttendeeScope}
        GROUP BY s.attendee_user_id
    ) AS a
) AS p
OPTION (RECOMPILE);";
        }

        /// <summary>Weekly active users and message volume, for the Overview trend.</summary>
        public static string OverviewTrend()
        {
            var week = WeekBucket("t.[date]");

            return $@"
SELECT
    {week} AS WeekStart,
    COUNT(DISTINCT CASE WHEN {ActivitySum} > 0 THEN t.user_id END) AS ActiveUsers,
    ISNULL(SUM(CAST({ChannelMessageSum} AS bigint)), 0)            AS ChannelMessages,
    ISNULL(SUM(CAST(t.private_chat_count AS bigint)), 0)           AS PrivateMessages,
    ISNULL(SUM(CAST(t.meetings_attended_count AS bigint)), 0)      AS MeetingsAttended
FROM dbo.teams_user_activity_log AS t
WHERE t.[date] >= @usageFrom AND t.[date] < @usageTo{UsageScope}
GROUP BY {week}
ORDER BY WeekStart
OPTION (RECOMPILE);";
        }

        /// <summary>
        /// <see cref="OverviewTrend"/> over the directory population, for a reader without See PII (#844, S4-1): the same
        /// weekly figures, for the people the Adoption breakdown is made of. Each person's week is added up first and only
        /// then matched to the directory: matching every usage row instead cost 3-4 s more CPU on a 365-day window at
        /// synthetic scale, this about 1.5 s (see the population markers' note). A reader with See PII still runs
        /// <see cref="OverviewTrend"/>, unchanged.
        /// </summary>
        public static string OverviewTrendOverDirectory()
        {
            var week = WeekBucket("t.[date]");

            return $@"
WITH PerPersonWeek AS (
    SELECT
        {week} AS WeekStart,
        t.user_id,
        MAX(CASE WHEN {ActivitySum} > 0 THEN 1 ELSE 0 END) AS Active,
        SUM(CAST({ChannelMessageSum} AS bigint))         AS ChannelMessages,
        SUM(CAST(t.private_chat_count AS bigint))        AS PrivateMessages,
        SUM(CAST(t.meetings_attended_count AS bigint))   AS MeetingsAttended
    FROM dbo.teams_user_activity_log AS t
    WHERE t.[date] >= @usageFrom AND t.[date] < @usageTo{UsageScope}
    GROUP BY {week}, t.user_id
)
SELECT
    p.WeekStart,
    SUM(p.Active)                         AS ActiveUsers,
    ISNULL(SUM(p.ChannelMessages), 0)     AS ChannelMessages,
    ISNULL(SUM(p.PrivateMessages), 0)     AS PrivateMessages,
    ISNULL(SUM(p.MeetingsAttended), 0)    AS MeetingsAttended
FROM PerPersonWeek AS p
WHERE {DirectoryPerson}
GROUP BY p.WeekStart
ORDER BY p.WeekStart
OPTION (RECOMPILE);";
        }

        /// <summary>
        /// Weekly call counts for the Overview trend.
        /// </summary>
        /// <remarks>
        /// Deliberately separate from <see cref="CallTrend"/>, which also reports minutes and
        /// distinct attendees and therefore has to join <c>call_sessions</c>. The landing tab only
        /// needs the count, and that is a single seek of <c>IX_call_records_start</c>.
        /// </remarks>
        public static string OverviewCallTrend()
        {
            var week = WeekBucket("c.[start]");

            return $@"
SELECT {week} AS WeekStart, COUNT_BIG(*) AS Calls
FROM dbo.call_records AS c
WHERE c.[start] >= @from AND c.[start] < @to{CallScope}
GROUP BY {week}
ORDER BY WeekStart
OPTION (RECOMPILE);";
        }

        /// <summary>
        /// How many people were active on how many days, over the population the engagement mix is measured
        /// against. Returned as a raw histogram so <see cref="TeamsExplorerScoring.Segment"/> - and not this
        /// SQL - decides the bands.
        /// </summary>
        /// <remarks>
        /// The population is enabled (or unknown) directory users in scope who either have a Teams usage row in
        /// the window or hold a licence that includes Teams (<see cref="TeamsLicensed"/>). <c>Reported</c> says
        /// which: the usage report is positive-only, so a licensed person with no row is dormant only when
        /// <see cref="UsageCoverageDeclarations"/> proves the window was measured in full, and the store leaves
        /// them out of the mix - and counts them as unmeasured - when it cannot. Disabled accounts are not in it,
        /// as they are not in reach.
        /// </remarks>
        public static string SegmentHistogram => @"
WITH PerUser AS (
    SELECT t.user_id, SUM(CASE WHEN " + ActivitySum + @" > 0 THEN 1 ELSE 0 END) AS ActiveDays
    FROM dbo.teams_user_activity_log AS t
    WHERE t.[date] >= @usageFrom AND t.[date] < @usageTo" + UsageScope + @"
    GROUP BY t.user_id
),
Population AS (
    SELECT ISNULL(p.ActiveDays, 0) AS ActiveDays,
           CASE WHEN p.user_id IS NULL THEN 0 ELSE 1 END AS Reported
    FROM dbo.users AS u
    LEFT JOIN PerUser AS p ON p.user_id = u.id
    WHERE " + EnabledUsersPredicate + DirectoryScope + @"
      AND (p.user_id IS NOT NULL OR " + TeamsLicensed("u") + @")
)
SELECT ActiveDays, CAST(Reported AS bit) AS Reported, COUNT_BIG(*) AS Users
FROM Population
GROUP BY ActiveDays, Reported
ORDER BY ActiveDays, Reported
OPTION (RECOMPILE);";

        #endregion

        #region Adoption

        /// <summary>Mean DAU across working days, plus WAU and MAU at the end of the usage window.</summary>
        public static string AdoptionRhythm()
        {
            var dow = DayOfWeek("d.D");

            return $@"
WITH Daily AS (
    SELECT t.[date] AS D, COUNT(DISTINCT CASE WHEN {ActivitySum} > 0 THEN t.user_id END) AS Dau
    FROM dbo.teams_user_activity_log AS t
    WHERE t.[date] >= @usageFrom AND t.[date] < @usageTo{UsageScope}{UsagePopulation}
    GROUP BY t.[date]
)
SELECT
    (SELECT ISNULL(AVG(CAST(d.Dau AS float)), 0) FROM Daily AS d WHERE {dow} < 5) AS MeanDailyActiveUsers,
    (
        SELECT COUNT(DISTINCT t.user_id)
        FROM dbo.teams_user_activity_log AS t
        WHERE t.[date] >= @wauFrom AND t.[date] < @usageTo{UsageScope}{UsagePopulation} AND {ActivitySum} > 0
    ) AS WeeklyActiveUsers,
    (
        SELECT COUNT(DISTINCT t.user_id)
        FROM dbo.teams_user_activity_log AS t
        WHERE t.[date] >= @mauFrom AND t.[date] < @usageTo{UsageScope}{UsagePopulation} AND {ActivitySum} > 0
    ) AS MonthlyActiveUsers
OPTION (RECOMPILE);";
        }

        /// <summary>Per-week active-day histogram, so the segment mix can be charted over time.</summary>
        public static string SegmentTrendHistogram()
        {
            var week = WeekBucket("t.[date]");

            return $@"
WITH PerUserWeek AS (
    SELECT {week} AS WeekStart, t.user_id,
           SUM(CASE WHEN {ActivitySum} > 0 THEN 1 ELSE 0 END) AS ActiveDays
    FROM dbo.teams_user_activity_log AS t
    WHERE t.[date] >= @usageFrom AND t.[date] < @usageTo{UsageScope}
    GROUP BY {week}, t.user_id
)
SELECT p.WeekStart, p.ActiveDays, COUNT_BIG(*) AS Users
FROM PerUserWeek AS p
WHERE p.ActiveDays > 0{PerPersonPopulation}
GROUP BY p.WeekStart, p.ActiveDays
ORDER BY p.WeekStart, p.ActiveDays
OPTION (RECOMPILE);";
        }

        /// <summary>
        /// Adoption broken down by one demographic dimension. The dimension is resolved from a
        /// whitelist by <see cref="DemographicJoin"/>, so there is no injection surface.
        /// </summary>
        public static string AdoptionBreakdown(string groupBy)
        {
            var join = DemographicJoin(groupBy);

            return $@"
WITH PerUser AS (
    SELECT
        t.user_id,
        SUM(CASE WHEN {ActivitySum} > 0 THEN 1 ELSE 0 END)   AS ActiveDays,
        SUM(CAST({ChannelMessageSum} + t.private_chat_count AS bigint)) AS Messages,
        SUM(CAST(t.meetings_attended_count AS bigint))       AS Meetings
    FROM dbo.teams_user_activity_log AS t
    WHERE t.[date] >= @usageFrom AND t.[date] < @usageTo{UsageScope}
    GROUP BY t.user_id
)
SELECT TOP (@top)
    ISNULL(dim.[name], N'(not set)')                              AS Name,
    COUNT(DISTINCT u.id)                                          AS KnownUsers,
    COUNT(DISTINCT CASE WHEN p.ActiveDays > 0 THEN u.id END)      AS ActiveUsers,
    ISNULL(SUM(p.Messages), 0)                                    AS Messages,
    ISNULL(SUM(p.Meetings), 0)                                    AS Meetings
FROM dbo.users AS u
LEFT JOIN {join.Table} AS dim ON dim.id = u.{join.ForeignKey}
LEFT JOIN PerUser AS p ON p.user_id = u.id
WHERE {EnabledUsersPredicate}{DirectoryScope}
GROUP BY ISNULL(dim.[name], N'(not set)')
ORDER BY ActiveUsers DESC, KnownUsers DESC
OPTION (RECOMPILE);";
        }

        /// <summary>Distinct users seen on each Teams client platform in the window.</summary>
        public const string AdoptionDevices = @"
WITH PerUser AS (
    SELECT
        d.user_id,
        MAX(CASE WHEN d.used_windows   = 1 THEN 1 ELSE 0 END) AS UsedWindows,
        MAX(CASE WHEN d.used_mac       = 1 THEN 1 ELSE 0 END) AS UsedMac,
        MAX(CASE WHEN d.used_web       = 1 THEN 1 ELSE 0 END) AS UsedWeb,
        MAX(CASE WHEN d.used_ios       = 1 THEN 1 ELSE 0 END) AS UsedIos,
        MAX(CASE WHEN d.used_android   = 1 THEN 1 ELSE 0 END) AS UsedAndroid,
        MAX(CASE WHEN d.used_linux     = 1 THEN 1 ELSE 0 END) AS UsedLinux,
        MAX(CASE WHEN d.used_chrome_os = 1 THEN 1 ELSE 0 END) AS UsedChromeOs
    FROM dbo.teams_user_device_usage_log AS d
    WHERE d.[date] >= @usageFrom AND d.[date] < @usageTo" + DeviceScope + DevicePopulation + @"
    GROUP BY d.user_id
)
SELECT
    COUNT(*)                        AS MeasuredUsers,
    ISNULL(SUM(UsedWindows), 0)     AS UsedWindows,
    ISNULL(SUM(UsedMac), 0)         AS UsedMac,
    ISNULL(SUM(UsedWeb), 0)         AS UsedWeb,
    ISNULL(SUM(UsedIos), 0)         AS UsedIos,
    ISNULL(SUM(UsedAndroid), 0)     AS UsedAndroid,
    ISNULL(SUM(UsedLinux), 0)       AS UsedLinux,
    ISNULL(SUM(UsedChromeOs), 0)    AS UsedChromeOs,
    ISNULL(SUM(CASE WHEN UsedIos = 1 OR UsedAndroid = 1 THEN 1 ELSE 0 END), 0) AS UsedMobile
FROM PerUser
OPTION (RECOMPILE);";

        /// <summary>Who started, kept going or stopped using Teams across the two halves of the window.</summary>
        public const string AdoptionLifecycle = @"
WITH PerUser AS (
    SELECT
        t.user_id,
        MAX(CASE WHEN t.[date] <  @midpoint AND " + ActivitySum + @" > 0 THEN 1 ELSE 0 END) AS FirstHalf,
        MAX(CASE WHEN t.[date] >= @midpoint AND " + ActivitySum + @" > 0 THEN 1 ELSE 0 END) AS SecondHalf
    FROM dbo.teams_user_activity_log AS t
    WHERE t.[date] >= @usageFrom AND t.[date] < @usageTo" + UsageScope + UsagePopulation + @"
    GROUP BY t.user_id
)
SELECT
    ISNULL(SUM(CASE WHEN FirstHalf = 0 AND SecondHalf = 1 THEN 1 ELSE 0 END), 0) AS NewUsers,
    ISNULL(SUM(CASE WHEN FirstHalf = 1 AND SecondHalf = 1 THEN 1 ELSE 0 END), 0) AS ReturningUsers,
    ISNULL(SUM(CASE WHEN FirstHalf = 1 AND SecondHalf = 0 THEN 1 ELSE 0 END), 0) AS LapsedUsers
FROM PerUser
OPTION (RECOMPILE);";

        #endregion

        #region Meetings and calls

        private static string CallAttendeeCount() => $@"(
        SELECT COUNT(DISTINCT s.attendee_user_id)
        FROM dbo.call_sessions AS s
        INNER JOIN dbo.call_records AS c2 ON c2.id = s.call_record_id
        WHERE c2.[start] >= @from AND c2.[start] < @to{CallScopeAs("c2")}{AttendeeScope}
    )";

        /// <summary>Headline call figures, including the out-of-hours and attendee-engagement measures.</summary>
        public static string CallKpis()
        {
            return $@"
WITH Calls AS (
    SELECT c.id, c.call_type_id, c.[start],
           CAST(DATEDIFF(SECOND, c.[start], c.[end]) AS bigint) AS DurationSeconds,
           {OutOfHours("c.[start]")} AS OutOfHours,
           CASE WHEN {DayOfWeek("c.[start]")} >= 5 THEN 1 ELSE 0 END AS Weekend
    FROM dbo.call_records AS c
    WHERE c.[start] >= @from AND c.[start] < @to{CallScope}
),
PerCall AS (
    SELECT
        k.id, k.call_type_id, k.DurationSeconds, k.OutOfHours, k.Weekend,
        ISNULL(s.Attendees, 0)       AS Attendees,
        ISNULL(s.AttendeeSeconds, 0) AS AttendeeSeconds
    FROM Calls AS k
    LEFT JOIN (
        SELECT s.call_record_id,
               COUNT_BIG(*) AS Attendees,
               SUM({InScopeAttendeeOpen}CAST(DATEDIFF(SECOND, s.[start], s.[end]) AS bigint){InScopeAttendeeClose}) AS AttendeeSeconds
        FROM dbo.call_sessions AS s
        INNER JOIN Calls AS k2 ON k2.id = s.call_record_id{AttendeeScopeJoin}
        GROUP BY s.call_record_id
    ) AS s ON s.call_record_id = k.id
)
SELECT
    COUNT_BIG(*)                                                       AS Calls,
    ISNULL(SUM(CASE WHEN ct.[name] LIKE N'group%' THEN 1 ELSE 0 END), 0)      AS GroupCalls,
    ISNULL(SUM(CASE WHEN ct.[name] LIKE N'peer%'  THEN 1 ELSE 0 END), 0)      AS PeerToPeerCalls,
    ISNULL(SUM(p.DurationSeconds), 0)                                  AS CallSeconds,
    ISNULL(SUM(p.AttendeeSeconds), 0)                                  AS AttendeeSeconds,
    ISNULL(AVG(CAST(p.Attendees AS float)), 0)                         AS MeanAttendees,
    ISNULL(SUM(p.OutOfHours), 0)                                       AS OutOfHoursCalls,
    ISNULL(SUM(p.Weekend), 0)                                          AS WeekendCalls,
    {CallAttendeeCount()} AS DistinctAttendees,
    (
        SELECT AVG(Engagement) FROM (
            SELECT CASE
                       WHEN DATEDIFF(SECOND, c3.[start], c3.[end]) <= 0 THEN NULL
                       ELSE CASE
                                WHEN CAST(DATEDIFF(SECOND, s.[start], s.[end]) AS float)
                                     / DATEDIFF(SECOND, c3.[start], c3.[end]) > 1.0 THEN 1.0
                                ELSE CAST(DATEDIFF(SECOND, s.[start], s.[end]) AS float)
                                     / DATEDIFF(SECOND, c3.[start], c3.[end])
                            END
                   END AS Engagement
            FROM dbo.call_sessions AS s
            INNER JOIN dbo.call_records AS c3 ON c3.id = s.call_record_id
            WHERE c3.[start] >= @from AND c3.[start] < @to{CallScopeAs("c3")}{AttendeeScope}
        ) AS e
    ) AS AttendeeEngagement
FROM PerCall AS p
LEFT JOIN dbo.call_types AS ct ON ct.id = p.call_type_id
OPTION (RECOMPILE);";
        }

        /// <summary>Meetings organised per organiser, so the concentration measure can be computed in C#.</summary>
        public const string CallOrganiserVolumes = @"
SELECT c.organizer_id AS OrganiserId, COUNT_BIG(*) AS Calls
FROM dbo.call_records AS c
WHERE c.[start] >= @from AND c.[start] < @to" + CallScope + @"
GROUP BY c.organizer_id
OPTION (RECOMPILE);";

        /// <summary>Weekly call volume, minutes and distinct attendees.</summary>
        /// <remarks>
        /// The calls and the attendees are aggregated in separate CTEs and joined, rather than counted
        /// off one joined row set. Joining sessions first would multiply each call by its attendee
        /// count, so the duration sum would count a ten-person meeting ten times - and
        /// <c>SUM(DISTINCT ...)</c> does not fix that, it silently discards two different calls that
        /// happened to last the same number of seconds.
        /// </remarks>
        public static string CallTrend()
        {
            var week = WeekBucket("c.[start]");

            return $@"
WITH Calls AS (
    SELECT c.id, {week} AS WeekStart,
           CAST(DATEDIFF(SECOND, c.[start], c.[end]) AS bigint) AS Seconds
    FROM dbo.call_records AS c
    WHERE c.[start] >= @from AND c.[start] < @to{CallScope}
),
Weekly AS (
    SELECT k.WeekStart, COUNT_BIG(*) AS Calls, SUM(k.Seconds) AS Seconds
    FROM Calls AS k
    GROUP BY k.WeekStart
),
WeeklyAttendees AS (
    SELECT k.WeekStart, COUNT(DISTINCT s.attendee_user_id) AS Attendees
    FROM Calls AS k
    INNER JOIN dbo.call_sessions AS s ON s.call_record_id = k.id{AttendeeScope}
    GROUP BY k.WeekStart
)
SELECT w.WeekStart, w.Calls, CAST(w.Seconds AS float) / 60.0 AS Minutes, ISNULL(a.Attendees, 0) AS Attendees
FROM Weekly AS w
LEFT JOIN WeeklyAttendees AS a ON a.WeekStart = w.WeekStart
ORDER BY w.WeekStart
OPTION (RECOMPILE);";
        }

        /// <summary>Attendees per call, as a raw count so the buckets stay in C#.</summary>
        public const string CallSizes = @"
WITH PerCall AS (
    SELECT c.id, (SELECT COUNT_BIG(*) FROM dbo.call_sessions AS s WHERE s.call_record_id = c.id) AS Attendees
    FROM dbo.call_records AS c
    WHERE c.[start] >= @from AND c.[start] < @to" + CallScope + @"
)
SELECT p.Attendees, COUNT_BIG(*) AS Calls
FROM PerCall AS p
GROUP BY p.Attendees
ORDER BY p.Attendees
OPTION (RECOMPILE);";

        /// <summary>Call durations in whole minutes, bucketed in C#.</summary>
        public const string CallDurations = @"
SELECT
    CASE
        WHEN DATEDIFF(SECOND, c.[start], c.[end]) < 0 THEN 0
        ELSE DATEDIFF(SECOND, c.[start], c.[end]) / 60
    END AS Minutes,
    COUNT_BIG(*) AS Calls
FROM dbo.call_records AS c
WHERE c.[start] >= @from AND c.[start] < @to" + CallScope + @"
GROUP BY CASE
        WHEN DATEDIFF(SECOND, c.[start], c.[end]) < 0 THEN 0
        ELSE DATEDIFF(SECOND, c.[start], c.[end]) / 60
    END
ORDER BY Minutes
OPTION (RECOMPILE);";

        /// <summary>Calls by day of week and UTC hour, for the pattern heatmap.</summary>
        public static string CallHeatmap()
        {
            var dow = DayOfWeek("c.[start]");

            return $@"
SELECT {dow} AS DayOfWeek, DATEPART(HOUR, c.[start]) AS [Hour], COUNT_BIG(*) AS Calls
FROM dbo.call_records AS c
WHERE c.[start] >= @from AND c.[start] < @to{CallScope}
GROUP BY {dow}, DATEPART(HOUR, c.[start])
ORDER BY DayOfWeek, [Hour]
OPTION (RECOMPILE);";
        }

        /// <summary>
        /// Which modalities calls actually used - is video and sharing being exploited at all? - and how many people used
        /// each, so a modality only a few people used can be folded for a reader without See PII (#844).
        /// </summary>
        public const string CallModalities = @"
SELECT m.[name] AS Name, COUNT_BIG(DISTINCT l.call_session_id) AS [Count], COUNT(DISTINCT s.attendee_user_id) AS People
FROM dbo.call_session_call_modalities AS l
INNER JOIN dbo.call_modalities AS m ON m.id = l.call_modality_id
INNER JOIN dbo.call_sessions AS s ON s.id = l.call_session_id
INNER JOIN dbo.call_records AS c ON c.id = s.call_record_id
WHERE c.[start] >= @from AND c.[start] < @to" + CallScope + @"
GROUP BY m.[name]
ORDER BY [Count] DESC
OPTION (RECOMPILE);";

        /// <summary>A call's whole minutes, as <see cref="CallDurations"/> groups them.</summary>
        private const string CallMinutes =
            "CASE WHEN DATEDIFF(SECOND, c.[start], c.[end]) < 0 THEN 0 ELSE DATEDIFF(SECOND, c.[start], c.[end]) / 60 END";

        private static string CountCallPeople(string kind, string key, string where = "1 = 1") => $@"
SELECT N'{kind}' AS Kind, k.[Key], COUNT(*) AS People
FROM (SELECT DISTINCT p.UserId, {key} AS [Key] FROM #people AS p WHERE {where}) AS k
GROUP BY k.[Key]";

        /// <summary>
        /// The different people behind each of the Meetings tab's figures that name no group - the hours, sizes, lengths, times
        /// of day and types of call - for the reader without See PII they are floored for (#844). Run for no other reader.
        /// </summary>
        /// <remarks>
        /// The window's calls are read once, each with its number of sessions, then their sessions once, a narrow row for each,
        /// and every kind counts the people of that set. Counting the sessions with the calls keeps a windowed count, which
        /// spools every session, out of the second statement. Hours are numbered from 1900-01-01, a Monday, so an hour's number
        /// is the day of the week x 24 + the hour, in step with <see cref="CallHeatmap"/>. A call's size counts every session on
        /// it, as <see cref="CallSizes"/> does, while its people are those in scope, as <see cref="CallKpis"/> counts attendees.
        /// </remarks>
        public static string CallPeople()
        {
            var hour = "p.Cell % 24";
            var outOfHours = $"({hour} < @workStart OR {hour} >= @workEnd OR p.Cell / 24 >= 5)";
            var type = $"CASE WHEN ct.[name] LIKE N'group%' THEN N'{TeamsCallPeople.Group}' WHEN ct.[name] LIKE N'peer%' THEN N'{TeamsCallPeople.Peer}'"
                + $" ELSE N'{TeamsCallPeople.OtherType}' END";
            var beforeNight = hour + " <= " + TeamsCallBuckets.LastHourBeforeNight.ToString(CultureInfo.InvariantCulture);

            return $@"
SET NOCOUNT ON;
SELECT c.id AS CallId, DATEDIFF(HOUR, 0, c.[start]) % 168 AS Cell, {CallMinutes} AS Minutes, {type} AS CallType,
       (SELECT COUNT_BIG(*) FROM dbo.call_sessions AS s WHERE s.call_record_id = c.id) AS Sessions
INTO #people_calls
FROM dbo.call_records AS c
LEFT JOIN dbo.call_types AS ct ON ct.id = c.call_type_id
WHERE c.[start] >= @from AND c.[start] < @to{CallScope}
OPTION (RECOMPILE);

SELECT
    s.attendee_user_id AS UserId, s.Cell, s.CallType,
    {TeamsCallBuckets.KeySql(TeamsCallBuckets.Size, "s.Sessions")} AS SizeKey,
    {TeamsCallBuckets.KeySql(TeamsCallBuckets.Duration, "s.Minutes")} AS DurationKey
INTO #people
FROM (
    SELECT a.attendee_user_id, k.Cell, k.CallType, k.Minutes, k.Sessions
    FROM #people_calls AS k
    INNER JOIN dbo.call_sessions AS a ON a.call_record_id = k.CallId
) AS s
WHERE 1 = 1{AttendeeScope}
OPTION (RECOMPILE);
"
                + string.Join("\r\nUNION ALL", new[]
                {
                    CountCallPeople(TeamsCallPeople.Cell, "CAST(p.Cell AS nvarchar(20))"),
                    CountCallPeople(TeamsCallPeople.Size, "CAST(p.SizeKey AS nvarchar(20))"),
                    CountCallPeople(TeamsCallPeople.Duration, "CAST(p.DurationKey AS nvarchar(20))"),
                    CountCallPeople(TeamsCallPeople.Period, TeamsCallBuckets.KeySql(TeamsCallBuckets.Period, hour)),
                    CountCallPeople(TeamsCallPeople.Type, "CAST(p.CallType AS nvarchar(20))"),
                    CountCallPeople(TeamsCallPeople.When, $"CASE WHEN {outOfHours} THEN N'{TeamsCallPeople.OutOfHours}' ELSE N'{TeamsCallPeople.InHours}' END"),
                    CountCallPeople(TeamsCallPeople.When, $"CASE WHEN p.Cell / 24 >= 5 THEN N'{TeamsCallPeople.Weekend}' ELSE N'{TeamsCallPeople.Weekday}' END"),
                    CountCallPeople(TeamsCallPeople.When, $"N'{TeamsCallPeople.WeekdayOutOfHours}'", $"p.Cell / 24 < 5 AND {outOfHours}"),
                    CountCallPeople(TeamsCallPeople.When, $"N'{TeamsCallPeople.OutOfHoursBeforeNight}'", $"{beforeNight} AND {outOfHours}"),
                })
                + "\r\nOPTION (RECOMPILE);";
        }

        /// <summary>
        /// The different people behind the call feedback - whoever left it - and the failures - everyone on a call that failed -
        /// in all and for each rating, reason and stage, as <see cref="CallFeedbackRatings"/> and <see cref="CallFailures"/> group
        /// them. For the reader without See PII they are floored for (#844), and no other.
        /// </summary>
        public static string CallQualityPeople() => $@"
SELECT CASE WHEN GROUPING(s.Rating) = 1 THEN N'{TeamsCallPeople.Feedback}' ELSE N'{TeamsCallPeople.Rating}' END AS Kind,
       ISNULL(s.Rating, N'') AS [Key], COUNT(DISTINCT s.attendee_user_id) AS People
FROM (
    SELECT f.user_id AS attendee_user_id, ISNULL(NULLIF(LTRIM(RTRIM(f.rating)), N''), N'(none)') AS Rating
    FROM dbo.call_feedback AS f
    INNER JOIN dbo.call_records AS c ON c.id = f.call_id
    WHERE c.[start] >= @from AND c.[start] < @to{CallScope}
) AS s
WHERE 1 = 1{AttendeeScope}
GROUP BY GROUPING SETS ((s.Rating), ())
UNION ALL
SELECT CASE WHEN GROUPING(s.Reason) = 0 THEN N'{TeamsCallPeople.FailureReason}' WHEN GROUPING(s.Stage) = 0 THEN N'{TeamsCallPeople.FailureStage}'
            ELSE N'{TeamsCallPeople.Failure}' END,
       COALESCE(s.Reason, s.Stage, N''), COUNT(DISTINCT s.attendee_user_id)
FROM (
    SELECT a.attendee_user_id,
           ISNULL(NULLIF(LTRIM(RTRIM(fa.reason)), N''), N'(not stated)') AS Reason,
           ISNULL(NULLIF(LTRIM(RTRIM(fa.stage)),  N''), N'(not stated)') AS Stage
    FROM dbo.call_failures AS fa
    INNER JOIN dbo.call_records AS c ON c.id = fa.call_id
    INNER JOIN dbo.call_sessions AS a ON a.call_record_id = c.id
    WHERE c.[start] >= @from AND c.[start] < @to{CallScope}
) AS s
WHERE 1 = 1{AttendeeScope}
GROUP BY GROUPING SETS ((s.Reason), (s.Stage), ())
OPTION (RECOMPILE);";

        /// <summary>People who organise the most meetings.</summary>
        public const string TopOrganisers = @"
SELECT TOP (@top) u.user_name AS Name, COUNT_BIG(*) AS [Count]
FROM dbo.call_records AS c
INNER JOIN dbo.users AS u ON u.id = c.organizer_id
WHERE c.[start] >= @from AND c.[start] < @to" + CallScope + @"
GROUP BY u.user_name
ORDER BY [Count] DESC
OPTION (RECOMPILE);";

        /// <summary>People who attend the most meetings.</summary>
        public const string TopAttendees = @"
SELECT TOP (@top) u.user_name AS Name, COUNT_BIG(DISTINCT s.call_record_id) AS [Count]
FROM dbo.call_sessions AS s
INNER JOIN dbo.call_records AS c ON c.id = s.call_record_id
INNER JOIN dbo.users AS u ON u.id = s.attendee_user_id
WHERE c.[start] >= @from AND c.[start] < @to" + CallScope + AttendeeScope + @"
GROUP BY u.user_name
ORDER BY [Count] DESC
OPTION (RECOMPILE);";

        /// <summary>
        /// Call ratings left by users. Almost always empty: Graph only carries feedback a participant
        /// actually submitted, and most never do.
        /// </summary>
        public const string CallFeedbackRatings = @"
SELECT ISNULL(NULLIF(LTRIM(RTRIM(f.rating)), N''), N'(none)') AS Rating, COUNT_BIG(*) AS Feedback
FROM dbo.call_feedback AS f
INNER JOIN dbo.call_records AS c ON c.id = f.call_id
WHERE c.[start] >= @from AND c.[start] < @to" + CallScope + @"
GROUP BY ISNULL(NULLIF(LTRIM(RTRIM(f.rating)), N''), N'(none)')
ORDER BY Feedback DESC
OPTION (RECOMPILE);";

        /// <summary>Why calls failed, and at which stage.</summary>
        public const string CallFailures = @"
SELECT
    ISNULL(NULLIF(LTRIM(RTRIM(fa.reason)), N''), N'(not stated)') AS Reason,
    ISNULL(NULLIF(LTRIM(RTRIM(fa.stage)),  N''), N'(not stated)') AS Stage,
    COUNT_BIG(*) AS Failures
FROM dbo.call_failures AS fa
INNER JOIN dbo.call_records AS c ON c.id = fa.call_id
WHERE c.[start] >= @from AND c.[start] < @to" + CallScope + @"
GROUP BY
    ISNULL(NULLIF(LTRIM(RTRIM(fa.reason)), N''), N'(not stated)'),
    ISNULL(NULLIF(LTRIM(RTRIM(fa.stage)),  N''), N'(not stated)')
ORDER BY Failures DESC
OPTION (RECOMPILE);";

        #endregion

        #region Collaboration

        /// <summary>Governance headline: how many teams and channels exist, and how many are alive.</summary>
        public const string CollaborationKpis = @"
SELECT
    (SELECT COUNT(*) FROM dbo.teams)                                  AS TotalTeams,
    (SELECT COUNT(*) FROM dbo.teams WHERE has_refresh_token = 1)      AS AuthorisedTeams,
    (SELECT COUNT(*) FROM dbo.teams_channels)                         AS TotalChannels,
    (
        SELECT COUNT(*) FROM dbo.teams AS t
        WHERE NOT EXISTS (SELECT 1 FROM dbo.team_owners AS o WHERE o.team_id = t.id)
    ) AS OwnerlessTeams,
    (
        SELECT COUNT(DISTINCT ch.team_id)
        FROM dbo.teams_channel_stats_log AS s
        INNER JOIN dbo.teams_channels AS ch ON ch.id = s.channel_id
        WHERE s.[date] >= @from AND s.[date] < @to AND ISNULL(s.chats_count, 0) > 0
    ) AS ActiveTeams,
    (
        SELECT COUNT(DISTINCT s.channel_id)
        FROM dbo.teams_channel_stats_log AS s
        WHERE s.[date] >= @from AND s.[date] < @to AND ISNULL(s.chats_count, 0) > 0
    ) AS ActiveChannels,
    (
        SELECT ISNULL(SUM(CAST(ISNULL(s.chats_count, 0) AS bigint)), 0)
        FROM dbo.teams_channel_stats_log AS s
        WHERE s.[date] >= @from AND s.[date] < @to
    ) AS ChannelMessages,
    re.Reactions                                                      AS Reactions,
    re.ReactingPeople                                                 AS ReactingPeople
FROM (
    SELECT COUNT_BIG(*) AS Reactions, COUNT(DISTINCT r.user_id) AS ReactingPeople
    FROM dbo.teams_user_channel_reactions AS r
    WHERE r.[date] >= @from AND r.[date] < @to
) AS re
OPTION (RECOMPILE);" + TenantWide;

        /// <summary>
        /// The days of membership snapshots, ending with the report window's last day, in which <see cref="LatestTeamMembers"/>
        /// looks for each team's latest one. See its remarks for why seven.
        /// </summary>
        public const int LatestMembershipHorizonDays = 7;

        /// <summary>
        /// Each team's members at its most recent membership snapshot in the <see cref="LatestMembershipHorizonDays"/> days that
        /// end with the report window, as the CTEs <c>LatestMembership</c> and <c>Members</c> (one row per team with a snapshot
        /// in them: <c>team_id</c>, <c>Members</c>), for a statement's <c>WITH</c> list. The people a team's or channel's
        /// figures describe, for the floor a reader without See PII is held to (#844). Never sent to any reader.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>The latest snapshot, as <see cref="TeamLeaderboard"/> counts.</b> <c>team_membership_log</c> is an append-only
        /// history, so counting all of it would count everyone who has ever been a member.
        /// </para>
        /// <para>
        /// <b>Bounded, unlike <see cref="TeamLeaderboard"/>.</b> <c>SqlTeamsPersistenceStore.SaveMembers</c> writes one row per
        /// member per day a Team is crawled, so the table grows by about the tenant's number of Team memberships every day.
        /// Unbounded, finding each team's latest date read the whole history, in each of the three statements that use this, on
        /// every uncached request. The range below seeks <c>IX_team_membership_log_date</c> (<c>[date]</c> INCLUDE
        /// <c>team_id</c>, <c>user_id</c>) over seven days, whatever the window's length and however long the history.
        /// Measured by <c>Benchmarks/Invoke-TeamsExplorerIndexBenchmark.ps1 -Compare MembershipHorizon</c> at 1:100 of the
        /// 200,000-user design point (20,000 memberships a day, 400 days): reads of <c>team_membership_log</c> per statement fell
        /// from 36,748-59,913 pages (10-18 million index rows: a seek per team that reads every team's rows for its latest day,
        /// and sometimes a scan of the whole index) to 391 (one seek of the last days' 120,000 rows), and each statement got
        /// faster at both 28 and 365 days (332-1,600 ms to 116-524 ms).
        /// </para>
        /// <para>
        /// <b>Why seven days.</b> Every Teams crawl logs the membership of every Team it crawls (<c>O365Team.SaveToSQL</c>), and
        /// the crawl runs every <c>GraphTeamsImportIntervalHours</c>: 24 hours under the Balanced and Gentle presets, every
        /// cycle under High. A Team that fails is retried at the next run. So a Team's latest snapshot is normally a day or two
        /// old, and seven days allows for most of a week of failed crawls or a stopped importer.
        /// </para>
        /// <para>
        /// <b>Fail safe.</b> A team with no snapshot in those days has no row here, so it counts as fewer members than the
        /// floor and a reader without See PII is not shown its channels or sentiment - nothing read says who its members are
        /// now. A reader with See PII is shown the same rows either way.
        /// </para>
        /// <para>
        /// The <c>7</c> below is <see cref="LatestMembershipHorizonDays"/>, written out because a constant string cannot be
        /// built from an integer; <c>TeamsExplorerMembershipHorizonSqlIntegrationTests</c> pins both sides of the boundary.
        /// The range is repeated in <c>Members</c> so that it seeks the same days too.
        /// </para>
        /// </remarks>
        public const string LatestTeamMembers = @"LatestMembership AS (
    SELECT m.team_id, MAX(m.[date]) AS LatestDate
    FROM dbo.team_membership_log AS m
    WHERE m.[date] >= DATEADD(DAY, -7, @to) AND m.[date] < @to
    GROUP BY m.team_id
),
Members AS (
    SELECT m.team_id, COUNT(DISTINCT m.user_id) AS Members
    FROM dbo.team_membership_log AS m
    INNER JOIN LatestMembership AS l ON l.team_id = m.team_id AND l.LatestDate = m.[date]
    WHERE m.[date] >= DATEADD(DAY, -7, @to) AND m.[date] < @to
    GROUP BY m.team_id
)";

        // Legacy channel-days have no known denominator; they still contribute to message totals.
        private const string HasUsableSentiment = "s.sentiment_score IS NOT NULL AND s.scored_messages_count > 0";
        private const string SentimentMessageCount =
            "CASE WHEN " + HasUsableSentiment + " " +
            "THEN CAST(s.scored_messages_count AS bigint) ELSE 0 END";
        private const string SumScoredMessages = "SUM(" + SentimentMessageCount + ")";
        private const string SumSentimentWeight = "SUM(ISNULL(s.sentiment_score, 0) * (" + SentimentMessageCount + "))";
        private const string WeightedSentiment = SumSentimentWeight + " / NULLIF(" + SumScoredMessages + ", 0)";

        /// <summary>
        /// The team leaderboard. Membership is taken from the most recent membership log date per team
        /// rather than from every row, because <c>team_membership_log</c> is an append-only history and
        /// counting all of it would count everyone who has ever been a member.
        /// </summary>
        public const string TeamLeaderboard = @"
WITH LatestMembership AS (
    SELECT m.team_id, MAX(m.[date]) AS LatestDate
    FROM dbo.team_membership_log AS m
    GROUP BY m.team_id
),
Members AS (
    SELECT m.team_id, COUNT(DISTINCT m.user_id) AS Members
    FROM dbo.team_membership_log AS m
    INNER JOIN LatestMembership AS l ON l.team_id = m.team_id AND l.LatestDate = m.[date]
    GROUP BY m.team_id
),
Stats AS (
    SELECT ch.team_id,
           SUM(CAST(ISNULL(s.chats_count, 0) AS bigint)) AS Messages,
           -- COUNT(DISTINCT date), not SUM(1): the source row is per CHANNEL per date, so summing a
           -- flag while grouping by team counts channel-days. A team with ten busy channels would
           -- report 300 active days in a 30-day window - a figure that cannot exist.
           COUNT(DISTINCT CASE WHEN ISNULL(s.chats_count, 0) > 0 THEN s.[date] END) AS MessageDays,
           " + WeightedSentiment + @" AS Sentiment
    FROM dbo.teams_channel_stats_log AS s
    INNER JOIN dbo.teams_channels AS ch ON ch.id = s.channel_id
    WHERE s.[date] >= @from AND s.[date] < @to
    GROUP BY ch.team_id
),
Reactions AS (
    SELECT ch.team_id, COUNT_BIG(*) AS Reactions, COUNT(DISTINCT r.user_id) AS ReactingUsers
    FROM dbo.teams_user_channel_reactions AS r
    INNER JOIN dbo.teams_channels AS ch ON ch.id = r.channel_id
    WHERE r.[date] >= @from AND r.[date] < @to
    GROUP BY ch.team_id
),
Tabs AS (
    SELECT ch.team_id, COUNT(DISTINCT tl.tab_id) AS Tabs
    FROM dbo.teams_channel_tabs_log AS tl
    INNER JOIN dbo.teams_channels AS ch ON ch.id = tl.channel_id
    WHERE tl.[date] >= @from AND tl.[date] < @to
    GROUP BY ch.team_id
)
SELECT TOP (@top)
    t.id                                            AS Id,
    t.[name]                                        AS Name,
    ISNULL(mem.Members, 0)                          AS Members,
    (SELECT COUNT(*) FROM dbo.team_owners AS o WHERE o.team_id = t.id)      AS Owners,
    (SELECT COUNT(*) FROM dbo.teams_channels AS c WHERE c.team_id = t.id)   AS Channels,
    ISNULL(tab.Tabs, 0)                             AS Tabs,
    ISNULL(st.Messages, 0)                          AS Messages,
    ISNULL(re.Reactions, 0)                         AS Reactions,
    ISNULL(re.ReactingUsers, 0)                     AS ReactingUsers,
    st.Sentiment                                   AS Sentiment,
    ISNULL(st.MessageDays, 0)                       AS ActiveDays,
    CAST(t.has_refresh_token AS int)                AS Authorised
FROM dbo.teams AS t
LEFT JOIN Members   AS mem ON mem.team_id = t.id
LEFT JOIN Stats     AS st  ON st.team_id  = t.id
LEFT JOIN Reactions AS re  ON re.team_id  = t.id
LEFT JOIN Tabs      AS tab ON tab.team_id = t.id
ORDER BY ISNULL(st.Messages, 0) DESC, ISNULL(re.Reactions, 0) DESC, t.[name]
OPTION (RECOMPILE);" + TenantWide;

        /// <summary>The channel leaderboard.</summary>
        /// <remarks>
        /// There is deliberately no "contributors" column. The only per-user, per-channel entity in
        /// the codebase (<c>ChannelUserLog</c> / <c>teams_channel_user_log</c>) is dead: it has no
        /// <c>DbSet</c>, no migration creates it, and nothing writes to it - so querying it would
        /// fail with <c>Invalid object name</c> on every customer database. Message and reaction
        /// counts are what the schema can actually support.
        /// </remarks>
        public const string ChannelLeaderboard = @"
WITH " + LatestTeamMembers + @",
Stats AS (
    SELECT s.channel_id,
           SUM(CAST(ISNULL(s.chats_count, 0) AS bigint)) AS Messages,
           SUM(CASE WHEN ISNULL(s.chats_count, 0) > 0 THEN 1 ELSE 0 END) AS MessageDays,
           " + WeightedSentiment + @" AS Sentiment
    FROM dbo.teams_channel_stats_log AS s
    WHERE s.[date] >= @from AND s.[date] < @to
    GROUP BY s.channel_id
),
Reactions AS (
    SELECT r.channel_id,
           COUNT_BIG(*) AS Reactions,
           COUNT(DISTINCT r.user_id) AS ReactingUsers
    FROM dbo.teams_user_channel_reactions AS r
    WHERE r.[date] >= @from AND r.[date] < @to
    GROUP BY r.channel_id
),
Tabs AS (
    SELECT tl.channel_id, COUNT(DISTINCT tl.tab_id) AS Tabs
    FROM dbo.teams_channel_tabs_log AS tl
    WHERE tl.[date] >= @from AND tl.[date] < @to
    GROUP BY tl.channel_id
)
SELECT TOP (@top)
    ch.id                       AS Id,
    ch.[name]                   AS Name,
    t.[name]                    AS TeamName,
    ISNULL(tab.Tabs, 0)         AS Tabs,
    ISNULL(st.Messages, 0)      AS Messages,
    ISNULL(re.Reactions, 0)     AS Reactions,
    ISNULL(re.ReactingUsers, 0) AS ReactingUsers,
    st.Sentiment                AS Sentiment,
    ISNULL(st.MessageDays, 0)   AS ActiveDays,
    ISNULL(mem.Members, 0)      AS TeamMembers
FROM dbo.teams_channels AS ch
INNER JOIN dbo.teams AS t ON t.id = ch.team_id
LEFT JOIN Members   AS mem ON mem.team_id = ch.team_id
LEFT JOIN Stats     AS st  ON st.channel_id = ch.id
LEFT JOIN Reactions AS re  ON re.channel_id = ch.id
LEFT JOIN Tabs      AS tab ON tab.channel_id = ch.id
ORDER BY ISNULL(st.Messages, 0) DESC, ISNULL(re.Reactions, 0) DESC, ch.[name]
OPTION (RECOMPILE);" + TenantWide;

        /// <summary>Teams nobody owns - the governance finding that matters most.</summary>
        public const string OwnerlessTeams = @"
SELECT TOP (@top) t.[name] AS Name, CAST(DATEDIFF(DAY, t.discovered, @to) AS bigint) AS [Count]
FROM dbo.teams AS t
WHERE NOT EXISTS (SELECT 1 FROM dbo.team_owners AS o WHERE o.team_id = t.id)
ORDER BY t.discovered
OPTION (RECOMPILE);" + TenantWide;

        /// <summary>
        /// Authorised teams that saw no channel message in the window. Restricted to authorised teams
        /// on purpose: an unauthorised team is not silent, it is unmeasured, and listing it as dormant
        /// would send an admin to archive a team that may be perfectly busy.
        /// </summary>
        public const string DormantTeams = @"
SELECT TOP (@top) t.[name] AS Name,
       CAST(ISNULL((SELECT COUNT(*) FROM dbo.teams_channels AS c WHERE c.team_id = t.id), 0) AS bigint) AS [Count]
FROM dbo.teams AS t
WHERE t.has_refresh_token = 1
  AND NOT EXISTS (
        SELECT 1
        FROM dbo.teams_channel_stats_log AS s
        INNER JOIN dbo.teams_channels AS ch ON ch.id = s.channel_id
        WHERE ch.team_id = t.id AND s.[date] >= @from AND s.[date] < @to AND ISNULL(s.chats_count, 0) > 0
      )
ORDER BY [Count] DESC, t.[name]
OPTION (RECOMPILE);" + TenantWide;

        /// <summary>
        /// Which reactions people use - a cheap but genuine engagement signal - and how many people used each, so a reaction
        /// only a few people use can be folded for a reader without See PII (#844).
        /// </summary>
        public const string ReactionMix = @"
SELECT ISNULL(rt.[name], N'(unknown)') AS Name, COUNT_BIG(*) AS [Count], COUNT(DISTINCT r.user_id) AS People
FROM dbo.teams_user_channel_reactions AS r
LEFT JOIN dbo.teams_reaction_types AS rt ON rt.id = r.reaction_id
WHERE r.[date] >= @from AND r.[date] < @to
GROUP BY ISNULL(rt.[name], N'(unknown)')
ORDER BY [Count] DESC
OPTION (RECOMPILE);" + TenantWide;

        /// <summary>Which apps/tabs teams have pinned - are they using Teams as a workspace, or a chat app?</summary>
        public const string TabUsage = @"
SELECT TOP (@top) tb.[name] AS Name, COUNT_BIG(DISTINCT tl.channel_id) AS [Count]
FROM dbo.teams_channel_tabs_log AS tl
INNER JOIN dbo.teams_tabs AS tb ON tb.id = tl.tab_id
WHERE tl.[date] >= @from AND tl.[date] < @to
GROUP BY tb.[name]
ORDER BY [Count] DESC
OPTION (RECOMPILE);" + TenantWide;

        /// <summary>Weekly distinct team members, for the membership-growth trend.</summary>
        public static string MembershipTrend()
        {
            var week = WeekBucket("m.[date]");

            return $@"
SELECT {week} AS WeekStart, COUNT(DISTINCT m.user_id) AS ActiveUsers
FROM dbo.team_membership_log AS m
WHERE m.[date] >= @from AND m.[date] < @to
GROUP BY {week}
ORDER BY WeekStart
OPTION (RECOMPILE);{TenantWide}";
        }

        #endregion

        #region Conversations

        /// <summary>Most-used key phrases across channel conversation.</summary>
        public const string Keywords = @"
SELECT TOP (@top) k.[name] AS Name, SUM(CAST(kw.keyword_count AS bigint)) AS [Count]
FROM dbo.teams_channel_stats_log_keywords AS kw
INNER JOIN dbo.teams_channel_stats_log AS s ON s.id = kw.channel_stats_log_id
INNER JOIN dbo.keywords AS k ON k.id = kw.keyword_id
WHERE s.[date] >= @from AND s.[date] < @to
GROUP BY k.[name]
ORDER BY [Count] DESC
OPTION (RECOMPILE);" + TenantWide;

        /// <summary>Languages detected in channel conversation.</summary>
        public const string Languages = @"
SELECT TOP (@top) l.[name] AS Name, COUNT_BIG(*) AS [Count]
FROM dbo.teams_channel_stats_log_langs AS cl
INNER JOIN dbo.teams_channel_stats_log AS s ON s.id = cl.channel_stats_log_id
INNER JOIN dbo.languages AS l ON l.id = cl.language_id
WHERE s.[date] >= @from AND s.[date] < @to
GROUP BY l.[name]
ORDER BY [Count] DESC
OPTION (RECOMPILE);" + TenantWide;

        /// <summary>
        /// Weekly sentiment, weighted by scored message count as the importer weights it when it
        /// merges a day's scores, so the chart agrees with the stored per-day figure. With the members of the largest team
        /// scored that week, for the floor a reader without See PII is held to (see <see cref="SentimentByTeam"/>).
        /// </summary>
        public static string SentimentTrend()
        {
            var week = WeekBucket("s.[date]");

            return $@"
WITH {LatestTeamMembers}
SELECT
    {week} AS WeekStart,
    {WeightedSentiment} AS Sentiment,
    ISNULL(SUM(CAST(ISNULL(s.chats_count, 0) AS bigint)), 0) AS Messages,
    ISNULL(MAX(CASE WHEN {HasUsableSentiment} THEN mem.Members ELSE 0 END), 0) AS Members
FROM dbo.teams_channel_stats_log AS s
LEFT JOIN dbo.teams_channels AS ch ON ch.id = s.channel_id
LEFT JOIN Members AS mem ON mem.team_id = ch.team_id
WHERE s.[date] >= @from AND s.[date] < @to
GROUP BY {week}
ORDER BY WeekStart
OPTION (RECOMPILE);{TenantWide}";
        }

        /// <summary>
        /// Sentiment per team, weighted by scored message count, with the team's members: the people the row describes, for the
        /// floor a reader without See PII is held to (#844). Teams that share a name are one row, so their largest
        /// membership is the people it describes at least.
        /// </summary>
        public const string SentimentByTeam = @"
WITH " + LatestTeamMembers + @"
SELECT TOP (@top)
    t.[name] AS Name,
    " + WeightedSentiment + @" AS Sentiment,
    ISNULL(SUM(CAST(ISNULL(s.chats_count, 0) AS bigint)), 0) AS Messages,
    ISNULL(MAX(CASE WHEN " + HasUsableSentiment + @" THEN mem.Members ELSE 0 END), 0) AS Members
FROM dbo.teams_channel_stats_log AS s
INNER JOIN dbo.teams_channels AS ch ON ch.id = s.channel_id
INNER JOIN dbo.teams AS t ON t.id = ch.team_id
LEFT JOIN Members AS mem ON mem.team_id = t.id
WHERE s.[date] >= @from AND s.[date] < @to
GROUP BY t.[name]
HAVING " + SumScoredMessages + @" > 0
ORDER BY Messages DESC
OPTION (RECOMPILE);" + TenantWide;

        /// <summary>Sentiment per channel, weighted by scored message count, with its team's members (see <see cref="SentimentByTeam"/>).</summary>
        public const string SentimentByChannel = @"
WITH " + LatestTeamMembers + @"
SELECT TOP (@top)
    t.[name] + N' / ' + ch.[name] AS Name,
    " + WeightedSentiment + @" AS Sentiment,
    ISNULL(SUM(CAST(ISNULL(s.chats_count, 0) AS bigint)), 0) AS Messages,
    ISNULL(MAX(CASE WHEN " + HasUsableSentiment + @" THEN mem.Members ELSE 0 END), 0) AS Members
FROM dbo.teams_channel_stats_log AS s
INNER JOIN dbo.teams_channels AS ch ON ch.id = s.channel_id
INNER JOIN dbo.teams AS t ON t.id = ch.team_id
LEFT JOIN Members AS mem ON mem.team_id = t.id
WHERE s.[date] >= @from AND s.[date] < @to
GROUP BY t.[name] + N' / ' + ch.[name]
HAVING " + SumScoredMessages + @" > 0
ORDER BY Messages DESC
OPTION (RECOMPILE);" + TenantWide;

        /// <summary>
        /// Channel-days with a usable score and denominator.
        /// </summary>
        public const string ScoredChannelDays = @"
SELECT COUNT_BIG(*) AS ScoredChannelDays
FROM dbo.teams_channel_stats_log AS s
WHERE s.[date] >= @from AND s.[date] < @to AND " + HasUsableSentiment + @"
OPTION (RECOMPILE);" + TenantWide;

        #endregion

        #region People

        /// <summary>
        /// The champions leaderboard: people to recruit now, with the call figures that
        /// only the call-records import can supply.
        /// </summary>
        public const string Champions = @"
WITH PerUser AS (
    SELECT
        t.user_id,
        SUM(CASE WHEN " + ActivitySum + @" > 0 THEN 1 ELSE 0 END)    AS ActiveDays,
        SUM(CAST(" + ChannelMessageSum + @" AS bigint))              AS ChannelMessages,
        SUM(CAST(t.private_chat_count AS bigint))                    AS PrivateMessages,
        SUM(CAST(t.meetings_organized_count AS bigint))              AS MeetingsOrganised,
        SUM(CAST(t.meetings_attended_count AS bigint))               AS MeetingsAttended,
        MAX(t.last_activity_date)                                    AS LastActivity
    FROM dbo.teams_user_activity_log AS t
    WHERE t.[date] >= @usageFrom AND t.[date] < @usageTo" + UsageScope + @"
    GROUP BY t.user_id
)
SELECT TOP (@top)
    u.user_name                 AS UserPrincipalName,
    dep.[name]                  AS Department,
    p.ActiveDays                AS ActiveDays,
    p.ChannelMessages           AS ChannelMessages,
    p.PrivateMessages           AS PrivateMessages,
    p.MeetingsOrganised         AS MeetingsOrganised,
    p.MeetingsAttended          AS MeetingsAttended,
    ISNULL((
        SELECT COUNT_BIG(*) FROM dbo.call_records AS c
        WHERE c.organizer_id = u.id AND c.[start] >= @from AND c.[start] < @to" + CallScope + @"
    ), 0)                       AS CallsHosted,
    ISNULL((
        SELECT COUNT_BIG(DISTINCT s.call_record_id)
        FROM dbo.call_sessions AS s
        INNER JOIN dbo.call_records AS c2 ON c2.id = s.call_record_id
        WHERE s.attendee_user_id = u.id AND c2.[start] >= @from AND c2.[start] < @to
    ), 0)                       AS CallsAttended,
    p.LastActivity              AS LastActivity
FROM PerUser AS p
INNER JOIN dbo.users AS u ON u.id = p.user_id
LEFT JOIN dbo.user_departments AS dep ON dep.id = u.department_id
WHERE p.ActiveDays > 0 AND " + EnabledUsersPredicate + @"
ORDER BY p.ActiveDays DESC,
         (p.ChannelMessages + p.PrivateMessages + p.MeetingsAttended) DESC,
         u.user_name
OPTION (RECOMPILE);";

        /// <summary>
        /// Enabled people licensed for Teams who did nothing in Teams in the window - the people an
        /// enablement programme should target first.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Built from the directory, not from the usage report: the report is positive-only (see
        /// <see cref="ActivitySum"/>), so somebody who did nothing at all has no row to find. A licensed
        /// person with no row is listed only when <see cref="UsageCoverageDeclarations"/> proves the whole
        /// window was measured; otherwise they could have been active on a day that was never imported.
        /// </para>
        /// <para>
        /// People with rows whose counted activity is zero are listed either way, as before: the report saw
        /// them on a day it has, and they did none of the things <see cref="ActivitySum"/> counts. Ordered by
        /// the last activity Microsoft recorded, so people with none in the window come first.
        /// </para>
        /// </remarks>
        public static string DormantUsers => UsageCoverageDeclarations + @"
WITH PerUser AS (
    SELECT
        t.user_id,
        SUM(CASE WHEN " + ActivitySum + @" > 0 THEN 1 ELSE 0 END) AS ActiveDays,
        MAX(t.last_activity_date)                                AS LastActivity
    FROM dbo.teams_user_activity_log AS t
    WHERE t.[date] >= @usageFrom AND t.[date] < @usageTo" + UsageScope + @"
    GROUP BY t.user_id
)
SELECT TOP (@top)
    u.user_name        AS UserPrincipalName,
    dep.[name]         AS Department,
    0                  AS ActiveDays,
    CAST(0 AS bigint)  AS ChannelMessages,
    CAST(0 AS bigint)  AS PrivateMessages,
    CAST(0 AS bigint)  AS MeetingsOrganised,
    CAST(0 AS bigint)  AS MeetingsAttended,
    CAST(0 AS bigint)  AS CallsHosted,
    CAST(0 AS bigint)  AS CallsAttended,
    p.LastActivity     AS LastActivity
FROM dbo.users AS u
LEFT JOIN PerUser AS p ON p.user_id = u.id
LEFT JOIN dbo.user_departments AS dep ON dep.id = u.department_id
WHERE " + EnabledUsersPredicate + DirectoryScope + @"
  AND ISNULL(p.ActiveDays, 0) = 0
  AND (p.user_id IS NOT NULL OR (@dormancyKnown = 1 AND " + TeamsLicensed("u") + @"))
ORDER BY p.LastActivity, u.user_name
OPTION (RECOMPILE);";

        /// <summary>
        /// Where the champions are - the departments already carrying Teams adoption. For a reader without See PII, every
        /// department, over the directory population (<see cref="JoinedUserPopulation"/>), since they add up to the Power segment
        /// published beside them and are folded before any cut (<c>TeamsPeople.WithoutIndividualData</c>).
        /// </summary>
        public const string ChampionsByDepartment = @"
WITH PerUser AS (
    SELECT t.user_id, SUM(CASE WHEN " + ActivitySum + @" > 0 THEN 1 ELSE 0 END) AS ActiveDays
    FROM dbo.teams_user_activity_log AS t
    WHERE t.[date] >= @usageFrom AND t.[date] < @usageTo" + UsageScope + @"
    GROUP BY t.user_id
)
SELECT TOP (@top) ISNULL(dep.[name], N'(not set)') AS Name, COUNT_BIG(*) AS [Count]
FROM PerUser AS p
INNER JOIN dbo.users AS u ON u.id = p.user_id
LEFT JOIN dbo.user_departments AS dep ON dep.id = u.department_id
WHERE p.ActiveDays >= @championDays" + JoinedUserPopulation + @"
GROUP BY ISNULL(dep.[name], N'(not set)')
ORDER BY [Count] DESC
OPTION (RECOMPILE);";

        /// <summary>
        /// A cheap test for the Microsoft 365 admin-centre "anonymised usage reports" setting. When it
        /// is on, Graph replaces every user principal name with an opaque token, so the leaderboards
        /// would list meaningless strings; detecting it lets the UI say why rather than look broken.
        /// </summary>
        /// <remarks>
        /// Detected from the data rather than from configuration because the setting lives in the
        /// Microsoft 365 admin centre and is not readable through any API this application holds a
        /// permission for. The test is "does a sample of recently-reported users have a name that
        /// looks like an address?", which is exactly the property obfuscation destroys.
        /// </remarks>
        public const string ObfuscationProbe = @"
SELECT
    COUNT(*)                                                            AS Sampled,
    ISNULL(SUM(CASE WHEN u.user_name LIKE N'%@%' THEN 1 ELSE 0 END), 0) AS WithAddress
FROM (
    SELECT DISTINCT TOP (200) t.user_id
    FROM dbo.teams_user_activity_log AS t
    WHERE t.[date] >= @usageFrom AND t.[date] < @usageTo" + UsageScope + @"
) AS sample
INNER JOIN dbo.users AS u ON u.id = sample.user_id
OPTION (RECOMPILE);";

        #endregion

        #region Helpers

        /// <summary>The lookup table and foreign key for one demographic dimension.</summary>
        public struct DemographicSource
        {
            public DemographicSource(string table, string foreignKey)
            {
                Table = table;
                ForeignKey = foreignKey;
            }

            public string Table { get; }
            public string ForeignKey { get; }
        }

        /// <summary>
        /// Resolves a grouping name to its table and foreign key. Anything unrecognised falls back to
        /// department, so the returned identifiers are always from this fixed set and never from the
        /// caller - that is what makes the interpolation in <see cref="AdoptionBreakdown"/> safe.
        /// </summary>
        public static DemographicSource DemographicJoin(string groupBy)
        {
            switch (TeamsExplorerQuery.NormaliseGrouping(groupBy))
            {
                case "country":
                    return new DemographicSource("dbo.user_country_or_region", "country_or_region_id");
                case "office":
                    return new DemographicSource("dbo.user_office_locations", "office_location_id");
                case "jobTitle":
                    return new DemographicSource("dbo.user_job_titles", "job_title_id");
                case "company":
                    return new DemographicSource("dbo.user_company_name", "company_name_id");
                default:
                    return new DemographicSource("dbo.user_departments", "department_id");
            }
        }

        /// <summary>
        /// The statement with its parameters declared, so an admin can paste it straight into SSMS.
        /// Every query is shown with the full parameter list because every query is executed with it.
        /// </summary>
        public static string Describe(string sql, TeamsExplorerQuery query, int championDays)
        {
            if (query == null) return sql;

            var lines = new List<string>
            {
                Declare("from", "date", query.FromUtc),
                Declare("to", "date", query.ToExclusiveUtc),
                Declare("usageFrom", "date", query.UsageFromUtc),
                Declare("usageTo", "date", query.UsageToExclusiveUtc),
                Declare("wauFrom", "date", WeeklyActiveFrom(query)),
                Declare("mauFrom", "date", MonthlyActiveFrom(query)),
                Declare("midpoint", "date", Midpoint(query)),
                $"DECLARE @top int = {query.Top};",
                $"DECLARE @workStart int = {TeamsExplorerScoring.WorkingDayStartHour};",
                $"DECLARE @workEnd int = {TeamsExplorerScoring.WorkingDayEndHour};",
                $"DECLARE @championDays int = {championDays};",
                $"DECLARE @groupFiltered bit = {(query.UsageReportsGroupFiltered ? 1 : 0)};",
            };

            lines.AddRange(Common.Entities.UserFilters.ReportScopeSql.DescribeScope(query.UserScope, sql));

            return string.Join("\r\n", lines) + "\r\n" + sql;
        }

        /// <summary>Start of the trailing 7-day window, never earlier than the reporting window itself.</summary>
        public static DateTime WeeklyActiveFrom(TeamsExplorerQuery query)
        {
            var from = query.UsageToExclusiveUtc.AddDays(-7);
            return from < query.UsageFromUtc ? query.UsageFromUtc : from;
        }

        /// <summary>Start of the trailing 28-day window, never earlier than the reporting window itself.</summary>
        public static DateTime MonthlyActiveFrom(TeamsExplorerQuery query)
        {
            var from = query.UsageToExclusiveUtc.AddDays(-28);
            return from < query.UsageFromUtc ? query.UsageFromUtc : from;
        }

        /// <summary>The date that splits the window into its two halves, for the lifecycle measure.</summary>
        public static DateTime Midpoint(TeamsExplorerQuery query)
        {
            return query.UsageFromUtc.AddDays(query.Days / 2);
        }

        private static string Declare(string name, string type, DateTime value)
        {
            return string.Format(
                CultureInfo.InvariantCulture,
                "DECLARE @{0} {1} = '{2:yyyy-MM-dd}';",
                name,
                type,
                value);
        }

        #endregion
    }
}

using Common.Entities.AgentCosts;
using Common.Entities.Copilot;
using System;
using System.Globalization;
using System.Linq;

namespace Common.Entities.AgentProfile
{
    /// <summary>
    /// The SQL behind the agent profile (milestone 28): one agent's counted turns, people, days and departments in a period,
    /// and the Copilot Studio ledger lines that carry its key.
    /// </summary>
    /// <remarks>
    /// <para><b>One agent, many rows.</b> An agent is its stable key, <c>copilot_agents.agent_id</c>, never its display name.
    /// Since #699 the importer keeps one <c>copilot_agents</c> row per key and renames it in place, but a database written
    /// by an older build can hold the same key on several rows (<c>repair_split_copilot_agents.sql</c> merges them), so
    /// every statement takes the ids of all the key's rows.</para>
    /// <para><b>Counted the way every agent report counts.</b> One turn, one interaction, and maker testing in the Copilot
    /// Studio test pane is not agent use (<see cref="CopilotTurnSql"/>), so the profile's turns and people agree with the
    /// agent inventory's for the same period.</para>
    /// <para><b>Read once.</b> The agent's interactions in the period are read from <c>copilot_chats</c> once, collapsed to
    /// one row per person and date into <see cref="GrainTable"/>, and every figure of the summary is read from that: on a
    /// busy agent the grain is far smaller than its interactions. The scope marker is applied while the grain is filled,
    /// so every figure read from it describes only the people the reader may see.</para>
    /// </remarks>
    public static class AgentProfileSql
    {
        /// <summary>Departments a profile lists. Read one row longer, to tell a list that goes on.</summary>
        public const int TopDepartments = 20;

        /// <summary>People the See PII list names. Read one row longer, to tell a list that goes on.</summary>
        public const int TopPeople = 50;

        /// <summary>The most rows one key can be stored on before the profile refuses it rather than build a huge IN list.</summary>
        public const int MaxAgentRows = 50;

        /// <summary>The session's temporary table of the agent's counted turns per person and date.</summary>
        public const string GrainTable = "#agent_profile_grain";

        /// <summary>
        /// The rows <c>copilot_agents</c> stores the key on. <c>copilot_agents</c> holds one row per agent, so this reads the
        /// whole of a small table. Tenant-wide by design: it describes the agent, never a person.
        /// </summary>
        /// <remarks>
        /// The same comparison as <see cref="CreditLinesSql"/>, so the usage and the credits of one profile are always the
        /// same key's: equal under the database's collation and of equal length; never by name. <c>=</c> ignores trailing
        /// spaces, so the lengths in bytes, trailing spaces included, must match too: <c>Contoso.Agent </c> is not the key
        /// <c>Contoso.Agent</c>. The column is nvarchar(max), so the cast never cuts a key. The comparison stays
        /// case-insensitive under the usual collations: the same id can differ only in case between the audit feed and the
        /// billing report.
        /// </remarks>
        public const string ResolveAgentSql =
            "SELECT ag.id AS Id, ag.name AS Name, ag.is_custom_agent AS IsCustomAgent,\r\n" +
            "       ag.name_seen_utc AS NameSeenUtc, ag.name_is_fallback AS NameIsFallback\r\n" +
            "FROM dbo.copilot_agents AS ag\r\n" +
            "WHERE ag.agent_id = @agentKey\r\n" +
            "  AND DATALENGTH(ag.agent_id) = DATALENGTH(CAST(@agentKey AS nvarchar(max)))\r\n" +
            "/*scope:none*/";

        /// <summary>
        /// Creates <see cref="GrainTable"/>. Run as a command with no parameters, so it runs as a plain batch and the table
        /// lives for the session: one created inside <c>sp_executesql</c> is gone when it returns.
        /// </summary>
        public const string GrainCreateSql =
            "SET NOCOUNT ON;\r\n" +
            "IF OBJECT_ID(N'tempdb.." + GrainTable + "') IS NOT NULL DROP TABLE " + GrainTable + ";\r\n" +
            "CREATE TABLE " + GrainTable + " (user_id int NULL, active_date date NOT NULL, turns bigint NOT NULL);\r\n";

        /// <summary>
        /// Fills <see cref="GrainTable"/> with the agent's counted turns in <c>[@from, @toExclusive)</c>, one row per person
        /// and date; turns no person can be found for are one row per date with a NULL person. Parameters <c>@from</c>,
        /// <c>@toExclusive</c> and <c>@agent0</c> to <c>@agent{n-1}</c>.
        /// </summary>
        /// <remarks>
        /// The agent and the window are the only selective predicates, and <c>IX_agent_id</c> fits both: since migration
        /// <c>202612041400001_IndexAgentProfileLookups</c> it is (agent_id, time_stamp) INCLUDE (user_id, app_host), so the
        /// fill is one range seek per row of the agent over exactly its interactions in the window, with no key lookups.
        /// It carries every column the statement reads; <c>event_id</c>, which the counted-turn check matches on, is the
        /// clustered key, which every non-clustered index carries. <c>OPTION (RECOMPILE)</c> lets the plan follow the
        /// number of rows the agent really has. The measured plans and reads are in the pull request for milestone 28.
        /// </remarks>
        public static string GrainFillSql(int agentRows)
        {
            return
                "INSERT INTO " + GrainTable + " (user_id, active_date, turns)\r\n" +
                "SELECT c.user_id, CAST(c.time_stamp AS date), COUNT_BIG(*)\r\n" +
                "FROM dbo.copilot_chats AS c\r\n" +
                "WHERE c.agent_id IN (" + AgentParameterList(agentRows) + ")\r\n" +
                "  AND c.time_stamp >= @from AND c.time_stamp < @toExclusive\r\n" +
                "  AND " + CopilotTurnSql.CountedTurn("c") + "\r\n" +
                "  AND " + CopilotTurnSql.NotMakerTesting("c.app_host") + "\r\n" +
                "  /*scope: AND c.user_id IN {scopeUsers}*/\r\n" +
                "GROUP BY c.user_id, CAST(c.time_stamp AS date)\r\n" +
                "OPTION (RECOMPILE);";
        }

        /// <summary>
        /// The period's totals from <see cref="GrainTable"/>: counted turns, including those no person can be found for, the
        /// different people behind them, and the turns no person can be found for on their own, which the privacy floor needs
        /// (<see cref="AgentProfileSummary.UnattributedTurns"/>). The grain was narrowed when it was filled.
        /// </summary>
        public const string TotalsSql =
            "SELECT ISNULL(SUM(g.turns), 0) AS Turns, COUNT(DISTINCT g.user_id) AS Users,\r\n" +
            "       ISNULL(SUM(CASE WHEN g.user_id IS NULL THEN g.turns ELSE 0 END), 0) AS UnattributedTurns\r\n" +
            "FROM " + GrainTable + " AS g;";

        /// <summary>
        /// One row per date with a counted turn, oldest first. A person has one grain row per date, so the count of rows
        /// with a person is the date's different people. <c>Withheld</c> is always 0 here: it is the privacy floor's to set.
        /// </summary>
        public const string TrendSql =
            "SELECT CAST(g.active_date AS datetime) AS [Date], SUM(g.turns) AS Turns, COUNT(g.user_id) AS Users,\r\n" +
            "       CAST(0 AS bit) AS Withheld\r\n" +
            "FROM " + GrainTable + " AS g\r\n" +
            "GROUP BY g.active_date\r\n" +
            "ORDER BY g.active_date;";

        /// <summary>
        /// The departments of the people behind the grain, most people first, then most turns, then by name; the first
        /// <c>@top</c>. Each person is in exactly one row - people with no department in the row with a NULL name - so the
        /// rows add up to the period's people. Department names are trimmed, as every report groups them.
        /// </summary>
        /// <remarks>
        /// A person with no <c>dbo.users</c> row counts in the NULL row too: the join to it is a LEFT JOIN. The grain was
        /// filled by an earlier statement and no snapshot spans the two, so a scope purge can delete a person's records and
        /// then their <c>users</c> row in between. An inner join would then drop that person, and the departments would add
        /// up to one person fewer than the totals, giving away that person's exact turns past the privacy floor. So the rows
        /// add up to the grain's people whatever runs at the same time (critique round 4, #1).
        /// </remarks>
        public const string DepartmentsSql =
            "WITH per_user AS (\r\n" +
            "    SELECT g.user_id, SUM(g.turns) AS turns\r\n" +
            "    FROM " + GrainTable + " AS g\r\n" +
            "    WHERE g.user_id IS NOT NULL\r\n" +
            "    GROUP BY g.user_id)\r\n" +
            "SELECT TOP (@top) d.Name, COUNT(*) AS Users, SUM(p.turns) AS Turns\r\n" +
            "FROM per_user AS p\r\n" +
            "LEFT JOIN dbo.users AS u ON u.id = p.user_id\r\n" +
            "LEFT JOIN dbo.user_departments AS dept ON dept.id = u.department_id\r\n" +
            "CROSS APPLY (SELECT NULLIF(LTRIM(RTRIM(dept.name)), N'') AS Name) AS d\r\n" +
            "GROUP BY d.Name\r\n" +
            "ORDER BY COUNT(*) DESC, SUM(p.turns) DESC, d.Name;";

        /// <summary>
        /// The people who used the agent most in <c>[@from, @toExclusive)</c>: the first <c>@top</c> by counted turns, then
        /// active dates, then name. Only for a reader with See PII. Parameters as <see cref="GrainFillSql"/>, and <c>@top</c>.
        /// </summary>
        public static string PeopleSql(int agentRows)
        {
            return
                "WITH per_user AS (\r\n" +
                "    SELECT c.user_id, COUNT_BIG(*) AS turns, COUNT(DISTINCT CAST(c.time_stamp AS date)) AS active_days,\r\n" +
                "           MAX(c.time_stamp) AS last_active\r\n" +
                "    FROM dbo.copilot_chats AS c\r\n" +
                "    WHERE c.agent_id IN (" + AgentParameterList(agentRows) + ")\r\n" +
                "      AND c.time_stamp >= @from AND c.time_stamp < @toExclusive\r\n" +
                "      AND c.user_id IS NOT NULL\r\n" +
                "      AND " + CopilotTurnSql.CountedTurn("c") + "\r\n" +
                "      AND " + CopilotTurnSql.NotMakerTesting("c.app_host") + "\r\n" +
                "      /*scope: AND c.user_id IN {scopeUsers}*/\r\n" +
                "    GROUP BY c.user_id)\r\n" +
                "SELECT TOP (@top) u.user_name AS UserPrincipalName,\r\n" +
                "       NULLIF(LTRIM(RTRIM(dept.name)), N'') AS Department,\r\n" +
                "       NULLIF(LTRIM(RTRIM(jt.name)), N'') AS JobTitle,\r\n" +
                "       p.turns AS Turns, p.active_days AS ActiveDays,\r\n" +
                "       CAST(CAST(p.last_active AS date) AS datetime) AS LastActiveDate\r\n" +
                "FROM per_user AS p\r\n" +
                "JOIN dbo.users AS u ON u.id = p.user_id\r\n" +
                "LEFT JOIN dbo.user_departments AS dept ON dept.id = u.department_id\r\n" +
                "LEFT JOIN dbo.user_job_titles AS jt ON jt.id = u.job_title_id\r\n" +
                "ORDER BY p.turns DESC, p.active_days DESC, u.user_name\r\n" +
                "OPTION (RECOMPILE);";
        }

        /// <summary>
        /// The ledger lines of <c>[@ledgerFrom, @toExclusive)</c> whose <c>agent_id</c> is <c>@agentKey</c>, each with whether
        /// the privacy floor for <c>@minPeople</c> shows it (<see cref="CopilotStudioLedgerFloor.LinesCte"/>). Equal under the
        /// database's collation and of equal length; never by name: a name is not an identity, and two agents can share one.
        /// <c>=</c> ignores trailing spaces, so the lengths in bytes, trailing spaces included, must match too: a stored id
        /// that ends in a space is not the key without it. <see cref="ResolveAgentSql"/> compares the same way, so a profile's
        /// usage and credits are one key's. The column is nvarchar(200), and the caller sends no key of 200 characters or
        /// more, so the cast never cuts one. The equality stays the index seek; the length is a residual predicate on the
        /// rows it finds.
        /// </summary>
        public const string CreditLinesSql =
            "WITH " + CopilotStudioLedgerFloor.LinesCte +
            "SELECT l.usage_date AS UsageDate, l.environment_id AS EnvironmentId, l.environment_name AS EnvironmentName,\r\n" +
            "       l.billed_credits AS BilledCredits, l.shown AS Shown\r\n" +
            "FROM ledger AS l\r\n" +
            "WHERE l.agent_id = @agentKey\r\n" +
            "  AND DATALENGTH(l.agent_id) = DATALENGTH(CAST(@agentKey AS nvarchar(200)))\r\n" +
            "ORDER BY l.usage_date;";

        /// <summary>1 when the ledger holds any line, for any agent, in <c>[@ledgerFrom, @toExclusive)</c>; otherwise 0.</summary>
        public const string AnyLedgerLinesSql =
            "SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.copilot_studio_credit_daily AS d\r\n" +
            "                         WHERE d.usage_date >= @ledgerFrom AND d.usage_date < @toExclusive) THEN 1 ELSE 0 END;";

        /// <summary>The name of the parameter that carries the <paramref name="index"/>th id of the agent's rows.</summary>
        public static string AgentParameterName(int index) => "@agent" + index.ToString(CultureInfo.InvariantCulture);

        private static string AgentParameterList(int agentRows)
        {
            if (agentRows < 1 || agentRows > MaxAgentRows) throw new ArgumentOutOfRangeException(nameof(agentRows));
            return string.Join(", ", Enumerable.Range(0, agentRows).Select(AgentParameterName));
        }
    }
}

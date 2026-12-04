using System;

namespace Common.Entities.AgentCosts
{
    /// <summary>
    /// The privacy floor (#844) on the Copilot Studio per-agent ledger, <c>dbo.copilot_studio_credit_daily</c>, for a reader
    /// without See PII: one rule for the Agent costs, Copilot spend and Copilot investment pages and their exports. The Agent
    /// costs page applies it in LINQ (<see cref="SqlAgentCostReportStore.Floored"/>); the other two read <see cref="LinesCte"/>.
    /// </summary>
    /// <remarks>
    /// <para>A ledger line is one agent, environment, billing feature and day. It is <b>shown</b> when Microsoft reported at
    /// least the minimum number of people on it, or when it has no number of people at all and no line of the same calendar
    /// month (UTC) is withheld. A line without a number of people is billing per agent with no person in it - every line from
    /// Microsoft's Copilot Credit usage reports, and any older line Microsoft reported without a count - so, like Azure costs,
    /// it is shown to every signed-in reader (decided by the owner on #944).</para>
    /// <para>A line Microsoft reported 1 to minimum - 1 people on is <b>withheld</b>. Only lines imported before the usage
    /// reports carry a count. In a month with such a line, every line without a count is withheld with it: the capacity tiles
    /// show the tenant's month-to-date consumption, and Azure Cost Management any day's, so the month's lines without a count
    /// are what keeps such a total, less the lines shown, from giving the small line back. Withheld that way, a tenant total
    /// gives back no more than it did before lines without a count were shown. The month is decided across the whole ledger,
    /// never per selection, so narrowing a view cannot change which lines of a month are shown.</para>
    /// <para>Every figure such a reader is given is a sum of shown lines only, so no total less the figures shown gives back a
    /// withheld line.</para>
    /// </remarks>
    public static class CopilotStudioLedgerFloor
    {
        /// <summary>
        /// Two common table expressions, to follow <c>WITH</c>: <c>small_months</c>, the calendar months (their first day)
        /// that hold a withheld line, and <c>ledger</c>, the lines of <c>[@ledgerFrom, @toExclusive)</c> with
        /// <c>shown</c> (1 or 0) under the floor for <c>@minPeople</c>. A month is looked at whole even when the window takes
        /// only part of it. <c>small_months</c> is one range seek on the (usage_date, dimension_hash) index over the window's
        /// months, which carries <c>distinct_users</c> and so answers it alone; a single agent's lines seek the ledger's
        /// (agent_id, usage_date) index. The ledger grows with agents x billing features x days, never with people.
        /// </summary>
        public const string LinesCte =
            "small_months AS (\r\n" +
            "    SELECT DISTINCT DATEFROMPARTS(YEAR(s.usage_date), MONTH(s.usage_date), 1) AS month_start\r\n" +
            "    FROM dbo.copilot_studio_credit_daily AS s\r\n" +
            "    WHERE s.usage_date >= DATEFROMPARTS(YEAR(@ledgerFrom), MONTH(@ledgerFrom), 1)\r\n" +
            "      AND s.usage_date < DATEADD(MONTH, 1, DATEFROMPARTS(YEAR(DATEADD(DAY, -1, @toExclusive)), MONTH(DATEADD(DAY, -1, @toExclusive)), 1))\r\n" +
            "      AND s.distinct_users < @minPeople),\r\n" +
            "ledger AS (\r\n" +
            "    SELECT d.usage_date, d.environment_id, d.environment_name, d.agent_id, d.agent_name, d.billed_credits,\r\n" +
            "           CASE WHEN d.distinct_users >= @minPeople THEN 1\r\n" +
            "                WHEN d.distinct_users IS NULL AND sm.month_start IS NULL THEN 1\r\n" +
            "                ELSE 0 END AS shown\r\n" +
            "    FROM dbo.copilot_studio_credit_daily AS d\r\n" +
            "    LEFT JOIN small_months AS sm ON sm.month_start = DATEFROMPARTS(YEAR(d.usage_date), MONTH(d.usage_date), 1)\r\n" +
            "    WHERE d.usage_date >= @ledgerFrom AND d.usage_date < @toExclusive)\r\n";

        /// <summary>The first day of the calendar month <paramref name="day"/> falls in.</summary>
        public static DateTime MonthStart(DateTime day) => new DateTime(day.Year, day.Month, 1);
    }
}

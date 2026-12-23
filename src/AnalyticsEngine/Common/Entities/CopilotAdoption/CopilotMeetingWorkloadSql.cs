namespace Common.Entities.CopilotAdoption
{
    internal static class CopilotMeetingWorkloadSql
    {
        // Reduce Teams to one qualifying row per person before touching audit. Both audit forms
        // are existence checks, not joins that can multiply the workload by interactions/contexts.
        public const string Select = @"
SET NOCOUNT ON;
IF OBJECT_ID('tempdb..#meetingWorkload') IS NOT NULL DROP TABLE #meetingWorkload;

SELECT t.user_id AS UserId,
       CAST(CASE WHEN SUM(t.meetings_organized_count) >= @organisedMinimum THEN 1 ELSE 0 END AS bit) AS Organiser,
       SUM(t.adhoc_meetings_attended_count) AS AdHocAttended,
       SUM(t.adhoc_meetings_organized_count) AS AdHocOrganised,
       SUM(t.scheduled_onetime_meetings_attended_count) AS OneTimeAttended,
       SUM(t.scheduled_onetime_meetings_organized_count) AS OneTimeOrganised,
       SUM(t.scheduled_recurring_meetings_attended_count) AS RecurringAttended,
       SUM(t.scheduled_recurring_meetings_organized_count) AS RecurringOrganised,
       SUM(CONVERT(bigint, t.audio_duration_seconds)) AS AudioSeconds,
       SUM(CONVERT(bigint, t.video_duration_seconds)) AS VideoSeconds,
       SUM(CONVERT(bigint, t.screenshare_duration_seconds)) AS ScreenShareSeconds
INTO #meetingWorkload
FROM dbo.teams_user_activity_log AS t
WHERE t.[date] >= @from AND t.[date] < @toExclusive
GROUP BY t.user_id
HAVING SUM(t.meetings_attended_count) >= @attendedMinimum OR SUM(t.meetings_organized_count) >= @organisedMinimum
OPTION (RECOMPILE);

CREATE UNIQUE CLUSTERED INDEX IX_meetingWorkload ON #meetingWorkload (UserId);

WITH ObservedPeople AS
(
    SELECT c.user_id
    FROM dbo.copilot_chats AS c
    JOIN #meetingWorkload AS w ON w.UserId = c.user_id
    WHERE c.time_stamp >= @from AND c.time_stamp < @toExclusive
      AND
      (
          EXISTS (SELECT 1 FROM dbo.copilot_event_meetings AS m WHERE m.copilot_chat_id = c.event_id)
          OR EXISTS
          (
              SELECT 1
              FROM dbo.copilot_event_contexts AS x
              JOIN dbo.copilot_event_context_types AS k ON k.id = x.context_type_id
              WHERE x.copilot_chat_id = c.event_id AND k.name = N'TeamsMeeting'
          )
      )
    GROUP BY c.user_id
)
SELECT w.*, CAST(CASE WHEN p.user_id IS NULL THEN 0 ELSE 1 END AS bit) AS HasMeetingContext
FROM #meetingWorkload AS w
LEFT JOIN ObservedPeople AS p ON p.user_id = w.UserId
OPTION (RECOMPILE);
DROP TABLE #meetingWorkload;";
    }
}

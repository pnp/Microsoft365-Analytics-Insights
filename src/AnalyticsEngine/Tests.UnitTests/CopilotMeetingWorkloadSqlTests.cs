using Common.Entities;
using Common.Entities.CopilotAdoption;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Tests.UnitTests
{
    [TestClass]
    public class CopilotMeetingWorkloadSqlTests
    {
        private static readonly DateTime Start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        [TestMethod]
        public void SameWindow_PreservesOccurrencesAndModalityOverlap_AndCountsAContextOnlyOncePerPerson()
        {
            using (var db = ScratchDatabase.Create("MeetingWorkflow"))
            {
                db.Execute(Schema + @"
INSERT dbo.teams_user_activity_log ([date],user_id,meetings_attended_count,meetings_organized_count,
  adhoc_meetings_attended_count,adhoc_meetings_organized_count,scheduled_onetime_meetings_attended_count,
  scheduled_onetime_meetings_organized_count,scheduled_recurring_meetings_attended_count,scheduled_recurring_meetings_organized_count,
  audio_duration_seconds,video_duration_seconds,screenshare_duration_seconds)
VALUES
 ('20251231',1,12,12,12,12,0,0,0,0,1200,1200,1200), -- before
 ('20260101',1, 3, 1, 0, 0,1,0,2,1, 100, 100, 100),
 ('20260107',1, 2, 1, 1, 0,0,0,1,1, 100, 100, 100),
 ('20260108',1,12,12,12,12,0,0,0,0,1200,1200,1200), -- exclusive end
 ('20260101',2, 5, 1, 1, 1,0,0,4,0,  50,   0,   0),
 ('20260101',3, 4, 1, 1, 1,1,0,2,0,  50,   0,   0), -- below both cutoffs
 ('20260101',4, 0, 2, 0, 0,0,0,0,2, 100, 100, 100),
 ('20260101',5, 5, 0, 0, 0,0,0,5,0,  70,  70,  70);

DECLARE @start uniqueidentifier = NEWID(), @samePerson uniqueidentifier = NEWID(),
        @notMeeting uniqueidentifier = NEWID(), @end uniqueidentifier = NEWID(),
        @legacy uniqueidentifier = NEWID(), @nonQualifier uniqueidentifier = NEWID(), @before uniqueidentifier = NEWID();
INSERT dbo.copilot_chats (event_id,user_id,time_stamp) VALUES
  (@start,1,'20260101'), (@samePerson,1,'20260103'), (@notMeeting,2,'20260102'), (@end,2,'20260108'),
  (@legacy,4,'20260107 23:59:59'), (@nonQualifier,3,'20260105'), (@before,5,'20251231 23:59:59');
INSERT dbo.copilot_event_context_types (id,name) VALUES (1,N'TeamsMeeting'),(2,N'TeamsChat');
INSERT dbo.copilot_event_contexts (copilot_chat_id,context_type_id) VALUES
  (@start,1),(@start,1),(@samePerson,1),(@notMeeting,2),(@end,1),(@nonQualifier,1),(@before,1);
INSERT dbo.copilot_event_meetings VALUES (@legacy,4),(@legacy,5);");
                List<MeetingWorkloadRow> rows;
                using (var context = new QueryContext(db.ConnectionString))
                {
                    rows = context.Database.SqlQuery<MeetingWorkloadRow>(
                        CopilotMeetingWorkloadSql.Select, Parameters(7)).ToList();
                }

                CollectionAssert.AreEquivalent(new[] { 1, 2, 4, 5 }, rows.Select(row => row.UserId).ToArray());
                CollectionAssert.AreEquivalent(new[] { 1, 4 }, rows.Where(row => row.Organiser).Select(row => row.UserId).ToArray());
                CollectionAssert.AreEquivalent(new[] { 1, 4 }, rows.Where(row => row.HasMeetingContext).Select(row => row.UserId).ToArray());
                var organiser = rows.Single(row => row.UserId == 1);
                Assert.AreEqual(3L, organiser.RecurringAttended);
                Assert.AreEqual(2L, organiser.RecurringOrganised);
                Assert.AreEqual(1L, organiser.OneTimeAttended);
                Assert.AreEqual(1L, organiser.AdHocAttended);
                Assert.AreEqual(200L, organiser.AudioSeconds);
                Assert.AreEqual(200L, organiser.VideoSeconds);
                Assert.AreEqual(200L, organiser.ScreenShareSeconds);
            }
        }

        [TestMethod]
        [TestCategory("Performance")]
        public void MeetingWorkload_200kUsers_MeasureReadsAndTimeAcrossTwoWindows()
        {
            if (Environment.GetEnvironmentVariable("MEETING_WORKLOAD_PERF") != "1")
                Assert.Inconclusive("Set MEETING_WORKLOAD_PERF=1 to run the bounded synthetic-scale benchmark.");
            using (var db = ScratchDatabase.Create("MeetingWorkflowScale"))
            {
                db.Execute(Schema + @"
SET NOCOUNT ON;
WITH n AS (SELECT TOP (200000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS id
           FROM sys.all_objects a CROSS JOIN sys.all_objects b)
SELECT CONVERT(int,id) AS id INTO #people FROM n;
WITH d AS (SELECT TOP (112) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS day
           FROM sys.all_objects)
SELECT CONVERT(int,day) AS day INTO #days FROM d;

INSERT dbo.teams_user_activity_log WITH (TABLOCK) ([date],last_activity_date,user_id,
  meetings_attended_count,meetings_organized_count,adhoc_meetings_attended_count,
  scheduled_onetime_meetings_attended_count,scheduled_recurring_meetings_attended_count,scheduled_recurring_meetings_organized_count,
  audio_duration_seconds,video_duration_seconds,screenshare_duration_seconds)
SELECT DATEADD(day,d.day,'20260101'),DATEADD(day,d.day,'20260101'),p.id,
       CASE WHEN p.id%5 IN (0,1) THEN 5 ELSE 1 END,
       CASE WHEN p.id%5=0 THEN 2 ELSE 0 END,
       1,CASE WHEN p.id%5=0 THEN 1 ELSE 0 END,CASE WHEN p.id%5 IN (0,1) THEN 2 ELSE 0 END,
       CASE WHEN p.id%5=0 THEN 2 ELSE 0 END,900,450,225
FROM #people p CROSS JOIN #days d WHERE (p.id+d.day)%5=0;

INSERT dbo.copilot_chats WITH (TABLOCK) (event_id,user_id,time_stamp)
SELECT NEWID(),p.id,DATEADD(minute,p.id%120,DATEADD(day,d.day,CONVERT(datetime,'20260101',112)))
FROM #people p CROSS JOIN #days d WHERE (p.id+d.day)%17=0;
INSERT dbo.copilot_event_context_types (id,name) VALUES (1,N'TeamsMeeting'),(2,N'TeamsChat');
INSERT dbo.copilot_event_contexts WITH (TABLOCK) (copilot_chat_id,context_ref,context_type_id)
SELECT event_id,CONVERT(nvarchar(36),event_id),CASE WHEN user_id%11=0 THEN 1 ELSE 2 END FROM dbo.copilot_chats;
INSERT dbo.copilot_event_meetings (copilot_chat_id,meeting_id)
SELECT event_id,user_id FROM dbo.copilot_chats WHERE user_id%7=0;

CREATE INDEX IX_date ON dbo.teams_user_activity_log ([date],last_activity_date) INCLUDE (user_id);
CREATE NONCLUSTERED COLUMNSTORE INDEX NCCI_teams_user_activity_log_metrics
  ON dbo.teams_user_activity_log (user_id,[date],last_activity_date,private_chat_count,team_chat_count,
                                  post_messages,reply_messages,meetings_attended_count,meetings_organized_count);
CREATE INDEX IX_copilot_chats_time_stamp_user_id ON dbo.copilot_chats (time_stamp,user_id) INCLUDE (app_host,agent_id);
CREATE INDEX IX_context_type_id ON dbo.copilot_event_contexts (context_type_id);
CREATE INDEX IX_copilot_chat_id ON dbo.copilot_event_contexts (copilot_chat_id);", 600);

                foreach (var days in new[] { 7, 84 })
                {
                    var reads = new List<long>();
                    var elapsed = new List<long>();
                    var operators = new HashSet<string>();
                    int people = 0;
                    for (int run = 0; run < 4; run++)
                    {
                        using (var connection = new SqlConnection(db.ConnectionString))
                        using (var cmd = connection.CreateCommand())
                        {
                            var messages = new StringBuilder();
                            connection.InfoMessage += (_, e) => messages.AppendLine(e.Message);
                            connection.Open();
                            cmd.CommandTimeout = 90;
                            cmd.CommandText = "SET STATISTICS IO, TIME ON; SET STATISTICS XML ON;\n" + CopilotMeetingWorkloadSql.Select;
                            cmd.Parameters.AddRange(Parameters(days));
                            var watch = Stopwatch.StartNew();
                            people = 0;
                            using (var reader = cmd.ExecuteReader())
                            {
                                do
                                {
                                    while (reader.Read())
                                    {
                                        if (reader.FieldCount > 1) people++;
                                        else if (reader.GetValue(0) is string xml && xml.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                                        {
                                            var plan = XDocument.Parse(xml);
                                            operators.UnionWith(plan.Descendants().Attributes("PhysicalOp").Select(op => op.Value));
                                        }
                                    }
                                } while (reader.NextResult());
                            }
                            watch.Stop();
                            if (run == 0) continue;
                            reads.Add(Regex.Matches(messages.ToString(), @"(?<!lob )logical reads (\d+)")
                                .Cast<Match>().Sum(match => long.Parse(match.Groups[1].Value)));
                            elapsed.Add(watch.ElapsedMilliseconds);
                        }
                    }
                    Assert.IsTrue(people > 0 && people < 200000, "The fixture must exercise the cohort predicate.");
                    Assert.IsTrue(reads.All(read => read > 0) && operators.Count > 0, "Capture actual SQL IO and plan operators.");
                    Console.WriteLine($"{days}d: {people} qualifying people; {reads.OrderBy(x => x).ElementAt(1):N0} median logical reads; "
                        + $"{elapsed.OrderBy(x => x).ElementAt(1):N0} ms median client elapsed incl. result/plan. {string.Join(", ", operators.OrderBy(op => op))}");
                }
            }
        }

        private static SqlParameter[] Parameters(int days)
        {
            var window = new MeetingWorkloadSnapshot(Start, Start.AddDays(days - 1));
            return new[]
            {
                new SqlParameter("@from", Start), new SqlParameter("@toExclusive", Start.AddDays(days)),
                new SqlParameter("@attendedMinimum", window.AttendedMinimum),
                new SqlParameter("@organisedMinimum", window.OrganisedMinimum),
            };
        }

        private sealed class QueryContext : AnalyticsEntitiesContext
        {
            public QueryContext(string connectionString) : base(new SqlConnection(connectionString)) { }
        }

        private const string Schema = @"
CREATE TABLE dbo.teams_user_activity_log (
  id int IDENTITY NOT NULL PRIMARY KEY, [date] datetime NOT NULL, last_activity_date datetime NULL, user_id int NOT NULL,
  private_chat_count bigint NOT NULL DEFAULT 0, team_chat_count bigint NOT NULL DEFAULT 0, calls_count bigint NOT NULL DEFAULT 0,
  meetings_count bigint NOT NULL DEFAULT 0, post_messages bigint NOT NULL DEFAULT 0, reply_messages bigint NOT NULL DEFAULT 0,
  urgent_messages bigint NOT NULL DEFAULT 0, meetings_attended_count bigint NOT NULL DEFAULT 0, meetings_organized_count bigint NOT NULL DEFAULT 0,
  adhoc_meetings_attended_count bigint NOT NULL DEFAULT 0, adhoc_meetings_organized_count bigint NOT NULL DEFAULT 0,
  scheduled_onetime_meetings_attended_count bigint NOT NULL DEFAULT 0, scheduled_onetime_meetings_organized_count bigint NOT NULL DEFAULT 0,
  scheduled_recurring_meetings_attended_count bigint NOT NULL DEFAULT 0, scheduled_recurring_meetings_organized_count bigint NOT NULL DEFAULT 0,
  audio_duration_seconds int NOT NULL DEFAULT 0, video_duration_seconds int NOT NULL DEFAULT 0, screenshare_duration_seconds int NOT NULL DEFAULT 0
);
CREATE TABLE dbo.copilot_chats (event_id uniqueidentifier NOT NULL PRIMARY KEY, user_id int NULL, time_stamp datetime NULL,
                                app_host nvarchar(max) NULL, agent_id int NULL);
CREATE TABLE dbo.copilot_event_context_types (id int NOT NULL PRIMARY KEY, name nvarchar(100) NULL);
CREATE TABLE dbo.copilot_event_contexts (id int IDENTITY NOT NULL PRIMARY KEY, copilot_chat_id uniqueidentifier NOT NULL,
                                       context_ref nvarchar(850) NULL, context_type_id int NULL, container_id nvarchar(450) NULL);
CREATE TABLE dbo.copilot_event_meetings (copilot_chat_id uniqueidentifier NOT NULL, meeting_id int NOT NULL,
                                       PRIMARY KEY (copilot_chat_id, meeting_id));";
    }
}

extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Models.ConversationContent;
using Common.Entities.ConversationContent;
using Common.Entities.Migrations;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Data.Entity.Infrastructure;
using System.Data.Entity.Migrations;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Tests.UnitTests
{
    /// <summary>
    /// #1000. Set CONVERSATION_SEARCH_PERF=1 (issue-sized) or scale (2M retained rows) on LocalDB.
    /// Time the portal store + renderer, not a substitute query. Discard one cold run, take three warm
    /// measurements, then separately instrument SQL.
    /// </summary>
    [TestClass]
    public class ConversationSearchBenchmarkTests
    {
        private const int Messages = 20000;
        private const string CommonWord = "project";
        private const string RareWord = "windmill";
        private const string MissingWord = "xylophone";

        [TestMethod, TestCategory("Benchmark")]
        public async Task ComparePortalKeywordSearch()
        {
            var mode = Environment.GetEnvironmentVariable("CONVERSATION_SEARCH_PERF");
            if (mode != "1" && mode != "scale")
                Assert.Inconclusive("Set CONVERSATION_SEARCH_PERF=1 to measure synthetic LocalDB searches.");

            var retained = mode == "scale" ? 2000000 : Messages;
            var interval = mode == "scale" ? 1 : 90;
            var users = mode == "scale" ? retained / 10 : 1;
            Console.WriteLine($"Retained={retained}, users={users}, seconds between messages={interval}");
            using (var db = ScratchDatabase.Create("SearchPerf"))
            {
                Assert.IsTrue(new SqlConnectionStringBuilder(db.ConnectionString).DataSource.StartsWith("(localdb)", StringComparison.OrdinalIgnoreCase));
                var migrations = new DbMigrator(new Configuration
                {
                    TargetDatabase = new DbConnectionInfo(db.ConnectionString, "Microsoft.Data.SqlClient")
                });
                migrations.Update("202612281700001_IndexCopilotPromptSentiment");
                db.Execute($@"
INSERT dbo.copilot_interaction_types (name) VALUES (N'aiResponse');
INSERT conversation_content.capture_state (singleton,full_capture_enabled,summaries_enabled,retention_days,full_capture_since_utc)
VALUES (1,1,0,30,DATEADD(DAY,-29,GETUTCDATE()));
DECLARE @end datetime = DATEADD(MINUTE,-1,GETUTCDATE()), @base int = 0;
SELECT TOP ({Math.Max(Messages, retained / 10)}) CONVERT(int,ROW_NUMBER() OVER (ORDER BY (SELECT NULL))) n
INTO #numbers FROM sys.all_objects a CROSS JOIN sys.all_objects b;
CREATE UNIQUE CLUSTERED INDEX ix ON #numbers(n);
INSERT dbo.users (user_name)
SELECT CONCAT('person-', n, '@contoso.com') FROM #numbers WHERE n <= {users} ORDER BY n;
INSERT dbo.copilot_interaction_sessions (session_ref,user_id)
SELECT CONCAT('synthetic-',n),(n-1)%{users}+1 FROM #numbers WHERE n <= {retained / 10} ORDER BY n;
WHILE @base < {retained}
BEGIN
 INSERT dbo.copilot_interactions (graph_interaction_id, session_id, user_id, created_utc, interaction_type_id,
  body_char_count, body_word_count, attachment_count, link_count, mention_count, context_count)
 SELECT CONCAT('synthetic-',@base+n),(@base+n-1)/10+1,((@base+n-1)/10)%{users}+1,
  DATEADD(SECOND, (@base+n-{retained})*{interval}, @end),1,3300,500,0,0,0,0
 FROM #numbers WHERE n <= {Messages} ORDER BY n;
 SET @base += {Messages};
END;");
                var end = (DateTime)db.Scalar($"SELECT DATEADD(SECOND,{interval},MAX(created_utc)) FROM dbo.copilot_interactions;");
                db.Execute(@"CREATE FUNCTION dbo.measure_decompress(@v varbinary(max)) RETURNS varbinary(max)
WITH INLINE = OFF AS BEGIN RETURN DECOMPRESS(@v); END;");

                var baseline = new Dictionary<(int, string), string[]>();
                foreach (bool upgraded in new[] { false, true })
                {
                    var clock = Stopwatch.StartNew();
                    if (upgraded)
                    {
                        migrations.Update(FilterConversationSearch.MigrationId);
                        Console.WriteLine($"Upgrade on populated database: {clock.ElapsedMilliseconds} ms");
                        Assert.AreEqual(0, db.Scalar("SELECT COUNT(*) FROM conversation_content.interaction_bodies WHERE search_filter_v1 IS NOT NULL;"));
                        db.Execute("TRUNCATE TABLE conversation_content.interaction_bodies;");
                        clock.Restart();
                    }
                    await Capture(db, end, upgraded, retained, interval);
                    Console.WriteLine($"Upgraded={upgraded}; capture including generation={clock.ElapsedMilliseconds} ms");
                    if (retained > Messages)
                    {
                        // Repeat the same compressed corpus outside the search windows to exercise real table
                        // cardinalities and storage overhead without timing two million calls to the generator.
                        var column = upgraded ? ", search_filter_v1" : "";
                        db.Execute($@"
DECLARE @base int = 0;
WHILE @base < {retained - Messages}
BEGIN
 INSERT conversation_content.interaction_bodies (interaction_id, created_utc, kind, content_format, char_count, body, capture_version{column})
 SELECT i.id, i.created_utc, b.kind, b.content_format, b.char_count, b.body, b.capture_version{column}
 FROM conversation_content.interaction_bodies b
 JOIN dbo.copilot_interactions i ON i.id = b.interaction_id - {retained - Messages} + @base
 WHERE b.interaction_id > {retained - Messages} AND i.id > @base AND i.id <= @base + {Messages}
 OPTION (RECOMPILE);
 SET @base += {Messages};
END;");
                    }
                    Assert.AreEqual(retained, db.Scalar("SELECT COUNT(*) FROM conversation_content.interaction_bodies;"));
                    Console.WriteLine($"Upgraded={upgraded}; body used KB={db.Scalar("SELECT SUM(used_page_count)*8 FROM sys.dm_db_partition_stats WHERE object_id=OBJECT_ID('conversation_content.interaction_bodies')")}");
                    db.Execute("UPDATE STATISTICS conversation_content.interaction_bodies WITH FULLSCAN;");
                    foreach (var count in new[] { Messages / 10, Messages })
                    foreach (var term in new[] { CommonWord, RareWord, MissingWord })
                    {
                        var start = end.AddSeconds(-interval * count);
                        var runs = new List<Run>();
                        for (var i = 0; i < 4; i++)
                        {
                            var run = await Search(db, start, end, term);
                            if (i != 0) runs.Add(run);
                            if (!baseline.TryGetValue((count, term), out var expected)) baseline.Add((count, term), run.Hits);
                            else CollectionAssert.AreEqual(expected, run.Hits);
                            Assert.AreEqual(term == CommonWord ? 50 : term == MissingWord ? 0 : count == Messages ? 2 : 1, run.Hits.Length);
                            Assert.AreEqual(0, run.Audits);
                        }
                        long Median(Func<Run, long> get) => runs.Select(get).OrderBy(x => x).ElementAt(1);
                        Console.WriteLine($"Upgraded={upgraded}, window={count}, term={term}: ms={Median(r => r.Ms)}, " +
                            $"SQL ms={Median(r => r.SqlMs)}, logical reads={Median(r => r.Reads)}, pages={Median(r => r.Pages)}, " +
                            $"audits={Median(r => r.Audits)}, returned messages={Median(r => r.Candidates)}");
                    }
                    Plan(db, end);
                    // Count actual DECOMPRESS calls with an opaque wrapper only on an untimed replay.
                    var definition = upgraded ? FilterConversationSearch.ListThreads_Sql : WidenCopilotInteractionIds.ListThreads_Sql;
                    db.Execute(definition.Replace("DECOMPRESS(", "dbo.measure_decompress("));
                    foreach (var count in new[] { Messages / 10, Messages })
                    foreach (var term in new[] { CommonWord, RareWord, MissingWord })
                    {
                        long Calls() => (long)db.Scalar(@"SELECT ISNULL(SUM(execution_count),0) FROM sys.dm_exec_function_stats
WHERE database_id=DB_ID() AND object_id=OBJECT_ID('dbo.measure_decompress');");
                        var before = Calls();
                        var run = await Search(db, end.AddSeconds(-interval * count), end, term);
                        CollectionAssert.AreEqual(baseline[(count, term)], run.Hits);
                        Console.WriteLine($"Upgraded={upgraded}, window={count}, term={term}: decompress={Calls()-before}, replay pages={run.Pages}");
                    }
                    db.Execute(definition);
                }
            }
        }

        private static async Task Capture(ScratchDatabase db, DateTime end, bool upgraded, int retained, int interval)
        {
            var random = new Random(1000);
            var milliseconds = new List<long>();
            var words = ("the meeting plan report status forecast budget customer deadline prepare roadmap " +
                "a change proposal market schedule agenda brief next review findings decision " +
                "quarterly revenue numbers for data account work result minutes share send line " +
                "document summary tracking action owner test table discussion note open respond team " +
                "option problems item colleagues group outline update list priority sample discussion").Split(' ');
            for (int start = 1; start <= Messages; start += 500)
            {
                var rows = Enumerable.Range(start, 500).Select(id =>
                {
                    var format = id % 10 != 1 ? ConversationContentFormat.Text
                        : id % 20 == 1 ? ConversationContentFormat.Html : ConversationContentFormat.Envelope;
                    var text = CommonWord + (id % 19 == 0 ? " résumé " : " ") +
                        string.Join(" ", Enumerable.Range(0, 450).Select(_ => words[random.Next(words.Length)])) +
                        (id == 11 || id == 18011 ? " " + RareWord : "");
                    if (format == ConversationContentFormat.Html) text = "<p>" + text + "</p>";
                    if (format == ConversationContentFormat.Envelope)
                        text = "{\"v\":1,\"body\":{\"contentType\":\"text\",\"content\":\"" + text + "\"}}";
                    return new InteractionBodyRow
                    {
                        InteractionId = retained - Messages + id, CreatedUtc = end.AddSeconds((id - Messages - 1) * interval), Format = format,
                        CharCount = text.Length, Body = ConversationContentCodec.Compress(text),
                        SearchFilter = upgraded ? ConversationSearchFilter.Create(format, text) : null
                    };
                }).ToList();
                var clock = Stopwatch.StartNew();
                Assert.AreEqual(rows.Count, await ConversationContentStore.CaptureBodiesAsync(db.ConnectionString, rows));
                milliseconds.Add(clock.ElapsedMilliseconds);
            }
            Console.WriteLine($"Upgraded={upgraded}; capture batch median={milliseconds.OrderBy(t => t).ElementAt(milliseconds.Count/2)} ms, " +
                $"maximum={milliseconds.Max()} ms, SQL totals=" + db.Scalar(@"
SELECT CONCAT(SUM(execution_count),' calls, ',SUM(total_logical_reads),' reads, ',SUM(total_worker_time)/1000,' CPU ms, ',
 MAX(max_worker_time)/1000,' worst CPU ms') FROM sys.dm_exec_procedure_stats
WHERE database_id=DB_ID() AND object_id=OBJECT_ID('conversation_content.capture_interaction_bodies');"));
        }

        private sealed class Run
        {
            internal long Ms, SqlMs, Reads;
            internal int Pages, Candidates, Audits;
            internal string[] Hits;
        }

        private static async Task<Run> Search(ScratchDatabase db, DateTime start, DateTime end, string term)
        {
            long Total(string column) => (long)db.Scalar($@"SELECT ISNULL(SUM({column}),0) FROM sys.dm_exec_procedure_stats
WHERE database_id=DB_ID() AND object_id=OBJECT_ID('conversation_content.list_threads');");
            int Audits() => (int)db.Scalar("SELECT COUNT(*) FROM conversation_content.read_audit;");
            var result = new Run();
            var ids = new HashSet<int>();
            var hits = new List<string>();
            var request = new ConversationThreadListRequest { FromUtc = start, ToUtc = end, Search = term };
            var before = (Reads: Total("total_logical_reads"), Us: Total("total_elapsed_time"), Audits: Audits());
            var clock = Stopwatch.StartNew();
            while (true)
            {
                var page = await ConversationContentStore.ListThreadsAsync(db.ConnectionString, request);
                result.Pages++;
                result.Candidates += page.Matches.Count;
                foreach (var item in ConversationThreadText.Threads(page, term, null))
                    if (ids.Add(item.ConversationId)) hits.Add(item.Match.InteractionId);
                if (!page.MoreAvailable || hits.Count >= 50) break;
                Assert.IsTrue(page.Scanned > 0 && result.Pages < Messages);
                request.AfterCreatedUtc = page.ResumeAfterCreatedUtc;
                request.AfterInteractionId = page.ResumeAfterInteractionId;
                request.CaptureVersion = page.CaptureVersion;
            }
            result.Ms = clock.ElapsedMilliseconds;
            result.SqlMs = (Total("total_elapsed_time") - before.Us) / 1000;
            result.Reads = Total("total_logical_reads") - before.Reads;
            result.Audits = Audits() - before.Audits;
            result.Hits = hits.ToArray();
            Assert.IsTrue(result.Reads > 0 && result.SqlMs >= 0);
            return result;
        }

        private static void Plan(ScratchDatabase db, DateTime end)
        {
            using (var connection = new SqlConnection(db.ConnectionString))
            using (var cmd = new SqlCommand(@"SET STATISTICS XML, IO, TIME ON;
EXEC conversation_content.list_threads @reason_code=0, @from_utc=@start, @to_utc=@end, @search=@term, @max_scanned=500;", connection))
            {
                var operators = new HashSet<string>();
                connection.InfoMessage += (_, e) =>
                {
                    foreach (SqlError error in e.Errors)
                        if (Regex.IsMatch(error.Message, @"Table '(interaction_bodies|read_audit)'"))
                            Console.WriteLine(error.Message);
                };
                connection.Open();
                cmd.Parameters.AddWithValue("@start", end.AddDays(-1));
                cmd.Parameters.AddWithValue("@end", end);
                cmd.Parameters.AddWithValue("@term", MissingWord);
                using (var reader = cmd.ExecuteReader())
                {
                    do
                    {
                        if (reader.FieldCount != 1 || !reader.GetName(0).Contains("Showplan")) continue;
                        while (reader.Read())
                        {
                            var plan = XDocument.Parse(reader.GetString(0));
                            foreach (var obj in plan.Descendants().Where(x => x.Name.LocalName == "Object" &&
                                (string)x.Attribute("Table") == "[interaction_bodies]" && x.Attribute("Index") != null))
                            {
                                var op = obj.Ancestors().FirstOrDefault(x => x.Name.LocalName == "RelOp");
                                if (op != null) operators.Add($"{op.Attribute("PhysicalOp")?.Value}:{obj.Attribute("Index")?.Value}");
                            }
                        }
                    } while (reader.NextResult());
                }
                Assert.IsTrue(operators.Count > 0);
                Console.WriteLine("Body operators: " + string.Join(", ", operators));
            }
        }
    }
}

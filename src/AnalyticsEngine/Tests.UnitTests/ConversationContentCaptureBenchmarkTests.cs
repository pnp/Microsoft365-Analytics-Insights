using Common.Entities;
using Common.Entities.Config;
using Common.Entities.ConversationContent;
using Common.Entities.Entities.Copilot;
using Common.Entities.PromptCategories;
using Common.Entities.State;
using DataUtils;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using WebJob.Office365ActivityImporter.Engine.Graph.Copilot.InteractionHistory;

namespace Tests.UnitTests
{
    /// <summary>
    /// Benchmark for milestone 27 gate M1: what full conversation-content capture adds to the Copilot interaction
    /// history import. It runs the real <see cref="CopilotInteractionHistoryImporter"/> against a LocalDB database with
    /// the M27 schema, with full capture off and then on (summaries off), at the importer's default chunk size and Graph
    /// load parallelism, with a simulated Graph latency per user load.
    /// <para>
    /// Per chunk it reports the save (<c>SaveChunkAsync</c>), the content flush (<c>FlushChunkAsync</c>, which runs after
    /// the save and before the next chunk loads, so it is the serial share that gate M1 limits to 25% of the save), the
    /// parallel load phase (where the bodies are compressed, on the Graph loader threads) and the cycle wall-clock.
    /// The phases are timed from outside the importer: the context factory records when each context is created and
    /// disposed (per chunk: remove-already-imported, save, watermarks), and the content sink records each capture call.
    /// </para>
    /// <para>
    /// Never runs in CI: it is Inconclusive unless <c>M27_CAPTURE_BENCHMARK=1</c>. Optional settings, all prefixed
    /// <c>M27_CAPTURE_BENCHMARK</c>: <c>_CONNECTION</c> (a LocalDB connection string; by default the configured LocalDB
    /// server with the database <c>ConversationContentCaptureBench</c>, never the unit-test database), <c>_USERS</c> per
    /// cycle (default 100), <c>_INTERACTIONS_PER_USER</c> (comma list, default "20,80"), <c>_LATENCIES_MS</c> (comma
    /// list, default "0,150"), <c>_RUNS</c> (default 2) and <c>_RESULTS</c> (the markdown report's path). The target
    /// database is created and migrated if it does not exist, and keeps the synthetic rows each cycle writes. Every
    /// user, message and body is synthetic.
    /// </para>
    /// </summary>
    [TestClass]
    public class ConversationContentCaptureBenchmarkTests
    {
        private const string EnableVariable = "M27_CAPTURE_BENCHMARK";
        private const string DefaultDatabase = "ConversationContentCaptureBench";
        private const double SerialShareGate = 0.25;
        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        private static double NowMs => Clock.Elapsed.TotalMilliseconds;

        [TestMethod]
        [TestCategory("Benchmark")]
        public async Task RealImporter_FullCaptureOffVersusOn_SerialShareOfTheChunkSave()
        {
            if (Environment.GetEnvironmentVariable(EnableVariable) != "1")
                Assert.Inconclusive($"Benchmark only: set {EnableVariable}=1 to run it.");
            if (!Guid.TryParse(AnalyticsConfig.AppSettings["TenantGUID"], out _)) // net10: AnalyticsConfig, never ConfigurationManager
                Assert.Inconclusive("The importer's AppConfig needs a TenantGUID in the test config. Any GUID will do, the zero GUID for example: nothing calls the tenant.");

            var connection = BenchmarkConnection();
            var users = IntSetting(EnableVariable + "_USERS", 100);
            var sizes = ListSetting(EnableVariable + "_INTERACTIONS_PER_USER", "20,80");
            var latencies = ListSetting(EnableVariable + "_LATENCIES_MS", "0,150");
            var runs = IntSetting(EnableVariable + "_RUNS", 2);
            var resultsPath = Environment.GetEnvironmentVariable(EnableVariable + "_RESULTS")
                ?? Path.Combine(Environment.CurrentDirectory, $"m27-capture-benchmark-{DateTime.UtcNow:yyyyMMdd-HHmmss}.md");

            System.Data.Entity.Database.SetInitializer<TimedContext>(null);
            using (var migrate = new AnalyticsEntitiesContext(connection, true, true))
                migrate.Database.Initialize(true);
            var status = await ConversationContentStore.GetStatusAsync(connection);
            if (!status.Installed) Assert.Inconclusive("The benchmark database has no conversation_content schema.");

            // Record full capture as on, as the ConversationContent stage does at the start of a cycle with it switched on.
            await ConversationContentMaintenance.RunAsync(Settings(connection, users, true), AnalyticsLogger.ConsoleOnlyTracer());
            status = await ConversationContentStore.GetStatusAsync(connection);
            Assert.IsTrue(status.FullCaptureEnabled && status.FullCaptureSinceUtc != null, "Full capture must be recorded as on.");
            var since = status.FullCaptureSinceUtc.Value;
            var createdBase = (since > DateTime.UtcNow.AddMinutes(-10) ? since : DateTime.UtcNow.AddMinutes(-10)).AddSeconds(1);
            while (DateTime.UtcNow < createdBase.AddSeconds(2)) await Task.Delay(250);

            var pool = TextPool(4_200_000);
            var results = new List<CycleResult>();
            var report = new StringBuilder();
            report.AppendLine("# Conversation content capture: real importer, full capture off vs on (gate M1)");
            report.AppendLine();
            report.AppendLine($"- Started {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC; {users} users per cycle; importer defaults (chunk size, Graph load parallelism); summaries off.");
            report.AppendLine($"- Capture batches: {ConversationContentStore.BodyBatchRows} rows / {ConversationContentStore.BodyBatchBytes / 1048576.0:N1} MB per call.");
            report.AppendLine("- Bodies: prompts 60-1,000 chars; responses 400-6,000 chars, 1% 50-200 K chars, 0.1% 1-2 M chars; synthetic words.");
            report.AppendLine();

            // Warm-up: EF model, query plans, JIT and connection pools. Not recorded.
            foreach (var capture in new[] { false, true })
                await RunCycleAsync(connection, Math.Min(users, 25), 20, 0, capture, 7, createdBase, pool);

            for (var s = 0; s < sizes.Length; s++)
                for (var l = 0; l < latencies.Length; l++)
                    for (var r = 0; r < runs; r++)
                    {
                        var seed = 1000 * s + 100 * l + r;
                        // Alternate which mode goes first, so drift on a shared machine does not favour one.
                        foreach (var capture in r % 2 == 0 ? new[] { false, true } : new[] { true, false })
                        {
                            var result = await RunCycleAsync(connection, users, sizes[s], latencies[l], capture, seed, createdBase, pool);
                            result.Run = r;
                            results.Add(result);
                            Console.WriteLine(result.OneLine());
                        }
                    }

            WriteReport(report, results);
            File.WriteAllText(resultsPath, report.ToString());
            Console.WriteLine(report.ToString());
            Console.WriteLine("Report: " + resultsPath);

            var broken = results.Where(x => x.Problem != null).ToList();
            Assert.AreEqual(0, broken.Count, string.Join("; ", broken.Select(x => x.Problem)));
        }

        #region One cycle

        private static async Task<CycleResult> RunCycleAsync(string connection, int users, int perUser, int latencyMs, bool capture,
            int seed, DateTime createdBase, string pool)
        {
            var tag = Guid.NewGuid().ToString("N").Substring(0, 10);
            var upns = Enumerable.Range(0, users).Select(i => $"m27-capture-{tag}-{i:D4}@contoso.com").ToList();
            using (var db = new AnalyticsEntitiesContext(connection, true, false))
            {
                foreach (var upn in upns) db.users.Add(new User { UserPrincipalName = upn, AccountEnabled = true });
                await db.SaveChangesAsync();
            }

            var source = new SyntheticSource(BuildInteractions(upns, perUser, createdBase, seed, pool, tag), latencyMs);
            var factory = new TimingContextFactory(connection);
            var sink = new TimedSink(new SqlConversationContentSink(connection));
            var importer = new CopilotInteractionHistoryImporter(AnalyticsLogger.ConsoleOnlyTracer(), Settings(connection, users, capture), source,
                new DisabledEnricher(), new FixedPilot(upns), new UserGroupsFilterModel("Contoso synthetic pilot"),
                dbContextFactory: factory,
                promptClassifier: new PromptCategoryClassifier(null, null),
                promptRunStore: new PromptCategoryRunStore(new InMemoryKeyValueStore()))
            {
                ConversationContentSink = sink,
                ScopePurgeMayOverlap = (since, token) => Task.FromResult(false)
            };

            var startedUtc = DateTime.UtcNow;
            var started = NowMs;
            var run = await importer.ImportAsync();
            var cycleMs = NowMs - started;

            var result = new CycleResult
            {
                StartedUtc = startedUtc,
                FinishedUtc = DateTime.UtcNow,
                Capture = capture,
                LatencyMs = latencyMs,
                PerUser = perUser,
                CycleMs = cycleMs,
                Saved = run?.InteractionsSaved ?? 0,
                Captured = sink.Calls.Sum(c => c.Captured),
                CaptureCalls = sink.Calls.Count,
                CompressedBytes = sink.Calls.Sum(c => c.CompressedBytes),
                UncompressedBytes = sink.Calls.Sum(c => c.UncompressedBytes)
            };

            if (run == null || run.Error != null) result.Problem = $"cycle failed: {run?.Error ?? "no run log"}";
            else if (run.InteractionsSaved != users * perUser) result.Problem = $"saved {run.InteractionsSaved} of {users * perUser}";
            else if (capture && result.Captured != run.InteractionsSaved) result.Problem = $"captured {result.Captured} of {run.InteractionsSaved}";
            else if (capture && sink.Gaps > 0) result.Problem = $"{sink.Gaps} capture gap(s) recorded";
            else if (!capture && sink.Calls.Count > 0) result.Problem = "capture off, but bodies were stored";

            result.Chunks = Chunks(factory.Spans, sink.Calls, out var problem);
            if (problem != null) result.Problem = result.Problem ?? problem;
            return result;
        }

        /// <summary>
        /// Splits a cycle's contexts into chunks. The importer makes one context to select the users, then three per chunk
        /// (drop already-imported rows, save, watermarks) and one for the run log. The flush runs between the save
        /// context's disposal and the watermark context's creation; the load runs before the first context of the chunk.
        /// </summary>
        private static List<ChunkTiming> Chunks(List<ContextSpan> spans, List<SinkCall> calls, out string problem)
        {
            problem = null;
            var chunks = new List<ChunkTiming>();
            if (spans.Count < 5 || (spans.Count - 2) % 3 != 0 || spans.Any(s => double.IsNaN(s.Disposed)))
            {
                problem = $"unexpected context pattern ({spans.Count} contexts)";
                return chunks;
            }

            var previousEnd = spans[0].Disposed;
            for (var k = 0; k < (spans.Count - 2) / 3; k++)
            {
                var remove = spans[1 + 3 * k];
                var save = spans[2 + 3 * k];
                var watermarks = spans[3 + 3 * k];
                var inFlush = calls.Where(c => c.Start >= save.Disposed && c.End <= watermarks.Created).ToList();
                chunks.Add(new ChunkTiming
                {
                    LoadMs = remove.Created - previousEnd,
                    SaveMs = save.Disposed - save.Created,
                    FlushMs = watermarks.Created - save.Disposed,
                    CaptureCallMs = inFlush.Sum(c => c.End - c.Start),
                    CaptureCalls = inFlush.Count,
                    BodyRows = inFlush.Sum(c => c.Rows)
                });
                previousEnd = watermarks.Disposed;
            }
            return chunks;
        }

        #endregion

        #region Report

        private static void WriteReport(StringBuilder report, List<CycleResult> results)
        {
            // A cycle that failed (a commit timed out while the disk stalled, say) says nothing about the steady state,
            // and a part-cycle would let one stalled chunk decide the gate, so only clean cycles are summarised.
            var clean = results.Where(r => r.Problem == null).ToList();
            report.AppendLine("## Summary per configuration (all runs pooled)");
            report.AppendLine();
            if (clean.Count < results.Count)
            {
                report.AppendLine($"{results.Count - clean.Count} of {results.Count} cycles failed and are left out of both tables; they are listed under *Every cycle*.");
                report.AppendLine();
            }
            report.AppendLine("| Rows per chunk | Graph latency | Capture | Chunks | Save ms median (p95) | Flush ms median (p95) | Capture calls per chunk | Serial share median (p95) | Σ flush / Σ save | Load ms per chunk median | Cycle ms median |");
            report.AppendLine("|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|");
            var groups = clean.GroupBy(r => new { r.PerUser, r.LatencyMs, r.Capture }).OrderBy(g => g.Key.PerUser).ThenBy(g => g.Key.LatencyMs).ThenBy(g => g.Key.Capture);
            foreach (var g in groups)
            {
                var chunks = g.SelectMany(r => r.Chunks).ToList();
                var shares = chunks.Where(c => c.SaveMs > 0).Select(c => c.FlushMs / c.SaveMs).ToList();
                var rowsPerChunk = g.First().PerUser * 25;
                report.AppendLine($"| {rowsPerChunk:N0} | {g.Key.LatencyMs} ms | {(g.Key.Capture ? "on" : "off")} | {chunks.Count} | " +
                    $"{F(Percentile(chunks.Select(c => c.SaveMs), 0.5))} ({F(Percentile(chunks.Select(c => c.SaveMs), 0.95))}) | " +
                    $"{F(Percentile(chunks.Select(c => c.FlushMs), 0.5))} ({F(Percentile(chunks.Select(c => c.FlushMs), 0.95))}) | " +
                    $"{(chunks.Count == 0 ? 0 : chunks.Average(c => c.CaptureCalls)):N1} | " +
                    $"{P(Percentile(shares, 0.5))} ({P(Percentile(shares, 0.95))}) | " +
                    $"{P(chunks.Sum(c => c.FlushMs) / Math.Max(1, chunks.Sum(c => c.SaveMs)))} | " +
                    $"{F(Percentile(chunks.Select(c => c.LoadMs), 0.5))} | {F(Percentile(g.Select(r => r.CycleMs), 0.5))} |");
            }

            report.AppendLine();
            report.AppendLine($"## On vs off (medians), and gate M1 (flush ≤ {SerialShareGate:P0} of the save)");
            report.AppendLine();
            report.AppendLine("| Rows per chunk | Graph latency | Save on/off | Load phase on/off | Cycle on/off | Cycle ms off → on | Σ flush / Σ save (on) | p95 chunk share (on) | Compression | Gate |");
            report.AppendLine("|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|");
            foreach (var pair in results.GroupBy(r => new { r.PerUser, r.LatencyMs }).OrderBy(g => g.Key.PerUser).ThenBy(g => g.Key.LatencyMs))
            {
                var on = pair.Where(r => r.Capture && r.Problem == null).ToList();
                var off = pair.Where(r => !r.Capture && r.Problem == null).ToList();
                if (on.Count == 0 || off.Count == 0)
                {
                    report.AppendLine($"| {pair.Key.PerUser * 25:N0} | {pair.Key.LatencyMs} ms | | | | | | | | NOT MEASURED: no clean cycle {(on.Count == 0 ? "with" : "without")} capture |");
                    continue;
                }
                var onChunks = on.SelectMany(r => r.Chunks).ToList();
                var offChunks = off.SelectMany(r => r.Chunks).ToList();
                var saveRatio = Percentile(onChunks.Select(c => c.SaveMs), 0.5) / Percentile(offChunks.Select(c => c.SaveMs), 0.5);
                var loadRatio = Percentile(onChunks.Select(c => c.LoadMs), 0.5) / Percentile(offChunks.Select(c => c.LoadMs), 0.5);
                var cycleOn = Percentile(on.Select(r => r.CycleMs), 0.5);
                var cycleOff = Percentile(off.Select(r => r.CycleMs), 0.5);
                var share = onChunks.Sum(c => c.FlushMs) / Math.Max(1, onChunks.Sum(c => c.SaveMs));
                var p95 = Percentile(onChunks.Where(c => c.SaveMs > 0).Select(c => c.FlushMs / c.SaveMs), 0.95);
                var compression = on.Sum(r => r.UncompressedBytes) / (double)Math.Max(1, on.Sum(r => r.CompressedBytes));
                report.AppendLine($"| {pair.Key.PerUser * 25:N0} | {pair.Key.LatencyMs} ms | {saveRatio:N2}× | {loadRatio:N2}× | {cycleOn / cycleOff:N2}× | " +
                    $"{F(cycleOff)} → {F(cycleOn)} | {P(share)} | {P(p95)} | {compression:N1}× | {(share <= SerialShareGate ? "PASS" : "FAIL")} |");
            }

            report.AppendLine();
            report.AppendLine("## Every cycle");
            report.AppendLine();
            report.AppendLine("| UTC start | UTC end | Rows per chunk | Latency | Capture | Run | Saved | Bodies captured | Capture calls | Cycle ms | Per chunk: load / save / flush (capture call) ms | Problem |");
            report.AppendLine("|---|---|---:|---:|---|---:|---:|---:|---:|---:|---|---|");
            foreach (var r in results)
            {
                var perChunk = string.Join("; ", r.Chunks.Select(c => $"{F(c.LoadMs)} / {F(c.SaveMs)} / {F(c.FlushMs)} ({F(c.CaptureCallMs)})"));
                report.AppendLine($"| {r.StartedUtc:HH:mm:ss} | {r.FinishedUtc:HH:mm:ss} | {r.PerUser * 25:N0} | {r.LatencyMs} | {(r.Capture ? "on" : "off")} | {r.Run} | " +
                    $"{r.Saved:N0} | {r.Captured:N0} | {r.CaptureCalls} | {F(r.CycleMs)} | {perChunk} | {r.Problem ?? ""} |");
            }
        }

        private static string F(double value) => double.IsNaN(value) ? "n/a" : value.ToString("N0", CultureInfo.InvariantCulture);

        private static string P(double value) => double.IsNaN(value) || double.IsInfinity(value) ? "n/a" : value.ToString("P1", CultureInfo.InvariantCulture);

        private static double Percentile(IEnumerable<double> values, double p)
        {
            var sorted = values.OrderBy(v => v).ToArray();
            if (sorted.Length == 0) return double.NaN;
            var rank = (int)Math.Ceiling(p * sorted.Length) - 1;
            return sorted[Math.Max(0, Math.Min(sorted.Length - 1, rank))];
        }

        #endregion

        #region Synthetic data and settings

        private static AppConfig Settings(string connection, int users, bool capture)
        {
            var values = new Dictionary<string, string> { [ConversationContentSettings.FullCaptureEnabledName] = capture ? "true" : "false" };
            return new AppConfig
            {
                CopilotInteractionHistoryMaxUsersPerCycle = users,
                ConnectionStrings = new AppConnectionStrings { DatabaseConnectionString = connection },
                ConversationContent = ConversationContentSettings.Read(name => values.TryGetValue(name, out var v) ? v : null)
            };
        }

        private static string BenchmarkConnection()
        {
            var unitTest = AnalyticsConfig.ConnectionStrings["SPOInsightsEntities"]?.ConnectionString; // net10: AnalyticsConfig, never ConfigurationManager
            var configured = Environment.GetEnvironmentVariable(EnableVariable + "_CONNECTION");
            if (string.IsNullOrWhiteSpace(configured) && unitTest == null)
                Assert.Inconclusive($"Set {EnableVariable}_CONNECTION to a LocalDB connection string.");
            var builder = string.IsNullOrWhiteSpace(configured)
                ? new SqlConnectionStringBuilder(unitTest) { InitialCatalog = DefaultDatabase }
                : new SqlConnectionStringBuilder(configured);
            if (builder.DataSource.IndexOf("(localdb)", StringComparison.OrdinalIgnoreCase) < 0)
                Assert.Inconclusive("The capture benchmark only runs against LocalDB: it creates, migrates and fills its own synthetic database.");
            if (unitTest != null && string.Equals(builder.InitialCatalog, new SqlConnectionStringBuilder(unitTest).InitialCatalog, StringComparison.OrdinalIgnoreCase))
                Assert.Inconclusive("The capture benchmark never writes to the unit-test database; point it at a database of its own.");
            builder.MultipleActiveResultSets = true;
            return builder.ConnectionString;
        }

        private static int IntSetting(string name, int fallback) =>
            int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : fallback;

        private static int[] ListSetting(string name, string fallback) =>
            (Environment.GetEnvironmentVariable(name) ?? fallback)
                .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(v => int.Parse(v.Trim(), CultureInfo.InvariantCulture))
                .ToArray();

        /// <summary>Random words from a small synthetic vocabulary: compresses about as well as ordinary prose.</summary>
        private static string TextPool(int length)
        {
            var words = ("Contoso quarterly forecast revenue pipeline customer account summary meeting notes action items owner deadline " +
                "project status risk mitigation budget approval proposal draft review feedback schedule milestone delivery team " +
                "region sales marketing campaign launch product feature roadmap release priority backlog support ticket escalation " +
                "policy compliance training onboarding hiring plan objective result metric dashboard report analysis trend growth " +
                "decline variance target baseline estimate assumption scenario option recommendation decision next steps follow " +
                "up email reply thread document spreadsheet presentation slide chart table figure appendix reference source the " +
                "a an of to in for on with by from and or but not this that these those we you they it is are was were will would " +
                "should could can may might must please thanks regards").Split(' ');
            var random = new Random(27);
            var text = new StringBuilder(length + 32);
            while (text.Length < length)
            {
                text.Append(words[random.Next(words.Length)]);
                text.Append(random.Next(14) == 0 ? ". " : " ");
            }
            return text.ToString(0, length);
        }

        private static Dictionary<string, AiInteraction[]> BuildInteractions(IReadOnlyList<string> upns, int perUser, DateTime createdBase,
            int seed, string pool, string tag)
        {
            var random = new Random(seed);
            var byUpn = new Dictionary<string, AiInteraction[]>(StringComparer.OrdinalIgnoreCase);
            for (var u = 0; u < upns.Count; u++)
            {
                var items = new AiInteraction[perUser];
                for (var k = 0; k < perUser; k++)
                {
                    var prompt = k % 2 == 0;
                    var length = prompt ? 60 + random.Next(941) : ResponseLength(random);
                    var text = pool.Substring(random.Next(pool.Length - length), length);
                    items[k] = new AiInteraction
                    {
                        Id = $"{tag}-{u:D4}-{k:D4}",
                        SessionId = $"{tag}-{u:D4}-thread-{k / 10:D3}",
                        RequestId = $"{tag}-{u:D4}-request-{k / 2:D4}",
                        InteractionType = prompt ? InteractionTypes.UserPrompt : InteractionTypes.AiResponse,
                        CreatedDateTime = createdBase.AddMilliseconds(10 * k + u % 10),
                        Body = prompt
                            ? new AiInteractionBody { ContentType = "text", Content = text }
                            : new AiInteractionBody { ContentType = "html", Content = "<p>" + text + "</p>" }
                    };
                }
                byUpn[upns[u]] = items;
            }
            return byUpn;
        }

        private static int ResponseLength(Random random)
        {
            var p = random.NextDouble();
            if (p < 0.001) return 1_000_000 + random.Next(1_000_001);
            if (p < 0.011) return 50_000 + random.Next(150_001);
            return 400 + random.Next(5_601);
        }

        #endregion

        #region Timing seams

        private sealed class ContextSpan
        {
            public double Created;
            public double Disposed = double.NaN;
        }

        private sealed class SinkCall
        {
            public double Start;
            public double End;
            public int Rows;
            public int Captured;
            public long CompressedBytes;
            public long UncompressedBytes;
        }

        private sealed class ChunkTiming
        {
            public double LoadMs;
            public double SaveMs;
            public double FlushMs;
            public double CaptureCallMs;
            public int CaptureCalls;
            public int BodyRows;
        }

        private sealed class CycleResult
        {
            public DateTime StartedUtc;
            public DateTime FinishedUtc;
            public bool Capture;
            public int LatencyMs;
            public int PerUser;
            public int Run;
            public double CycleMs;
            public int Saved;
            public int Captured;
            public int CaptureCalls;
            public long CompressedBytes;
            public long UncompressedBytes;
            public List<ChunkTiming> Chunks = new List<ChunkTiming>();
            public string Problem;

            public string OneLine() =>
                $"{StartedUtc:HH:mm:ss} rows/chunk={PerUser * 25} latency={LatencyMs}ms capture={(Capture ? "on" : "off")} run={Run} " +
                $"cycle={CycleMs:N0}ms saved={Saved} captured={Captured} save={Chunks.Sum(c => c.SaveMs):N0}ms " +
                $"flush={Chunks.Sum(c => c.FlushMs):N0}ms load={Chunks.Sum(c => c.LoadMs):N0}ms {Problem}";
        }

        /// <summary>The importer's own context, timed from creation to disposal.</summary>
        public sealed class TimedContext : AnalyticsEntitiesContext
        {
            private Action _disposed;

            public TimedContext(string connection, Action disposed) : base(connection, true, false) { _disposed = disposed; }

            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
                if (disposing) { _disposed?.Invoke(); _disposed = null; }
            }
        }

        private sealed class TimingContextFactory : IAnalyticsDbContextFactory
        {
            private readonly string _connection;
            public readonly List<ContextSpan> Spans = new List<ContextSpan>();

            public TimingContextFactory(string connection) { _connection = connection; }

            public AnalyticsEntitiesContext Create()
            {
                var span = new ContextSpan { Created = NowMs };
                lock (Spans) Spans.Add(span);
                return new TimedContext(_connection, () => span.Disposed = NowMs);
            }
        }

        private sealed class TimedSink : IConversationContentSink
        {
            private readonly IConversationContentSink _inner;
            public readonly List<SinkCall> Calls = new List<SinkCall>();
            public int Gaps;

            public TimedSink(IConversationContentSink inner) { _inner = inner; }

            public Task<ConversationContentStatus> GetStatusAsync(CancellationToken cancellationToken) => _inner.GetStatusAsync(cancellationToken);

            public async Task<int> CaptureBodiesAsync(IReadOnlyList<InteractionBodyRow> batch, CancellationToken cancellationToken)
            {
                var start = NowMs;
                var captured = await _inner.CaptureBodiesAsync(batch, cancellationToken);
                var end = NowMs;
                lock (Calls)
                    Calls.Add(new SinkCall
                    {
                        Start = start,
                        End = end,
                        Rows = batch.Count,
                        Captured = captured,
                        CompressedBytes = batch.Sum(b => (long)b.Body.Length),
                        UncompressedBytes = batch.Sum(b => b.CharCount * 2L)
                    });
                return captured;
            }

            public Task<int> CaptureSummariesAsync(IReadOnlyList<ResponseSummaryRow> batch, CancellationToken cancellationToken) =>
                _inner.CaptureSummariesAsync(batch, cancellationToken);

            public Task<DateTime?> SummariesSwitchedOnSinceAsync(CancellationToken cancellationToken) => _inner.SummariesSwitchedOnSinceAsync(cancellationToken);

            public Task RecordCaptureGapAsync(CaptureGapKind kind, CaptureGapReason reason, int items, DateTime oldestCreatedUtc,
                DateTime newestCreatedUtc, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref Gaps);
                return _inner.RecordCaptureGapAsync(kind, reason, items, oldestCreatedUtc, newestCreatedUtc, cancellationToken);
            }

            public Task<bool> RecordCapturePassAsync(DateTime coveredToUtc, bool fullCaptureEnabled, bool summariesEnabled,
                CancellationToken cancellationToken) =>
                _inner.RecordCapturePassAsync(coveredToUtc, fullCaptureEnabled, summariesEnabled, cancellationToken);

            public Task<int> RecordUserReadsAsync(IReadOnlyList<UserReadRow> reads, bool fullCaptureEnabled, bool summariesEnabled,
                bool extendOnly, CancellationToken cancellationToken) =>
                _inner.RecordUserReadsAsync(reads, fullCaptureEnabled, summariesEnabled, extendOnly, cancellationToken);

            public Task<IReadOnlyList<UncapturedInteraction>> FindUncapturedAsync(IReadOnlyList<InteractionProbeRow> rows, CancellationToken cancellationToken) =>
                _inner.FindUncapturedAsync(rows, cancellationToken);
        }

        private sealed class SyntheticSource : IAiInteractionSourceLoader
        {
            private readonly Dictionary<string, AiInteraction[]> _byUpn;
            private readonly int _latencyMs;

            public SyntheticSource(Dictionary<string, AiInteraction[]> byUpn, int latencyMs) { _byUpn = byUpn; _latencyMs = latencyMs; }

            public Task<bool> HasInteractionReadAccessAsync() => Task.FromResult(true);

            public async Task<AiInteractionLoadResult> LoadInteractionsForUserAsync(User user, DateTime fromUtc, DateTime toUtc)
            {
                if (_latencyMs > 0) await Task.Delay(_latencyMs);
                return new AiInteractionLoadResult { Interactions = _byUpn[user.UserPrincipalName] };
            }
        }

        private sealed class DisabledEnricher : IInteractionCognitiveEnricher
        {
            public bool IsEnabled => false;
            public Task<int> EnrichAsync(IReadOnlyList<InteractionStats> stats, IReadOnlyList<string> bodies) => Task.FromResult(0);
        }

        private sealed class FixedPilot : IPilotGroupMemberResolver
        {
            private readonly HashSet<string> _upns;
            public FixedPilot(IEnumerable<string> upns) { _upns = new HashSet<string>(upns, StringComparer.OrdinalIgnoreCase); }
            public Task<PilotGroupResolution> GetMemberUpnsAsync(UserGroupsFilterModel filter) => Task.FromResult(new PilotGroupResolution(_upns));
        }

        #endregion
    }
}

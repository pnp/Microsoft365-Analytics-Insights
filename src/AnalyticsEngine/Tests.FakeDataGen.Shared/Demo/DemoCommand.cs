using Newtonsoft.Json;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace Tests.FakeDataGen.Demo
{
    internal static class DemoCommand
    {
        public static int Run(string[] args) => RunCore(args, null);

        public static int RunExisting(string[] args, string connectionString)
        {
            if (string.IsNullOrWhiteSpace(connectionString)
                || args.Count(a => a == "--confirm-existing") != 1)
            {
                Console.Error.WriteLine("Appending synthetic activity requires a TEST database connection string and --confirm-existing.");
                return 2;
            }
            return RunCore(args.Where(a => a != "--confirm-existing").ToArray(), connectionString);
        }

        private static int RunCore(string[] args, string existingConnectionString)
        {
            FileStream summaryFile = null;
            string portalConnectionString = null;
            DemoOptions options = null;
            try
            {
                options = DemoOptions.Parse(args, DateTime.UtcNow, existingConnectionString != null);
                if (options.Help) { Console.WriteLine(DemoOptions.HelpText); return 0; }
                if (options.Output != null)
                    summaryFile = new FileStream(options.Output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                var summary = NewSummary(options);
                var stopwatch = Stopwatch.StartNew();
                using (var cancellation = new CancellationTokenSource())
                {
                    ConsoleCancelEventHandler cancel = (sender, e) => { e.Cancel = true; cancellation.Cancel(); };
                    Console.CancelKeyPress += cancel;
                    try
                    {
                        Console.WriteLine($"Synthetic demo: {options.Users:N0} users, {options.Skus} SKUs, {options.Days} days, seed {options.Seed}, as-of {options.AsOf:yyyy-MM-dd}.");
                        Console.WriteLine("Activity areas: " + DemoAreas.Format(options.Areas));
                        Console.WriteLine("Current assignments only: no historical seat ownership or purchased capacity is inferred.");
                        if (options.Preview)
                        {
                            using (var sink = new CountingDemoSink(summary))
                                new DemoGenerator(options, cancellation.Token).Generate(sink, summary, Console.WriteLine);
                            summary.Status = "Preview";
                        }
                        else if (existingConnectionString != null)
                        {
                            using (var database = new SqlExistingDemoDatabase(existingConnectionString, options, cancellation.Token))
                            {
                                database.Open(Console.WriteLine);
                                using (var sink = new CountingDemoSink(summary, database.CreateSink()))
                                    new DemoGenerator(options, cancellation.Token).Generate(sink, summary, Console.WriteLine);
                                database.Complete(summary, Console.WriteLine);
                                summary.Status = "Appended";
                            }
                        }
                        else
                        {
                            using (var database = new SqlDemoDatabase(options, cancellation.Token))
                            {
                                database.Open(Console.WriteLine);
                                if (database.AlreadyComplete) summary.Status = "AlreadyComplete";
                                else
                                {
                                    using (var sink = new CountingDemoSink(summary, database.CreateSink()))
                                        new DemoGenerator(options, cancellation.Token).Generate(sink, summary, Console.WriteLine);
                                    database.ValidateAndComplete(summary, Console.WriteLine);
                                    summary.Status = "Complete";
                                }
                                portalConnectionString = database.ConnectionString;
                            }
                        }
                    }
                    finally { Console.CancelKeyPress -= cancel; }
                }
                stopwatch.Stop();
                summary.ElapsedMilliseconds = stopwatch.ElapsedMilliseconds;
                using (var process = Process.GetCurrentProcess()) summary.PeakWorkingSetBytes = process.PeakWorkingSet64;
                Console.WriteLine($"{summary.Status}: {summary.TotalRows:N0} source rows; {summary.CompletedProfileWeeks} complete profiling weeks; {stopwatch.Elapsed.TotalSeconds:F1}s.");
                Console.WriteLine("Cohorts: " + string.Join(", ", summary.Cohorts.Select(p => p.Key + "=" + p.Value)));
                Console.WriteLine($"User organisations: {summary.UserOrgTypes:N0} types, {summary.UserOrgValues:N0} values; assignments "
                    + string.Join(", ", summary.UserOrgAssignments.Select(p => p.Key + "=" + p.Value)));
                Console.WriteLine("Copilot audit bands (latest 28 audit days, real scorer): " + string.Join(", ", summary.AdoptionBands.Select(p => p.Key + "=" + p.Value)));
                if (summary.CreditHistoryDays > 0)
                    Console.WriteLine($"Copilot credit balances (preview): {summary.CreditHistoryDays} days of daily sweeps ending {options.AsOf.AddDays(-1):yyyy-MM-dd}; "
                        + "month-to-date balances with an unverified accounting period, not a billed ledger.");
                Console.WriteLine("Fingerprint: " + summary.Fingerprint);
                if (options.Preview) Console.WriteLine("Preview only: no database or weekly profiles were written.");
                if (portalConnectionString != null)
                {
                    // Deliberately the real clock, not the demo's as-of: this reports what a portal opened
                    // now would be able to measure, which is different when a historical --as-of was used.
                    DemoPortalReadiness.PrintMeasuredCoverage(portalConnectionString, DateTime.UtcNow, Console.WriteLine);
                    DemoPortalReadiness.PrintPortalSetup(options.Database, Console.WriteLine, options.Areas,
                        options.TargetConnectionString, options.FullContent, options.ResponseSummaries);
                }
                if (summaryFile != null)
                {
                    using (var writer = new StreamWriter(summaryFile)) writer.Write(JsonConvert.SerializeObject(summary, Formatting.Indented));
                    summaryFile = null;
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Demo generation FAILED: " + ex.GetBaseException().Message);
                Console.Error.WriteLine(options == null
                    ? "Nothing was changed. Use demo --help for the options."
                    : existingConnectionString != null
                        ? "Append failed. Previously committed synthetic batches may remain. Existing rows are not reset or cleaned up automatically."
                        : options.Recreate
                            ? "The target may be left partly rebuilt. It keeps its synthetic demo marker, so running the same --recreate command again rebuilds it from scratch."
                            : "Targets are never reset automatically. Incomplete or changed targets are refused; an already completed target remains a read-only no-op. Use --recreate to rebuild a demo database this generator created.");
                if (summaryFile != null) Console.Error.WriteLine("No successful JSON summary was produced; the reserved output file may be empty or incomplete.");
                return ex is ArgumentException ? 2 : ex is OperationCanceledException ? 130 : 1;
            }
            finally { summaryFile?.Dispose(); }
        }

        internal static DemoSummary NewSummary(DemoOptions options) => new DemoSummary
        {
            Fingerprint = options.Fingerprint, Users = options.Users, Skus = options.Skus, Seed = options.Seed,
            AsOf = options.AsOf, FirstActivityDate = options.Start, LastReportDate = options.ReportEnd,
            Areas = DemoAreas.Format(options.Areas), FullContent = options.FullContent, ResponseSummaries = options.ResponseSummaries
        };
    }
}

using Microsoft.Data.SqlClient;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Tests.FakeDataGen.Demo
{
    internal sealed class DemoOptions
    {
        // Bump when generation rules change: completed targets must not silently reuse an older shape.
        // History: contoso-demo-v2 - Copilot report rows now cover the whole window (28-day warm-up).
        //          contoso-demo-v3 - selectable imported workloads and detailed activity, plus agent
        //                            costs: billed Copilot Studio credits (per agent and per user),
        //                            the Copilot Credits capacity snapshot and daily Azure agent spend.
        //          contoso-demo-v4 - default taxonomy and prompt-only classifications in interaction history.
        //          contoso-demo-v5 - Copilot credit balance history (preview collector tables): daily sweeps,
        //                            per-service balances that reset monthly, policies, tenant balance and
        //                            the archived publications, under the new copilot-credits area.
        //          contoso-demo-v6 - what each person uses Copilot for: prompt categories by department and
        //                            app, 1-3 key phrases per analysed prompt, prompt/response shapes, department
        //                            files and sites as accessed resources, and credit estimates on recognised
        //                            Copilot Studio custom-engine agent ids (DemoCopilotPersonas).
        //          contoso-demo-v7 - optional governed full conversation bodies, summaries and read coverage.
        //          contoso-demo-v8 - Sunday-dated D7 Copilot readings for Licence activity.
        public const string FormatVersion = "contoso-demo-v8";

        // Accepted ranges, shared with the interactive menu (DemoInteractive) so the two entry points
        // cannot drift apart and offer a value the other refuses.
        internal const int MinUsers = 1, MaxUsers = 1000000;
        internal const int MinSkus = 10, MaxSkus = 1000;
        internal const int MinDays = 31, MaxDays = 730;
        internal const int MinSeed = 0, MaxSeed = int.MaxValue;
        internal const int MinCopilotPercent = 1, MaxCopilotPercent = 99;
        internal const int MinBatchSize = 1, MaxBatchSize = 1000;
        internal const int MixBands = 5;
        internal const int MinYear = 2002, MaxYear = 2100;
        internal const string DateFormat = "yyyy-MM-dd";
        internal const string DatabaseNamePattern = @"\AContosoDemo_[A-Za-z0-9_]{1,70}\z";

        public int Users { get; private set; } = 1000;
        public int Skus { get; private set; } = 50;
        public int Days { get; private set; } = 180;
        public int Seed { get; private set; } = 42;
        public int CopilotPercent { get; private set; } = 60;
        public int BatchSize { get; private set; } = 250;
        public DateTime AsOf { get; private set; }
        public string Database { get; private set; }
        public string Output { get; private set; }
        public bool Preview { get; private set; }
        public bool Help { get; private set; }

        /// <summary>
        /// Drop the target and build it again from scratch (<c>--recreate</c>). Only ever applied to a
        /// database carrying this generator's marker, or to a completely empty one; see SqlDemoDatabase.
        /// </summary>
        public bool Recreate { get; private set; }

        /// <summary>
        /// An existing database on any SQL Server or Azure SQL (<c>--connection-string</c>), such as the
        /// Container Apps demo's. Null for the default LocalDB target. Its catalog is also
        /// <see cref="Database"/>, and is held to the same <c>ContosoDemo_</c> rule.
        /// </summary>
        public string TargetConnectionString { get; private set; }
        public bool CompileProfiles { get; private set; } = true;
        public bool FullContent { get; private set; }
        public bool ResponseSummaries { get; private set; }
        public bool HasConversationContent => FullContent || ResponseSummaries;
        public DemoArea Areas { get; private set; } = DemoArea.All;
        public bool Includes(DemoArea area) => (Areas & area) != 0;
        public bool HasAllDailyWorkloads => (Areas & DemoAreas.DailyWorkloads) == DemoAreas.DailyWorkloads;
        public int[] Mix { get; private set; } = new[] { 30, 35, 20, 8, 7 };
        public DateTime Start => AsOf.AddDays(-Days);
        public DateTime ReportEnd => AsOf.AddDays(-3);

        public static DemoOptions Parse(string[] args, DateTime utcToday, bool existingTarget = false)
        {
            var result = new DemoOptions { AsOf = DateTime.SpecifyKind(utcToday.Date, DateTimeKind.Utc) };
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < args.Length; i++)
            {
                var key = args[i];
                if (!seen.Add(key)) throw new ArgumentException("Duplicate option: " + key);
                if (key == "--help") { result.Help = true; continue; }
                if (key == "--preview") { result.Preview = true; continue; }
                if (key == "--no-profiles") { result.CompileProfiles = false; continue; }
                if (key == "--recreate") { result.Recreate = true; continue; }
                if (key == "--full-content") { result.FullContent = true; continue; }
                if (key == "--response-summaries") { result.ResponseSummaries = true; continue; }
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException("Missing value for " + key);
                var value = args[++i];
                switch (key)
                {
                    case "--database": result.Database = value; break;
                    case "--connection-string": result.TargetConnectionString = value; break;
                    case "--areas": result.Areas = DemoAreas.Parse(value); break;
                    case "--output": result.Output = value; break;
                    case "--users": result.Users = Integer(key, value, MinUsers, MaxUsers); break;
                    case "--skus": result.Skus = Integer(key, value, MinSkus, MaxSkus); break;
                    case "--days": result.Days = Integer(key, value, MinDays, MaxDays); break;
                    case "--seed": result.Seed = Integer(key, value, MinSeed, MaxSeed); break;
                    case "--copilot-percent": result.CopilotPercent = Integer(key, value, MinCopilotPercent, MaxCopilotPercent); break;
                    case "--batch-size": result.BatchSize = Integer(key, value, MinBatchSize, MaxBatchSize); break;
                    case "--as-of":
                        if (!DateTime.TryParseExact(value, DateFormat, CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out var date) || date.Year < MinYear || date.Year > MaxYear)
                            throw new ArgumentException("--as-of must be yyyy-MM-dd between 2002 and 2100.");
                        result.AsOf = DateTime.SpecifyKind(date, DateTimeKind.Utc);
                        break;
                    case "--mix":
                        result.Mix = value.Split(',').Select(v => Integer(key, v, 0, 100)).ToArray();
                        if (result.Mix.Length != MixBands || result.Mix.Sum() != 100)
                            throw new ArgumentException("--mix needs five percentages totalling 100: high,moderate,low,zero,inactive.");
                        break;
                    default: throw new ArgumentException("Unknown demo option: " + key + ". Use demo --help.");
                }
            }
            if (result.Recreate && result.Preview)
                throw new ArgumentException("--recreate resets a SQL target, so it cannot be combined with --preview.");
            if (result.Recreate && existingTarget)
                throw new ArgumentException("--recreate cannot be used with append, which never modifies existing rows.");
            if (result.TargetConnectionString != null)
            {
                if (existingTarget)
                    throw new ArgumentException("append takes its connection string as its first argument; do not also pass --connection-string.");
                if (result.Database != null)
                    throw new ArgumentException("--connection-string already names its database; do not also pass --database.");
                if (!result.Recreate)
                    throw new ArgumentException("A --connection-string target is always rebuilt from scratch: add --recreate.");
                result.Database = ConnectionStringCatalog(result.TargetConnectionString);
            }
            if (!result.Help && !result.Preview && !existingTarget && string.IsNullOrWhiteSpace(result.Database))
                throw new ArgumentException("Use --database ContosoDemo_<name> for a NEW local demo database, or --preview for no SQL.");
            if (existingTarget && result.Database != null)
                throw new ArgumentException("An existing target cannot also specify --database. Use demo for a new LocalDB target.");
            if (result.Database != null && !IsValidDatabaseName(result.Database))
                throw new ArgumentException("--database must start with ContosoDemo_ and contain only ASCII letters, digits and underscores.");
            if (result.Includes(DemoArea.Web) && (long)result.Users * result.Days * 3 > int.MaxValue)
                throw new ArgumentException("Web activity requires 3 * users * days to fit SQL integer hit IDs. Reduce --users or --days.");
            if (result.HasConversationContent && !result.Includes(DemoArea.CopilotHistory))
                throw new ArgumentException("--full-content and --response-summaries require the copilot-history area.");
            return result;
        }

        /// <summary>
        /// The only accepted shape for a demo target name. Deliberately a fixed prefix plus ASCII
        /// identifier characters: the name is concatenated into <c>CREATE DATABASE</c>, so nothing that
        /// could carry quoting, path or statement separators may reach SQL.
        /// </summary>
        internal static bool IsValidDatabaseName(string name) =>
            name != null && Regex.IsMatch(name, DatabaseNamePattern);

        /// <summary>
        /// The database a <c>--connection-string</c> target names, held to the same rule as
        /// <c>--database</c>. The connection string itself is never echoed: it may carry a password.
        /// </summary>
        internal static string ConnectionStringCatalog(string connectionString)
        {
            SqlConnectionStringBuilder builder;
            try
            {
                builder = new SqlConnectionStringBuilder(connectionString);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is FormatException || ex is KeyNotFoundException)
            {
                throw new ArgumentException("--connection-string is not a valid SQL Server connection string.");
            }
            if (!string.IsNullOrEmpty(builder.AttachDBFilename))
                throw new ArgumentException("--connection-string must name an existing database; attaching database files is not supported.");
            if (!IsValidDatabaseName(builder.InitialCatalog))
                throw new ArgumentException("--connection-string must name its database (Database / Initial Catalog), and that name must start with ContosoDemo_ and contain only ASCII letters, digits and underscores.");
            return builder.InitialCatalog;
        }

        private static int Integer(string key, string value, int min, int max)
        {
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < min || parsed > max)
                throw new ArgumentException($"{key} must be an integer from {min} to {max}.");
            return parsed;
        }

        public string Fingerprint
        {
            get
            {
                // Destination, progress and SQL batch size do not change the generated data.
                var shape = FormattableString.Invariant(
                    $"{FormatVersion}|{Users}|{Skus}|{Days}|{Seed}|{AsOf:yyyy-MM-dd}|{CopilotPercent}|{string.Join(",", Mix)}|{CompileProfiles}|{DemoAreas.Format(Areas)}|{FullContent}|{ResponseSummaries}");
                using (var hash = SHA256.Create())
                    return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(shape))).Replace("-", "").ToLowerInvariant();
            }
        }

        public const string HelpText = @"Generate a rounded, entirely synthetic Contoso demo:
  Tests.FakeDataGen.exe demo --database ContosoDemo_Example
  Tests.FakeDataGen.exe demo --preview --users 300000 --skus 50 --days 31
  Tests.FakeDataGen.exe demo --database ContosoDemo_Repeatable --as-of 2026-09-01 --seed 42
  Tests.FakeDataGen.exe demo --database ContosoDemo_Teams --areas teams
  Tests.FakeDataGen.exe demo --database ContosoDemo_Nightly --recreate
  Tests.FakeDataGen.exe demo --connection-string ""<ContosoDemo_ database connection string>"" --recreate
  Tests.FakeDataGen.exe append ""<test-database-connection-string>"" --areas powerapps,powerbi --confirm-existing

Or run Tests.FakeDataGen.exe with no arguments and pick the demo option from the menu: it
asks for the same values, prints the equivalent command line, and runs this same generator.

  --database NAME          NEW database on (localdb)\MSSQLLocalDB only. Required unless preview
                           or --connection-string.
  --connection-string CS   An EXISTING database on any SQL Server or Azure SQL instead of LocalDB,
                           e.g. the Container Apps demo. Its database must be named ContosoDemo_*,
                           and it requires --recreate: it is rebuilt from scratch on every run.
  --recreate               Drop the target and build it again from scratch. Only a database this
                           generator created (it carries the demo marker) or a completely empty one
                           is ever reset; anything else is refused unchanged. A LocalDB target is
                           dropped and re-created. A --connection-string target is emptied in place
                           (every table, view, procedure, function, type and schema), so an Azure SQL
                           database keeps its SKU, firewall and Entra users.
  --preview                Stream the same rows to counters; no SQL, config or external services.
  --areas LIST             all (default), or comma-separated area keys:
                           directory,copilot,copilot-history,teams,outlook,sent-email,
                           sharepoint,web,onedrive,engage,office,powerapps,powerautomate,
                           powerbi,copilot-studio,dlp,copilot-credits. Shared users/licences
                           are prerequisites. dlp includes the Copilot audit interactions its
                           policy matches need. copilot-history defaults to prompt/response METADATA;
                           copilot-credits is the preview credit BALANCE history.
  --users N                1..1000000 (default 1000).
  --skus N                 10..1000 (default 50); current assignments, not purchased capacity.
  --days N                 31..730 preceding calendar days (default 180).
  --as-of yyyy-MM-dd        Exclusive UTC end date (default today's UTC date).
                           Workload snapshots stop three days before this date.
                           D28 snapshots cover every reported date: 28 hidden days before
                           the window warm the rolling counters. They are rolling
                           snapshots, NOT additive daily prompt counts. Sunday-dated D7
                           readings count activity from Monday to Sunday.
  --seed N                 0..2147483647 (default 42). Specify as-of too for reproducibility.
  --mix H,M,L,Z,I           High/moderate/low/never-active/inactive percentages, sum 100.
                           Default 30,35,20,8,7. Small populations may not contain every band.
  --copilot-percent N      Current Copilot seats, 1..99 percent (default 60).
  --batch-size N           Bounded SQL batches, 1..1000 (default 250; also capped at 2000 parameters).
  --no-profiles            Skip the existing weekly Power BI profiling procedures.
  --full-content           Include synthetic full prompts and responses in the governed content store.
  --response-summaries     Include synthetic response summaries (independent of full content).
                           Both default off and require copilot-history. No model/API is called.
                           Historical content seeding requires dbo; no permissions are granted.
                           New demos seed a synthetic 3650-day retention policy and read coverage.
                           Appends preserve the existing policy, which must already be recorded.
  --output PATH            Write a JSON summary to a NEW file; never overwrite a file.
  --help                   Show this help without connecting.

Includes demographics, overlapping/rare SKUs, explicit zero daily workload rows, weekday
office-hour activity with time zones/leave, Copilot adoption personas/agents/Cowork,
licensed-only daily D28 and Sunday D7 snapshots, paired interactions (metadata only unless opted in), SharePoint/web facts,
Teams call/channel detail, sent email, Power Platform audit events, billed Copilot Studio
credits per agent and per user with a capacity snapshot, daily Azure agent spend,
complete-week Power BI activity/device profiles, and up to 92 days of preview Copilot credit
balance sweeps (month-to-date balances per service, policies, tenant pool, partial, throttled
and missing sweeps). Credit balances are point-in-time readings with an unverified accounting
period, exactly as the live collector stores them; they are not a billed daily ledger.
Power BI report views are separate from these profiles.
No real message, prompt or response text. All text/sentiment is synthetic.
No schema/config changes; existing schema is applied through DatabaseUpgrader on the NEW DB.
Exact completed reruns are read-only no-ops. Unmarked, changed or incomplete targets fail;
choose a new name after a failure, or rebuild a demo database with --recreate. There is no
production-connection option: every target, --connection-string included, must be a ContosoDemo_
database, and --recreate never touches one this generator did not create.
The separate append command requires --confirm-existing and an existing, current-schema
TEST database. It adds a fresh synthetic population without modifying existing users.
It never creates/upgrades the target, compiles global profiles or invents tenant-wide
Copilot totals, Copilot Studio credits, capacity, Azure agent spend or credit balance history.
Completed batches remain after failure; there is no automatic cleanup.
Large populations/histories can exceed LocalDB's storage limit: preview the row counts first.
Agent costs follow the generated agent traffic, so a population that never uses an agent gets
no Copilot Studio credits; Azure's fixed meters are still billed because the resources exist.
Not generated: tenant capacity/licence history, installation/health success logs or
live cognitive enrichment. Demo activity is representative, not an importer load test.
Full guide: https://github.com/pnp/Microsoft365-Analytics-Insights/wiki/Copilot-Adoption-Design-Notes#8-demo-and-test-data";
    }
}

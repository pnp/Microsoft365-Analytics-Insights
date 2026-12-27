using Common.Entities.CopilotAdoption;
using Common.Entities.PromptCategories;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Tests.FakeDataGen.Seeding;
using Tests.FakeDataGen.Copilot;

namespace Tests.FakeDataGen.Demo
{
    internal sealed class DemoSummary
    {
        public string FormatVersion { get; set; } = DemoOptions.FormatVersion;
        public string Fingerprint { get; set; }
        public string Status { get; set; }
        public string Areas { get; set; }
        public int Users { get; set; }
        public int Skus { get; set; }
        public int Seed { get; set; }
        public DateTime AsOf { get; set; }
        public DateTime FirstActivityDate { get; set; }
        public DateTime LastReportDate { get; set; }
        public long ElapsedMilliseconds { get; set; }
        public long PeakWorkingSetBytes { get; set; }
        public long TotalRows => Rows.Values.Sum();
        public Dictionary<string, long> Rows { get; } = new Dictionary<string, long>(StringComparer.Ordinal);
        public Dictionary<string, int> Cohorts { get; } = new Dictionary<string, int>(StringComparer.Ordinal);
        public Dictionary<string, int> AdoptionBands { get; } = new Dictionary<string, int>(StringComparer.Ordinal);

        /// <summary>
        /// Users per email domain. Reported so whoever generates a demo database can see at a glance
        /// that the tenant is multi-domain - which is what makes the Copilot Adoption email-domain
        /// table and filter appear, since both correctly hide themselves below two domains.
        /// </summary>
        public Dictionary<string, int> EmailDomains { get; } = new Dictionary<string, int>(StringComparer.Ordinal);
        public Dictionary<string, int> UserOrgAssignments { get; } = new Dictionary<string, int>(StringComparer.Ordinal);
        public Dictionary<string, int> CurrentSkuMembers { get; } = new Dictionary<string, int>(StringComparer.Ordinal);
        public int UserOrgTypes { get; set; }
        public int UserOrgValues { get; set; }
        public int CompletedProfileWeeks { get; set; }
        public bool FullContent { get; set; }
        public bool ResponseSummaries { get; set; }

        /// <summary>Days of preview Copilot credit balance sweeps generated; 0 when that area was not selected.</summary>
        public int CreditHistoryDays { get; set; }
    }

    internal sealed class CountingDemoSink : IDemoSink
    {
        private readonly IDemoSink _inner;
        private readonly DemoSummary _summary;
        public CountingDemoSink(DemoSummary summary, IDemoSink inner = null) { _summary = summary; _inner = inner; }
        public void Write(DemoTable table, params object[] values)
        {
            table.ValidateValues(values);
            _inner?.Write(table, values);
            _summary.Rows.TryGetValue(table.Name, out long count);
            _summary.Rows[table.Name] = count + 1;
        }
        public void Flush() => _inner?.Flush();
        public void Dispose() => _inner?.Dispose();
    }

    internal sealed class DemoGenerator
    {
        private readonly DemoOptions _options;
        private readonly DemoPopulation _population;
        private readonly DemoCalendar _calendar;
        private readonly Dictionary<DemoTable, Dictionary<string, int>> _lookups = new Dictionary<DemoTable, Dictionary<string, int>>();
        private readonly int[,] _dailyActive;
        private readonly int[,] _rollingActive;
        private readonly long[] _dailyPrompts, _rollingPrompts;
        private readonly CancellationToken _cancellation;
        private IDemoSink _sink;
        private DemoSummary _summary;
        private DemoCollaborationGenerator _collaboration;
        private DemoWebActivityGenerator _web;
        private DemoPowerPlatformGenerator _powerPlatform;
        private DemoAgentCosts _agentCosts;
        private DemoCopilotCredits _credits;
        private readonly PromptCategoryConfiguration _taxonomy = PromptCategoryConfiguration.Defaults();
        private readonly DemoCopilotPersonas _personas;
        private readonly int[] _keywordBuffer = new int[DemoCopilotPersonas.MaxKeywordsPerPrompt];
        private long _interactionId;
        private DateTime? _newestHistory;

        public DemoGenerator(DemoOptions options, CancellationToken cancellation = default(CancellationToken))
        {
            _options = options;
            _population = new DemoPopulation(options);
            _calendar = new DemoCalendar(options);
            _cancellation = cancellation;
            _taxonomy.ValidateAndVersion();
            _personas = new DemoCopilotPersonas(options.Seed, _taxonomy);
            _dailyActive = new int[options.Days, DemoTimeline.ReportApps.Length];
            _rollingActive = new int[options.Days, DemoTimeline.ReportApps.Length];
            _dailyPrompts = new long[options.Days];
            _rollingPrompts = new long[options.Days];
        }

        public DemoSummary Generate(IDemoSink destination, DemoSummary summary, Action<string> progress)
        {
            _summary = summary;
            _sink = destination;
            _web = new DemoWebActivityGenerator(_options, _calendar, destination);
            _agentCosts = new DemoAgentCosts(_options, destination);
            progress?.Invoke("Writing synthetic dimensions, users and current licence assignments...");
            WriteDimensions();
            var userOrganisations = new DemoUserOrganisations(_options.Seed);
            userOrganisations.WriteDefinitions(_sink, _options.AsOf);
            summary.UserOrgTypes = DemoUserOrganisations.Types.Length;
            summary.UserOrgValues = userOrganisations.ValueCount;
            _sink.Flush();
            var managers = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int id = 1; id <= _options.Users; id++)
            {
                _cancellation.ThrowIfCancellationRequested();
                var user = _population.User(id);
                var p = user.Profile;
                string managerKey = p.Department + "|" + p.Company;
                int? manager = managers.TryGetValue(managerKey, out int leader) ? (int?)leader : null;
                if (!manager.HasValue) managers.Add(managerKey, id);
                _sink.Write(DemoTables.Users, id, user.Upn, user.Upn, DemoPopulation.AzureAdObjectId(_options.Seed, id),
                    p.AccountEnabled, _options.AsOf, p.PostalCode, Lookup(DemoTables.Departments, p.Department),
                    Lookup(DemoTables.Companies, p.Company), Lookup(DemoTables.Jobs, p.JobTitle),
                    Lookup(DemoTables.States, p.StateOrProvince), Lookup(DemoTables.Countries, p.Country),
                    Lookup(DemoTables.Offices, p.OfficeLocation), Lookup(DemoTables.UsageLocations, p.UsageLocation), manager);
                foreach (var sku in _population.Skus)
                    if (sku.Includes(id, _options.Users)) _sink.Write(DemoTables.Assignments, id, sku.Id);
                userOrganisations.WriteAssignments(_sink, user, _options.AsOf, summary.UserOrgAssignments);
                Increment(summary.Cohorts, user.Cohort.ToString());
                Increment(summary.EmailDomains, user.Domain);
            }
            foreach (var sku in _population.Skus) summary.CurrentSkuMembers.Add(sku.PartNumber, sku.Members);
            _sink.Flush();
            _collaboration = new DemoCollaborationGenerator(_options, _population, _calendar, _sink);
            _collaboration.WriteDimensions();
            _powerPlatform = new DemoPowerPlatformGenerator(_options, _calendar, _sink);
            _powerPlatform.WriteDimensions();
            if (_options.Includes(DemoArea.CopilotCredits))
            {
                _credits = new DemoCopilotCredits(_options, _sink);
                _credits.WriteRuns();
            }
            _sink.Flush();

            int progressEvery = Math.Max(1, _options.Users / 20);
            for (int id = 1; id <= _options.Users && _options.Areas != DemoArea.Directory; id++)
            {
                _cancellation.ThrowIfCancellationRequested();
                var user = _population.User(id);
                var timeline = new DemoTimeline(_options, user);
                WriteTimeline(user, timeline);
                _credits?.WriteUser(user, timeline);
                if (id % progressEvery == 0 || id == _options.Users)
                    progress?.Invoke($"Activity: {id:N0}/{_options.Users:N0} users; {summary.TotalRows:N0} source rows.");
            }
            _collaboration.WriteSummaries();
            if (_options.Includes(DemoArea.Copilot)) WriteCopilotCounts();
            if (_options.Includes(DemoArea.CopilotStudio))
            {
                progress?.Invoke("Writing billed Copilot Studio credits, capacity and Azure agent spend...");
                _agentCosts.Write();
            }
            if (_credits != null)
            {
                progress?.Invoke($"Writing {_credits.HistoryDays} days of preview Copilot credit balances: unlinked accounts and policy context...");
                _credits.WriteUnresolved();
                _credits.WriteContext();
                summary.CreditHistoryDays = _credits.HistoryDays;
            }
            if (_options.HasConversationContent)
                SyntheticConversationContent.WritePolicy(_sink, _options.FullContent, _options.ResponseSummaries,
                    _options.Start, _options.AsOf);
            _sink.Flush();
            return summary;
        }

        private int Lookup(DemoTable table, string name) => _lookups[table][name];
        private void Dimension(DemoTable table, IEnumerable<string> names)
        {
            var values = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var name in names)
                if (!values.ContainsKey(name))
                {
                    int id = values.Count + 1;
                    values.Add(name, id);
                    _sink.Write(table, id, name);
                }
            _lookups.Add(table, values);
        }

        private void WriteDimensions()
        {
            Dimension(DemoTables.Departments, SeedDataCatalogue.Departments);
            Dimension(DemoTables.Jobs, SeedDataCatalogue.JobTitles);
            Dimension(DemoTables.Companies, SeedDataCatalogue.Companies);
            Dimension(DemoTables.States, SeedDataCatalogue.StatesOrProvinces);
            Dimension(DemoTables.Countries, SeedDataCatalogue.Countries);
            Dimension(DemoTables.Offices, SeedDataCatalogue.OfficeLocations);
            Dimension(DemoTables.UsageLocations, SeedDataCatalogue.UsageLocations);
            foreach (var sku in _population.Skus) _sink.Write(DemoTables.Licences, sku.Id, sku.Name, sku.PartNumber);
            _sink.Write(DemoTables.Operations, 1, "CopilotInteraction");
            _sink.Write(DemoTables.Operations, 2, "FileAccessed");
            _sink.Write(DemoTables.Operations, 3, "FileModified");
            _sink.Write(DemoTables.Agents, 1, "Contoso Knowledge Assistant", DemoCopilotPersonas.AgentIds[1], true);
            _sink.Write(DemoTables.Agents, 2, "Contoso Sales Coach", DemoCopilotPersonas.AgentIds[2], true);
            _sink.Write(DemoTables.Agents, 3, "Contoso Expenses Bot", DemoCopilotPersonas.AgentIds[3], true);
            _sink.Write(DemoTables.Agents, 4, "Contoso Onboarding Guide", DemoCopilotPersonas.AgentIds[4], true);
            _sink.Write(DemoTables.Agents, 5, "Microsoft 365 Copilot Cowork", DemoCopilotPersonas.AgentIds[DemoCopilotPersonas.CoworkAgent], false);
            // Page URLs and their titles are written together by the web generator: each page has
            // exactly one title, so a separate title dimension would immediately drift from the pages
            // it is supposed to name.
            _web.WriteSharedDimensions();
            _sink.Write(DemoTables.Extensions, 1, "aspx");
            for (int page = 1; page <= 3; page++)
                _sink.Write(DemoTables.FileNames, page, $"Contoso-demo-page-{page}.aspx");
            _sink.Write(DemoTables.ItemTypes, 1, "File");
            _web.WriteClientDimensions();
            if (_options.Includes(DemoArea.Web)) _web.WriteSearchAndClickDimensions();
            // Accessed resources: ids 1-5 keep their earlier meaning (DLP events point at them), then each
            // department's own files, mail and channel posts, a few Greek file names and public web pages.
            DemoCopilotPersonas.WriteResourceDimensions(_sink);
            _sink.Write(DemoTables.InteractionTypes, 1, "userPrompt");
            _sink.Write(DemoTables.InteractionTypes, 2, "aiResponse");
            for (int i = 0; i < DemoTimeline.Hosts.Length; i++)
                _sink.Write(DemoTables.InteractionApps, i + 1, "IPM.SkypeTeams.Message.Copilot." + DemoTimeline.Hosts[i]);
            _sink.Write(DemoTables.ConversationTypes, 1, "bizchat");
            _sink.Write(DemoTables.ConversationTypes, 2, "appchat");
            if (_options.Includes(DemoArea.CopilotHistory))
                _sink.Write(DemoTables.PromptTaxonomies, _taxonomy.Version, JsonConvert.SerializeObject(_taxonomy.Categories));
            if (_options.Includes(DemoArea.Copilot | DemoArea.Dlp))
            {
                _sink.Write(DemoTables.CopilotModels, 1, "Contoso demo language model", "Synthetic provider", "1.0");
                _sink.Write(DemoTables.CopilotModels, 2, "Contoso demo reasoning model", "Synthetic provider", "2.0");
                _sink.Write(DemoTables.CopilotPlugins, 1, DemoRandom.Id(_options.Seed, 2100, 1).ToString(),
                    "Contoso knowledge retrieval", "1.0");
                _sink.Write(DemoTables.CopilotPlugins, 2, DemoRandom.Id(_options.Seed, 2100, 2).ToString(),
                    "Contoso calendar assistant", "1.0");
                for (int department = 0; department < SeedDataCatalogue.Departments.Length; department++)
                    _sink.Write(DemoTables.CopilotMeetings, department + 1, _options.Start,
                        DemoRandom.Id(_options.Seed, 2101, department + 1).ToString(),
                        "Contoso " + SeedDataCatalogue.Departments[department] + " weekly sync");
            }
            if (_options.Includes(DemoArea.Dlp)) WriteDlpDimensions();
        }

        /// <summary>
        /// Synthetic Microsoft Purview DLP policies for the "DLP impact on Copilot" report.
        /// </summary>
        /// <remarks>
        /// The fourth policy is deliberately left in "Audit only" mode. The report's central distinction
        /// is between a policy that actually denied content and one that merely matched, so a demo
        /// database that only contained blocking policies would never exercise - or demonstrate - it.
        /// </remarks>
        private static readonly string[,] DlpPolicySeed =
        {
            // policy name, rule name, severity, rule mode, action
            { "Contoso - Copilot: Confidential content", "Confidential label", "High", "Enforce", "BlockAccess" },
            { "Contoso - Copilot: Payment card data", "Credit card number", "High", "Enforce", "BlockAccess" },
            { "Contoso - Copilot: HR records", "Employee record", "Medium", "Enforce", "BlockAccess" },
            { "Contoso - Copilot: Draft policy (simulation)", "Project codename", "Low", "Audit only", "NotifyUser" },
        };

        /// <summary>Number of seeded DLP policies; also the id range used by <see cref="WriteDlpEvent"/>.</summary>
        private static int DlpPolicyCount => DlpPolicySeed.GetLength(0);

        /// <summary>True when the seeded policy at this index denies content (Enforce + BlockAccess).</summary>
        private static bool DlpBlocks(int index) =>
            DlpPolicySeed[index, 3] == "Enforce" && DlpPolicySeed[index, 4] == "BlockAccess";

        private void WriteDlpDimensions()
        {
            _sink.Write(DemoTables.SensitivityLabels, 1, "00000000-0000-0000-0000-00000000c001");
            _sink.Write(DemoTables.SensitivityLabels, 2, "00000000-0000-0000-0000-00000000c002");
            _sink.Write(DemoTables.DlpActions, 1, "BlockAccess");
            _sink.Write(DemoTables.DlpActions, 2, "NotifyUser");

            for (int i = 0; i < DlpPolicyCount; i++)
            {
                _sink.Write(DemoTables.DlpPolicies, i + 1, $"00000000-0000-0000-0000-0000000000{(0xd0 + i):x2}", DlpPolicySeed[i, 0]);
                _sink.Write(DemoTables.DlpRules, i + 1, $"00000000-0000-0000-0000-0000000000{(0xe0 + i):x2}",
                    DlpPolicySeed[i, 1], i + 1, DlpPolicySeed[i, 2], DlpPolicySeed[i, 3]);
            }
        }

        private void WriteTimeline(DemoUser user, DemoTimeline timeline)
        {
            _newestHistory = null;
            var lastWorkload = new DateTime?[5];
            DateTime? lastOffice = null, lastTeamsDevice = null;
            var lastApps = new DateTime?[9];
            var appDays = new int[28, 9];
            var appWindow = new int[9];
            var turnWindow = new int[28];
            var chatWindow = new int[28];
            bool writeCopilotUsage = user.CopilotLicensed && _options.Includes(DemoArea.Copilot);
            int windowTurns = 0, windowChat = 0;
            int interactions = 0, prior = 0, active = 0;
            DateTime? first = null, last = null;
            var hosts = new HashSet<int>();
            // Agent turns for one day, indexed by demo agent id. Reused across days rather than allocated
            // per day: at the 200k-user design target that is the difference between one allocation per user
            // and one per user-day.
            var agentTurns = new int[DemoTimeline.MaxAgentId + 1];
            // Starts before the window so the rolling 28-day Copilot counters below are already full on the
            // window's first day. Warm-up days maintain the counters and last-activity dates but write no
            // rows and do not feed adoption scoring, so the reported window is unchanged by their presence.
            for (int d = -DemoTimeline.WarmupDays; d < _options.Days; d++)
            {
                if (d % 28 == 0) _cancellation.ThrowIfCancellationRequested();
                var date = _options.Start.AddDays(d);
                var day = timeline.Day(d);
                bool reported = d >= 0;
                int bucket = ((d % 28) + 28) % 28;
                for (int app = 0; app < 9; app++)
                {
                    appWindow[app] -= appDays[bucket, app];
                    appDays[bucket, app] = 0;
                }
                windowTurns -= turnWindow[bucket];
                windowChat -= chatWindow[bucket];
                turnWindow[bucket] = day.CopilotTurns;
                chatWindow[bucket] = 0;
                if (day.CopilotTurns > 0)
                {
                    appDays[bucket, 0] = 1;
                    lastApps[0] = date;
                    if (reported)
                    {
                        if (!first.HasValue) first = date;
                        last = date;
                        if (d >= _options.Days - 28) { active++; interactions += day.CopilotTurns; }
                        else prior += day.CopilotTurns;
                        Array.Clear(agentTurns, 0, agentTurns.Length);
                    }
                    for (int slot = 0; slot < day.CopilotTurns; slot++)
                    {
                        int host = timeline.HostIndex(d, slot);
                        int app = host == 7 ? 8 : host + 1;
                        appDays[bucket, app] = 1;
                        lastApps[app] = date;
                        if (host == 0) chatWindow[bucket]++;
                        int agent = timeline.Agent(d, slot);
                        if (agent > 0)
                        {
                            appDays[bucket, 8] = 1;
                            lastApps[8] = date;
                            if (reported) agentTurns[agent]++;
                        }
                        if (reported && d >= _options.Days - 28) hosts.Add(host);
                    }
                    if (reported)
                    {
                        if (_options.Includes(DemoArea.Copilot | DemoArea.CopilotHistory | DemoArea.Dlp))
                            WriteCopilotEvents(user, timeline, d);
                        if (_options.Includes(DemoArea.CopilotStudio))
                            _agentCosts.AddUserAgentDay(user, d, agentTurns);
                    }
                }
                windowTurns += turnWindow[bucket];
                windowChat += chatWindow[bucket];
                for (int app = 0; app < 9; app++)
                {
                    appWindow[app] += appDays[bucket, app];
                    if (reported && user.CopilotLicensed)
                    {
                        _dailyActive[d, app] += appDays[bucket, app];
                        if (appWindow[app] > 0) _rollingActive[d, app]++;
                    }
                }
                if (reported && user.CopilotLicensed)
                {
                    _dailyPrompts[d] += day.CopilotTurns;
                    _rollingPrompts[d] += windowTurns;
                }
                if (!reported) continue;
                if (day.SharePointFiles > 0 && _options.Includes(DemoArea.SharePoint | DemoArea.Web))
                    WriteWebEvents(user, d, day);
                _collaboration.WriteDay(user, d, day);
                _powerPlatform.WriteDay(user, d, day);
                if (date > _options.ReportEnd) continue;
                int appMask = 0;
                for (int app = 1; app <= 7; app++) if (appDays[bucket, app] > 0) appMask |= 1 << app;
                WriteWorkloadRows(user, d, day, lastWorkload, appMask, ref lastOffice, ref lastTeamsDevice);
                if (writeCopilotUsage)
                {
                    WriteCopilotUsage(user.Id, date, lastApps, 28, windowTurns, windowChat, appWindow[0]);
                    // Like the importer, keep D7 only on a Sunday refresh. Use warm-up days if
                    // the first reporting week starts before the visible window.
                    if (date.DayOfWeek == DayOfWeek.Sunday)
                    {
                        const int weekDays = 7;
                        int weeklyTurns = 0, weeklyChat = 0, weeklyActive = 0;
                        for (int lag = 0; lag < weekDays; lag++)
                        {
                            int dayBucket = (bucket + turnWindow.Length - lag) % turnWindow.Length;
                            weeklyTurns += turnWindow[dayBucket];
                            weeklyChat += chatWindow[dayBucket];
                            if (turnWindow[dayBucket] > 0) weeklyActive++;
                        }
                        WriteCopilotUsage(user.Id, date, lastApps, weekDays, weeklyTurns, weeklyChat, weeklyActive);
                    }
                }
            }
            if (writeCopilotUsage)
            {
                var scored = CopilotAdoptionScoring.Score(new LicensedUserUsageRow
                {
                    UserId = user.Id, ActiveDays = active, Interactions = interactions, PriorInteractions = prior,
                    AppsUsed = hosts.Count, FirstInteractionUtc = first, LastInteractionUtc = last
                }, _options.AsOf.AddDays(-28), _options.AsOf, auditAvailable: true);
                Increment(_summary.AdoptionBands, scored.BandName);
            }
            if (user.CopilotLicensed && _options.HasConversationContent)
            {
                _sink.Write(DemoTables.InteractionWatermarks, user.Id, _newestHistory, _options.AsOf, 0, null, null);
                _sink.Write(DemoTables.ConversationUserReads, user.Id, _options.Start, _options.AsOf);
            }
        }

        private void WriteCopilotUsage(int userId, DateTime date, DateTime?[] lastApps, int periodDays,
            int turns, int chat, int activeDays)
        {
            _sink.Write(DemoTables.CopilotUsage, userId, date, lastApps[0], periodDays, turns, chat, 0,
                activeDays, lastApps[1], lastApps[2], lastApps[3], lastApps[4], lastApps[5], lastApps[6],
                lastApps[7], lastApps[1], lastApps[8], false);
        }

        private void WriteWorkloadRows(DemoUser user, int d, DemoDay day, DateTime?[] last, int copilotApps,
            ref DateTime? lastOffice, ref DateTime? lastTeamsDevice)
        {
            var date = _options.Start.AddDays(d);
            int[] totals = { day.Messages + day.Meetings, day.Sent + day.Read, day.SharePointFiles, day.OneDriveFiles, day.EngageRead };
            for (int i = 0; i < last.Length; i++) if (totals[i] > 0) last[i] = date;
            // As in Microsoft's report, channel messages are the posts plus the replies.
            int privateChats = day.Messages / 2, channel = day.Messages - privateChats, posts = channel / 3, replies = channel - posts;
            int organised = day.Meetings / 3, attended = day.Meetings - organised;
            if (_options.Includes(DemoArea.Teams)) _sink.Write(DemoTables.Teams, user.Id, date, last[0],
                privateChats, channel, posts, replies, day.Messages / 30,
                day.Messages / 40, day.Meetings, attended / 3, organised / 3, attended, organised,
                attended / 3, organised / 3, attended - 2 * (attended / 3), organised - 2 * (organised / 3),
                day.Meetings * 1500 + day.Messages / 40 * 480, day.Meetings * 900, day.Meetings * 300);
            if (_options.Includes(DemoArea.Outlook)) _sink.Write(DemoTables.Outlook, user.Id, date, last[1], day.Sent, day.Received, day.Read,
                day.Sent > 0 ? organised : 0, day.Sent > 0 ? day.Meetings : 0);
            if (_options.Includes(DemoArea.SharePoint)) _sink.Write(DemoTables.SharePoint, user.Id, date, last[2], day.SharePointFiles, day.SharePointFiles / 5,
                day.SharePointFiles / 6, day.SharePointFiles / 30);
            if (_options.Includes(DemoArea.OneDrive)) _sink.Write(DemoTables.OneDrive, user.Id, date, last[3], day.OneDriveFiles, day.OneDriveFiles / 3,
                day.OneDriveFiles / 8, day.OneDriveFiles / 30);
            if (_options.Includes(DemoArea.Engage)) _sink.Write(DemoTables.Engage, user.Id, date, last[4], day.EngageRead / 8, day.EngageRead, day.EngageRead / 4);

            bool teams = totals[0] > 0 || (copilotApps & (1 << 2)) != 0;
            bool engage = day.EngageRead > 0, mac = user.Id % 5 == 0, mobile = user.Id % 3 == 0;
            if (teams) lastTeamsDevice = date;
            if (_options.Includes(DemoArea.Teams)) _sink.Write(DemoTables.TeamsDevices, user.Id, date, lastTeamsDevice,
                teams, false, false, false, teams && mobile && mac, teams && mobile && !mac, teams && mac, teams && !mac);
            if (_options.Includes(DemoArea.Engage)) _sink.Write(DemoTables.EngageDevices, user.Id, date, last[4], engage, false,
                engage && mobile && !mac, false, engage && mobile && mac, false);
            bool files = day.SharePointFiles + day.OneDriveFiles > 0;
            bool[] apps =
            {
                day.Sent > 0 || (copilotApps & (1 << 4)) != 0,
                files || (copilotApps & (1 << 3)) != 0,
                (files && user.Id % 3 != 0) || (copilotApps & (1 << 5)) != 0,
                (files && user.Id % 4 == 0) || (copilotApps & (1 << 6)) != 0,
                (files && user.Id % 5 == 0) || (copilotApps & (1 << 7)) != 0,
                teams
            };
            bool anyApp = apps.Any(a => a);
            if (anyApp) lastOffice = date;
            var values = new List<object> { user.Id, date, lastOffice };
            values.AddRange(new object[] { anyApp && !mac, anyApp && mac, anyApp && mobile, anyApp });
            values.AddRange(apps.Cast<object>());
            foreach (bool device in new[] { !mac, mac, mobile, true })
                values.AddRange(apps.Select(a => (object)(a && device)));
            if (_options.Includes(DemoArea.Office)) _sink.Write(DemoTables.Platforms, values.ToArray());
        }

        private void WriteCopilotEvents(DemoUser user, DemoTimeline timeline, int dayIndex)
        {
            var day = timeline.Day(dayIndex);
            int sessionId = (user.Id - 1) * _options.Days + dayIndex + 1;
            string thread = "contoso-demo-" + DemoRandom.Id(_options.Seed, 3, user.Id, dayIndex).ToString("N");
            if (user.CopilotLicensed && _options.Includes(DemoArea.CopilotHistory))
                _sink.Write(DemoTables.InteractionSessions, sessionId, thread, user.Id);
            for (int slot = 0; slot < day.CopilotTurns; slot++)
            {
                var id = DemoRandom.Id(_options.Seed, 4, user.Id, dayIndex, slot);
                int host = timeline.HostIndex(dayIndex, slot), agent = timeline.Agent(dayIndex, slot);
                var time = _calendar.Timestamp(user.Zone, dayIndex, DemoRandom.Value(_options.Seed, user.Id, dayIndex, 50), slot);
                if (_options.Includes(DemoArea.Copilot | DemoArea.Dlp))
                {
                    var chat = _personas.Chat(user, dayIndex, slot, host, agent);
                    _sink.Write(DemoTables.Audit, id, user.Id, 1, time);
                    _sink.Write(DemoTables.Chats, id, DemoTimeline.Hosts[host], agent == 0 ? (object)null : agent,
                        thread, user.Profile.UsageLocation, DemoOptions.FormatVersion, user.Id, time,
                        chat.Estimate, chat.EstimateJson);
                    if (chat.FirstResource > 0) DemoCopilotPersonas.WriteResource(_sink, id, chat.FirstResource);
                    if (chat.SecondResource > 0) DemoCopilotPersonas.WriteResource(_sink, id, chat.SecondResource);
                    if (slot == 0 && user.Id % 3 != 0)
                        _sink.Write(DemoTables.CopilotEventModels, id, 1 + user.Id % 2);
                    if (slot == 0 && agent > 0 && user.Id % 2 == 0)
                        _sink.Write(DemoTables.CopilotEventPlugins, id, 1 + user.Id / 2 % 2);
                    if (slot == 0 && host == 0 && user.Id % 2 != 0)
                        _sink.Write(DemoTables.CopilotFileContexts, id, 1, 1,
                            DemoWebCatalogue.SiteUrlId(user.Department + 1, DemoPageKind.DeptHome), user.Department + 1);
                    if (slot == 0 && host == 1)
                        _sink.Write(DemoTables.CopilotMeetingContexts, id, user.Department + 1);
                    if (_options.Includes(DemoArea.Dlp))
                        WriteDlpEvent(user, dayIndex, slot, id, agent, time);
                }
                // Graph interaction history requires a Copilot licence. Free Chat demand is
                // visible in the audit source, but must not be invented in that Graph feed.
                if (!user.CopilotLicensed || !_options.Includes(DemoArea.CopilotHistory)) continue;
                int latency = 800 + (int)(DemoRandom.Value(_options.Seed, user.Id, dayIndex, 71 + slot) % 15000);
                string request = id.ToString("N");
                object language = user.Id % 3 == 0 ? null : (object)1;
                object sentiment = language == null ? null : (object)((1 + (user.Id + slot) % 9) / 10.0);
                int categoryIndex = _personas.CategoryIndex(user, dayIndex, slot, host, agent);
                var category = _personas.Category(categoryIndex);
                var prompt = _personas.Prompt(user, dayIndex, slot, host, agent, categoryIndex);
                var response = _personas.Response(user, dayIndex, slot, agent, categoryIndex);
                long promptId = checked(++_interactionId);
                int ordinal = (int)(promptId / 2 % int.MaxValue);
                var promptContent = _options.HasConversationContent
                    ? SyntheticConversationMessage.Create(category.Id, sessionId, ordinal, false, prompt.Words, prompt.Attachments) : null;
                var responseContent = _options.HasConversationContent
                    ? SyntheticConversationMessage.Create(category.Id, sessionId, ordinal, true, response.Words, response.Attachments) : null;
                _sink.Write(DemoTables.Interactions, request + "-prompt", sessionId, user.Id, request, 1,
                    host + 1, host == 0 ? 1 : 2, time, promptContent?.BodyChars ?? prompt.Chars,
                    promptContent?.BodyWords ?? prompt.Words, promptContent?.AttachmentCount ?? prompt.Attachments, prompt.Links,
                    prompt.Mentions, prompt.Contexts, null, language, sentiment, promptId);
                promptContent?.Write(_sink, promptId, time, _options.AsOf, false, _options.FullContent, _options.ResponseSummaries);
                _sink.Write(DemoTables.PromptClassifications, promptId, category.Id, _taxonomy.Version, category.HumanMode);
                // Key phrases come from Azure AI Language, which only analyses user prompts, and only those it
                // analysed at all (a language was detected).
                if (language != null)
                {
                    int phrases = _personas.Keywords(user, dayIndex, slot, categoryIndex, _keywordBuffer);
                    for (int i = 0; i < phrases; i++) _sink.Write(DemoTables.InteractionKeywords, promptId, _keywordBuffer[i]);
                }
                long responseId = checked(++_interactionId);
                var responseAt = time.AddMilliseconds(latency);
                _sink.Write(DemoTables.Interactions, request + "-response", sessionId, user.Id, request, 2,
                    host + 1, host == 0 ? 1 : 2, responseAt, responseContent?.BodyChars ?? response.Chars,
                    responseContent?.BodyWords ?? response.Words, responseContent?.AttachmentCount ?? response.Attachments,
                    response.Links, response.Mentions, response.Contexts, latency, null, null, responseId);
                responseContent?.Write(_sink, responseId, responseAt, _options.AsOf, true, _options.FullContent, _options.ResponseSummaries);
                if (!_newestHistory.HasValue || responseAt > _newestHistory) _newestHistory = responseAt;
            }
        }

        /// <summary>
        /// Occasionally attaches a DLP policy match to a Copilot interaction, plus a matching tenant-wide
        /// rule match, so the "DLP impact on Copilot" report has data.
        /// </summary>
        /// <remarks>
        /// Kept to a small minority of interactions (roughly 1 in 12) because that is what a healthy
        /// tenant looks like - a page showing most Copilot use being blocked would misrepresent the
        /// product. Agent-handled interactions are weighted slightly higher so the "Agents" table has
        /// something to rank; the deterministic DemoRandom stream keeps a given seed reproducible.
        /// </remarks>
        private void WriteDlpEvent(DemoUser user, int dayIndex, int slot, Guid id, int agent, DateTime time)
        {
            uint draw = DemoRandom.Value(_options.Seed, user.Id, dayIndex, 90 + slot);

            // Agent traffic is the interesting case for this report, so it is affected a little more often.
            uint threshold = agent > 0 ? 10u : 16u;
            if (draw % threshold != 0) return;

            int policy = (int)(DemoRandom.Value(_options.Seed, user.Id, dayIndex, 110 + slot) % (uint)DlpPolicyCount);
            bool blocked = DlpBlocks(policy);
            int label = (int)(DemoRandom.Value(_options.Seed, user.Id, dayIndex, 130 + slot) % 2) + 1;

            _sink.Write(DemoTables.CopilotDlpEvents, id, policy + 1, policy + 1, blocked ? 1 : 2,
                1, 1, label, blocked);

            // The same underlying event also surfaces on the tenant-wide DLP feed for the workloads that
            // publish there. Reported separately on the page - it carries no agent identity.
            _sink.Write(DemoTables.DlpRuleMatches, id, policy + 1, policy + 1, blocked ? 1 : 2, blocked);
        }

        private void WriteWebEvents(DemoUser user, int day, DemoDay activity)
        {
            int site = user.Department + 1;
            var start = _calendar.Timestamp(user.Zone, day, DemoRandom.Value(_options.Seed, user.Id, day, 90));

            // The SharePoint management-audit view of the same working day. Deliberately NOT the same
            // rows as the page-hit stream: the audit log records file activity, the tracker records
            // page views, and pretending they are one event stream is how the two reports end up
            // disagreeing about the same day.
            if (_options.Includes(DemoArea.SharePoint))
            {
                for (int page = 0; page < Math.Min(3, activity.SharePointFiles); page++)
                {
                    int url = DemoWebCatalogue.SiteUrlId(site, DemoWebCatalogue.SiteKinds[page]);
                    var stamp = start.AddSeconds(page * 12);
                    var eventId = DemoRandom.Id(_options.Seed, 6, user.Id, day, page);
                    _sink.Write(DemoTables.Audit, eventId, user.Id, page == 2 ? 3 : 2, stamp);
                    _sink.Write(DemoTables.SharePointAudit, eventId, url, 1, page + 1, site, 1);
                }
            }

            if (_options.Includes(DemoArea.Web)) _web.WriteDay(user, day, activity.SharePointFiles);
        }

        private void WriteCopilotCounts()
        {
            int licensed = _population.Skus[1].Members;
            for (int d = 0; d < _options.Days && _options.Start.AddDays(d) <= _options.ReportEnd; d++)
            {
                var date = _options.Start.AddDays(d);
                for (int app = 0; app < DemoTimeline.ReportApps.Length; app++)
                {
                    _sink.Write(DemoTables.CopilotCounts, _options.ReportEnd, date, "Trend", null,
                        DemoTimeline.ReportApps[app], licensed, _dailyActive[d, app], app == 0 ? (object)_dailyPrompts[d] : null, null);
                    _sink.Write(DemoTables.CopilotCounts, date, date, "Summary", 28,
                        DemoTimeline.ReportApps[app], licensed, _rollingActive[d, app],
                        app == 0 ? (object)_rollingPrompts[d] : null,
                        app == 0 && _rollingActive[d, 0] > 0 ? (object)((double)_rollingPrompts[d] / _rollingActive[d, 0]) : null);
                }
            }
        }

        private static void Increment(Dictionary<string, int> values, string name)
        {
            values.TryGetValue(name, out int n);
            values[name] = n + 1;
        }

        // Legacy web-traffic city names are varchar; do not pretend that boundary is Unicode.
        // The user-metadata and URL/title dimensions retain the catalogue's actual Unicode samples.
        private static string WebCity(string city) => city.Replace("São Paulo", "Sao Paulo").Replace("Zürich", "Zurich");
    }
}

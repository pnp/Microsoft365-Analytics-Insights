using Common.Entities.UserFilters;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Entity;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Common.Entities.TeamsExplorer.TeamsExplorerRows;

namespace Common.Entities.TeamsExplorer
{
    /// <summary>Loads the Teams Explorer's sections.</summary>
    public interface ITeamsExplorerStore
    {
        /// <summary>Team counts for the availability model - null when they could not be read.</summary>
        Task<Tuple<int, int>> GetTeamCountsAsync();

        Task<TeamsOverview> GetOverviewAsync(TeamsExplorerQuery query, TeamsExplorerSources sources);

        Task<TeamsAdoption> GetAdoptionAsync(TeamsExplorerQuery query);

        Task<TeamsMeetings> GetMeetingsAsync(TeamsExplorerQuery query);

        Task<TeamsCollaboration> GetCollaborationAsync(TeamsExplorerQuery query);

        Task<TeamsConversations> GetConversationsAsync(TeamsExplorerQuery query, bool cognitiveAvailable);

        Task<TeamsPeople> GetPeopleAsync(TeamsExplorerQuery query);
    }

    /// <summary>
    /// Runs the Teams Explorer's SQL and turns the raw result sets into the page's models.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every section of a tab runs as its own command, on its own connection, in parallel, with its
    /// own short timeout - at most <see cref="MaxConcurrentQueries"/> of them at once across the
    /// process. A failure is captured as a <see cref="TeamsExplorerQueryInfo.Error"/> rather
    /// than thrown, so one slow leaderboard degrades to a message beside nine working charts instead
    /// of taking the whole tab down. This is the same trade
    /// <c>ReportsAPIController</c> makes per chart, and it matters more here because several of these
    /// tables have no date index yet.
    /// </para>
    /// <para>
    /// Parameters are rebuilt for every command. A <see cref="SqlParameter"/> instance cannot be
    /// attached to two commands at once, so sharing one array across parallel queries would fail
    /// intermittently and only under load - exactly the bug that is hardest to find later.
    /// </para>
    /// <para>
    /// All judgement (segments, bands, concentration) is applied here from
    /// <see cref="TeamsExplorerScoring"/>, never in SQL, so the thresholds exist once and are unit
    /// tested.
    /// </para>
    /// </remarks>
    public sealed class SqlTeamsExplorerStore : ITeamsExplorerStore
    {
        /// <summary>
        /// Database queries this store runs at once, across every request in the process.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Every section is its own command on its own connection, so one slow leaderboard fails alone - but the Meetings tab
        /// has eleven of them, and unbounded, ten admins opening it on a cold cache would want 110 connections from an
        /// ADO.NET pool of 100 that every other portal page shares. Acquiring a connection then times out, which surfaces
        /// as an unexplained failure rather than as a slow query. The same bound as <c>SqlWebActivityStore</c>'s, for the
        /// same reason.
        /// </para>
        /// <para>
        /// Six against the 25-second command timeout: the largest tab is two waves, at most about 50 seconds even if every
        /// query times out, well inside the ~230-second App Service request limit.
        /// </para>
        /// </remarks>
        internal const int MaxConcurrentQueries = 6;

        /// <summary>
        /// How long a query waits for one of the <see cref="MaxConcurrentQueries"/> slots before its section reports
        /// <see cref="QueueTimeoutErrorCode"/>, so a queue cannot push a request past the App Service limit.
        /// </summary>
        internal const int QueueTimeoutSeconds = 60;

        /// <summary>The <see cref="TeamsExplorerQueryInfo.ErrorCode"/> of a query that did not get a slot in time.</summary>
        internal const string QueueTimeoutErrorCode = "queryQueueTimeout";

        /// <summary>Its English fallback; the page shows its own wording for <see cref="QueueTimeoutErrorCode"/>.</summary>
        internal const string QueueTimeoutMessage = "The server was already running as many report queries as it allows, and this one did not get a turn within a minute. Try a shorter reporting period, or try again when the database is less busy.";

        private static readonly SemaphoreSlim ProcessQuerySlots = new SemaphoreSlim(MaxConcurrentQueries, MaxConcurrentQueries);

        private readonly IAnalyticsDbContextFactory _contextFactory;
        private readonly int _commandTimeoutSeconds;
        private readonly ILogger _logger;
        private readonly SemaphoreSlim _querySlots;
        private readonly TimeSpan _queueTimeout;

        public SqlTeamsExplorerStore(IAnalyticsDbContextFactory contextFactory)
            : this(contextFactory, TeamsExplorerSql.CommandTimeoutSeconds)
        {
        }

        public SqlTeamsExplorerStore(IAnalyticsDbContextFactory contextFactory, ILogger logger)
            : this(contextFactory, TeamsExplorerSql.CommandTimeoutSeconds, logger)
        {
        }

        public SqlTeamsExplorerStore(IAnalyticsDbContextFactory contextFactory, int commandTimeoutSeconds, ILogger logger = null)
            : this(contextFactory, commandTimeoutSeconds, logger, ProcessQuerySlots, TimeSpan.FromSeconds(QueueTimeoutSeconds))
        {
        }

        /// <param name="querySlots">The slots every query waits for; the process-wide ones except in tests.</param>
        internal SqlTeamsExplorerStore(IAnalyticsDbContextFactory contextFactory, int commandTimeoutSeconds, ILogger logger,
            SemaphoreSlim querySlots, TimeSpan queueTimeout)
        {
            _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
            _commandTimeoutSeconds = commandTimeoutSeconds;
            _logger = logger;
            _querySlots = querySlots ?? throw new ArgumentNullException(nameof(querySlots));
            _queueTimeout = queueTimeout;
        }

        /// <summary>The process-wide slots, for tests that check a store shares them.</summary>
        internal static SemaphoreSlim SharedQuerySlots => ProcessQuerySlots;

        internal SemaphoreSlim QuerySlots => _querySlots;

        #region Availability

        /// <summary>
        /// Total and authorised team counts. Returns null rather than zeros when the read fails: a
        /// failed query must not be reported to an admin as "no teams are authorised", which would
        /// send them to re-authorise teams that are already fine.
        /// </summary>
        public async Task<Tuple<int, int>> GetTeamCountsAsync()
        {
            try
            {
                using (var db = _contextFactory.Create())
                {
                    db.Database.CommandTimeout = _commandTimeoutSeconds;
                    var total = await db.Database
                        .SqlQuery<int>("SELECT COUNT(*) FROM dbo.teams").FirstOrDefaultAsync();
                    var authorised = await db.Database
                        .SqlQuery<int>("SELECT COUNT(*) FROM dbo.teams WHERE has_refresh_token = 1")
                        .FirstOrDefaultAsync();
                    return Tuple.Create(total, authorised);
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        #endregion

        #region Overview

        public async Task<TeamsOverview> GetOverviewAsync(TeamsExplorerQuery query, TeamsExplorerSources sources)
        {
            sources = sources ?? new TeamsExplorerSources();
            var window = TeamsExplorerWindow.From(query);
            var championDays = TeamsExplorerScoring.MinimumPowerDays(window.WorkingDays);

            var usageTask = RunAsync<OverviewUsageRow>("overview-usage", TeamsExplorerSql.OverviewUsage, query, championDays);
            var callsTask = RunAsync<CallCountRow>(
                "overview-calls", TeamsExplorerSql.OverviewCalls(includeAttendees: query.DirectoryPopulation), query, championDays);
            var teamsTask = RunAsync<CollaborationKpiRow>("overview-teams", TeamsExplorerSql.CollaborationKpis, query, championDays);
            // A reader without See PII is served the trend over the directory population, in the shape that measured cheaper.
            var trendSql = query.DirectoryPopulation ? TeamsExplorerSql.OverviewTrendOverDirectory() : TeamsExplorerSql.OverviewTrend();
            var trendTask = RunAsync<UsageTrendRow>("overview-trend", trendSql, query, championDays);
            var callTrendTask = RunAsync<WeekCallCountRow>("overview-call-trend", TeamsExplorerSql.OverviewCallTrend(), query, championDays);
            var segmentTask = RunAsync<ActiveDayHistogramRow>("overview-segments", TeamsExplorerSql.SegmentHistogram, query, championDays);
            var coverageTask = RunAsync<UsageCoverageRow>("overview-coverage", TeamsExplorerSql.UsageCoverage, query, championDays);
            var organiserTask = RunAsync<OrganiserVolumeRow>("overview-organisers", TeamsExplorerSql.CallOrganiserVolumes, query, championDays);

            await Task.WhenAll(usageTask, callsTask, teamsTask, trendTask, callTrendTask, segmentTask, coverageTask, organiserTask)
                .ConfigureAwait(false);

            var usage = usageTask.Result;
            var calls = callsTask.Result;
            var teams = teamsTask.Result;

            var model = new TeamsOverview { Window = window };
            model.Queries.AddRange(new[]
            {
                usage.Info, calls.Info, teams.Info, trendTask.Result.Info,
                callTrendTask.Result.Info, segmentTask.Result.Info, coverageTask.Result.Info, organiserTask.Result.Info,
            });

            var usageRow = usage.Rows.FirstOrDefault() ?? new OverviewUsageRow();
            var callRow = calls.Rows.FirstOrDefault();
            var teamRow = teams.Rows.FirstOrDefault() ?? new CollaborationKpiRow();

            var chatTotal = usageRow.ChannelMessages + usageRow.PrivateMessages;
            var audioHours = usageRow.AudioSeconds / 3600.0;
            var openCollaborationPct = TeamsExplorerScoring.Percentage(usageRow.ChannelMessages, chatTotal);
            var meetingsPerActiveUser = usageRow.ActiveUsers > 0
                ? (double)usageRow.ActiveUserMeetingsAttended / usageRow.ActiveUsers
                : 0;

            model.CallAttendees = callRow?.DistinctAttendees;
            model.Kpis = new TeamsOverviewKpis
            {
                KnownUsers = usageRow.KnownUsers,
                ActiveUsers = usageRow.ActiveUsers,
                ReachPct = TeamsExplorerScoring.Percentage(usageRow.ActiveUsers, usageRow.KnownUsers),
                ChannelMessages = usageRow.ChannelMessages,
                PrivateMessages = usageRow.PrivateMessages,
                OpenCollaborationPct = openCollaborationPct,
                MeetingsAttended = usageRow.MeetingsAttended,
                MeetingsOrganised = usageRow.MeetingsOrganised,
                MeetingsPerActiveUser = meetingsPerActiveUser,
                AudioHours = audioHours,
                VideoSharePct = TeamsExplorerScoring.Percentage(usageRow.VideoSeconds, usageRow.AudioSeconds),
                ScreenShareSharePct = TeamsExplorerScoring.Percentage(usageRow.ScreenShareSeconds, usageRow.AudioSeconds),
                Calls = callRow?.Calls,
                TotalTeams = teamRow.TotalTeams,
                ActiveTeams = teamRow.ActiveTeams,
                TotalChannels = teamRow.TotalChannels,
                ActiveChannels = teamRow.ActiveChannels,
            };

            model.Trend = MergeTrend(trendTask.Result.Rows, callTrendTask.Result.Rows);
            model.Dormancy = Dormancy(coverageTask.Result);
            model.SegmentMix = BuildSegmentMix(segmentTask.Result.Rows, window.WorkingDays, model.Dormancy);

            model.Judgements = TeamsExplorerScoring.Judgements(new TeamsJudgementInputs
            {
                ActiveUsers = usageRow.ActiveUsers,
                KnownUsers = usageRow.KnownUsers,
                OpenCollaborationPct = openCollaborationPct,
                MeetingsPerActiveUser = meetingsPerActiveUser,
                AfterHoursPct = callRow == null ? 0 : TeamsExplorerScoring.Percentage(callRow.OutOfHoursCalls, callRow.Calls),
                OrganiserConcentrationPct =
                    TeamsExplorerScoring.TopDecileShare(organiserTask.Result.Rows.Select(r => r.Calls)),
                ActiveTeams = teamRow.ActiveTeams,
                TotalTeams = teamRow.TotalTeams,
                OwnerlessTeams = teamRow.OwnerlessTeams,
                UsageReportsAvailable = sources.UsageReports,
                CallsAvailable = sources.Calls && callRow != null,
                TeamsAnalyticsAvailable = sources.TeamsAnalytics,
            });

            return model;
        }

        /// <summary>
        /// Merges the usage-report trend and the call trend on their week buckets.
        /// </summary>
        /// <remarks>
        /// A full outer merge rather than a join on either side: the two series cover different
        /// windows (usage reports lag by a few days), so joining on one would silently drop the weeks
        /// that only the other has.
        /// </remarks>
        private static List<TeamsTrendPoint> MergeTrend(
            List<UsageTrendRow> usage,
            List<WeekCallCountRow> calls)
        {
            var byWeek = new SortedDictionary<DateTime, TeamsTrendPoint>();

            foreach (var row in usage)
            {
                byWeek[row.WeekStart] = new TeamsTrendPoint
                {
                    WeekStart = row.WeekStart,
                    ActiveUsers = row.ActiveUsers,
                    ChannelMessages = row.ChannelMessages,
                    PrivateMessages = row.PrivateMessages,
                    MeetingsAttended = row.MeetingsAttended,
                };
            }

            foreach (var row in calls)
            {
                if (!byWeek.TryGetValue(row.WeekStart, out var point))
                {
                    point = new TeamsTrendPoint { WeekStart = row.WeekStart };
                    byWeek[row.WeekStart] = point;
                }

                point.Calls = row.Calls;
            }

            return byWeek.Values.ToList();
        }

        /// <summary>
        /// Turns the raw active-day histogram into the four named segments.
        /// </summary>
        /// <remarks>
        /// The denominator is the population the histogram covers - enabled people with a usage row or a Teams
        /// licence - not the whole directory: someone with no Teams licence and no activity is not a dormant
        /// Teams user, they are not a Teams user. A licensed person with no row at all is counted as Dormant only
        /// when <paramref name="dormancy"/> says the window was measured in full. Otherwise they are left out of
        /// every share, and counted in <see cref="TeamsDormancy.UnmeasuredUsers"/> so the page can say how many.
        /// </remarks>
        internal static List<TeamsSegmentSlice> BuildSegmentMix(
            List<ActiveDayHistogramRow> histogram,
            int workingDays,
            TeamsDormancy dormancy)
        {
            var counts = new Dictionary<TeamsUserSegment, int>
            {
                { TeamsUserSegment.Power, 0 },
                { TeamsUserSegment.Regular, 0 },
                { TeamsUserSegment.Light, 0 },
                { TeamsUserSegment.Dormant, 0 },
            };

            var unmeasured = 0;
            foreach (var row in histogram)
            {
                if (!row.Reported && (dormancy == null || !dormancy.Known))
                {
                    unmeasured += (int)row.Users;
                    continue;
                }

                var segment = TeamsExplorerScoring.Segment(row.ActiveDays, workingDays);
                counts[segment] += (int)row.Users;
            }

            if (dormancy != null) dormancy.UnmeasuredUsers = unmeasured;

            var total = counts.Values.Sum();

            return counts
                .OrderByDescending(pair => (int)pair.Key)
                .Select(pair => new TeamsSegmentSlice
                {
                    Segment = pair.Key.ToString(),
                    Label = TeamsExplorerScoring.SegmentLabel(pair.Key),
                    Description = TeamsExplorerScoring.SegmentDescription(pair.Key),
                    Users = pair.Value,
                    SharePct = TeamsExplorerScoring.Percentage(pair.Value, total),
                })
                .ToList();
        }

        /// <summary>The dormancy answer from the coverage query - "not checked" when that query failed.</summary>
        private static TeamsDormancy Dormancy(QueryResult<UsageCoverageRow> coverage)
        {
            return TeamsDormancy.From(coverage.Info.Error == null ? coverage.Rows.FirstOrDefault() : null);
        }

        #endregion

        #region Adoption

        public async Task<TeamsAdoption> GetAdoptionAsync(TeamsExplorerQuery query)
        {
            var window = TeamsExplorerWindow.From(query);
            var championDays = TeamsExplorerScoring.MinimumPowerDays(window.WorkingDays);

            var rhythmTask = RunAsync<RhythmRow>("adoption-rhythm", TeamsExplorerSql.AdoptionRhythm(), query, championDays);
            var segmentTask = RunAsync<ActiveDayHistogramRow>("adoption-segments", TeamsExplorerSql.SegmentHistogram, query, championDays);
            var segmentTrendTask = RunAsync<WeeklyActiveDayHistogramRow>("adoption-segment-trend", TeamsExplorerSql.SegmentTrendHistogram(), query, championDays);
            var breakdownTask = RunAsync<BreakdownRow>("adoption-breakdown", TeamsExplorerSql.AdoptionBreakdown(query.GroupBy), query, championDays);
            var devicesTask = RunAsync<DevicesRow>("adoption-devices", TeamsExplorerSql.AdoptionDevices, query, championDays);
            var lifecycleTask = RunAsync<LifecycleRow>("adoption-lifecycle", TeamsExplorerSql.AdoptionLifecycle, query, championDays);
            var coverageTask = RunAsync<UsageCoverageRow>("adoption-coverage", TeamsExplorerSql.UsageCoverage, query, championDays);

            await Task.WhenAll(rhythmTask, segmentTask, segmentTrendTask, breakdownTask, devicesTask, lifecycleTask, coverageTask)
                .ConfigureAwait(false);

            var model = new TeamsAdoption { Window = window, GroupBy = query.GroupBy };
            model.Queries.AddRange(new[]
            {
                rhythmTask.Result.Info, segmentTask.Result.Info, segmentTrendTask.Result.Info,
                breakdownTask.Result.Info, devicesTask.Result.Info, lifecycleTask.Result.Info,
                coverageTask.Result.Info,
            });

            var rhythm = rhythmTask.Result.Rows.FirstOrDefault() ?? new RhythmRow();
            model.Rhythm = new TeamsAdoptionRhythm
            {
                MeanDailyActiveUsers = rhythm.MeanDailyActiveUsers,
                WeeklyActiveUsers = rhythm.WeeklyActiveUsers,
                MonthlyActiveUsers = rhythm.MonthlyActiveUsers,
                StickinessPct = TeamsExplorerScoring.Percentage(rhythm.MeanDailyActiveUsers, rhythm.MonthlyActiveUsers),
            };

            model.Dormancy = Dormancy(coverageTask.Result);
            model.SegmentMix = BuildSegmentMix(segmentTask.Result.Rows, window.WorkingDays, model.Dormancy);
            model.SegmentTrend = BuildSegmentTrend(segmentTrendTask.Result.Rows, query);

            model.Breakdown = breakdownTask.Result.Rows
                .Select(r => new TeamsDemographicRow
                {
                    Name = r.Name,
                    KnownUsers = r.KnownUsers,
                    ActiveUsers = r.ActiveUsers,
                    ReachPct = TeamsExplorerScoring.Percentage(r.ActiveUsers, r.KnownUsers),
                    MessagesPerActiveUser = r.ActiveUsers > 0 ? (double)r.Messages / r.ActiveUsers : 0,
                    MeetingsPerActiveUser = r.ActiveUsers > 0 ? (double)r.Meetings / r.ActiveUsers : 0,
                })
                .ToList();

            model.Devices = BuildDevices(devicesTask.Result.Rows.FirstOrDefault());

            var lifecycle = lifecycleTask.Result.Rows.FirstOrDefault() ?? new LifecycleRow();
            model.Lifecycle = new TeamsLifecycle
            {
                NewUsers = lifecycle.NewUsers,
                ReturningUsers = lifecycle.ReturningUsers,
                LapsedUsers = lifecycle.LapsedUsers,
            };
            model.PeriodActiveUsers = lifecycleTask.Result.Info.Error == null
                ? lifecycle.NewUsers + lifecycle.ReturningUsers + lifecycle.LapsedUsers
                : (int?)null;

            return model;
        }

        /// <summary>
        /// Buckets each week's active-day histogram into segments.
        /// </summary>
        /// <remarks>
        /// The working-day denominator is computed PER WEEK rather than assumed to be five. The first
        /// and last weeks of a window are usually partial, and judging a user who was active on both
        /// available days of a two-day week against a five-day denominator would mis-file them as
        /// Light when they used Teams every day they could.
        /// </remarks>
        private static List<TeamsSegmentTrendPoint> BuildSegmentTrend(
            List<WeeklyActiveDayHistogramRow> rows,
            TeamsExplorerQuery query)
        {
            var byWeek = new SortedDictionary<DateTime, TeamsSegmentTrendPoint>();

            foreach (var row in rows)
            {
                if (!byWeek.TryGetValue(row.WeekStart, out var point))
                {
                    point = new TeamsSegmentTrendPoint { WeekStart = row.WeekStart };
                    byWeek[row.WeekStart] = point;
                }

                var weekStart = row.WeekStart < query.UsageFromUtc ? query.UsageFromUtc : row.WeekStart;
                var weekEnd = row.WeekStart.AddDays(7);
                if (weekEnd > query.UsageToExclusiveUtc) weekEnd = query.UsageToExclusiveUtc;

                var workingDays = TeamsExplorerScoring.WorkingDaysBetween(weekStart, weekEnd);
                var users = (int)row.Users;

                switch (TeamsExplorerScoring.Segment(row.ActiveDays, workingDays))
                {
                    case TeamsUserSegment.Power:
                        point.Power += users;
                        break;
                    case TeamsUserSegment.Regular:
                        point.Regular += users;
                        break;
                    default:
                        point.Light += users;
                        break;
                }
            }

            return byWeek.Values.ToList();
        }

        /// <summary>
        /// The people seen on each platform, most first. Each row carries a stable key the portal words in the reader's
        /// language; the English name is only its fallback for a key it does not know (#850). serverAuthoredText.test.ts reads
        /// these keys and names, and fails when the portal's catalog and this list disagree.
        /// </summary>
        internal static List<TeamsDeviceRow> BuildDevices(DevicesRow row)
        {
            row = row ?? new DevicesRow();

            var platforms = new[]
            {
                new { Key = "windows", Platform = "Windows", Users = row.UsedWindows },
                new { Key = "mac", Platform = "Mac", Users = row.UsedMac },
                new { Key = "web", Platform = "Web", Users = row.UsedWeb },
                new { Key = "ios", Platform = TeamsDeviceRow.Ios, Users = row.UsedIos },
                new { Key = "android", Platform = TeamsDeviceRow.Android, Users = row.UsedAndroid },
                new { Key = "linux", Platform = "Linux", Users = row.UsedLinux },
                new { Key = "chromeOs", Platform = "Chrome OS", Users = row.UsedChromeOs },
                new { Key = "mobile", Platform = TeamsDeviceRow.AnyMobile, Users = row.UsedMobile },
            };

            return platforms
                .Where(p => p.Users > 0)
                .OrderByDescending(p => p.Users)
                .Select(p => new TeamsDeviceRow
                {
                    Platform = p.Platform,
                    PlatformKey = p.Key,
                    Users = p.Users,
                    SharePct = TeamsExplorerScoring.Percentage(p.Users, row.MeasuredUsers),
                })
                .ToList();
        }

        #endregion

        #region Meetings and calls

        public async Task<TeamsMeetings> GetMeetingsAsync(TeamsExplorerQuery query)
        {
            var window = TeamsExplorerWindow.From(query);
            var championDays = TeamsExplorerScoring.MinimumPowerDays(window.WorkingDays);

            var kpiTask = RunAsync<CallKpiRow>("calls-kpis", TeamsExplorerSql.CallKpis(), query, championDays);
            var organiserVolumeTask = RunAsync<OrganiserVolumeRow>("calls-organiser-volumes", TeamsExplorerSql.CallOrganiserVolumes, query, championDays);
            var trendTask = RunAsync<CallTrendRow>("calls-trend", TeamsExplorerSql.CallTrend(), query, championDays);
            var sizeTask = RunAsync<CallSizeRow>("calls-sizes", TeamsExplorerSql.CallSizes, query, championDays);
            var durationTask = RunAsync<CallDurationRow>("calls-durations", TeamsExplorerSql.CallDurations, query, championDays);
            var heatTask = RunAsync<HeatRow>("calls-heatmap", TeamsExplorerSql.CallHeatmap(), query, championDays);
            var modalityTask = RunAsync<NamePeopleCountRow>("calls-modalities", TeamsExplorerSql.CallModalities, query, championDays);
            var organiserTask = RunAsync<NameCountRow>("calls-top-organisers", TeamsExplorerSql.TopOrganisers, query, championDays);
            var attendeeTask = RunAsync<NameCountRow>("calls-top-attendees", TeamsExplorerSql.TopAttendees, query, championDays);
            var ratingTask = RunAsync<FeedbackRatingRow>("calls-ratings", TeamsExplorerSql.CallFeedbackRatings, query, championDays);
            var failureTask = RunAsync<FailureRow>("calls-failures", TeamsExplorerSql.CallFailures, query, championDays);

            await Task.WhenAll(
                    kpiTask, organiserVolumeTask, trendTask, sizeTask, durationTask, heatTask,
                    modalityTask, organiserTask, attendeeTask, ratingTask, failureTask)
                .ConfigureAwait(false);

            var model = new TeamsMeetings
            {
                Window = window,
                WorkingDayStartHour = TeamsExplorerScoring.WorkingDayStartHour,
                WorkingDayEndHour = TeamsExplorerScoring.WorkingDayEndHour,
            };

            model.Queries.AddRange(new[]
            {
                kpiTask.Result.Info, organiserVolumeTask.Result.Info, trendTask.Result.Info,
                sizeTask.Result.Info, durationTask.Result.Info, heatTask.Result.Info,
                modalityTask.Result.Info, organiserTask.Result.Info, attendeeTask.Result.Info,
                ratingTask.Result.Info, failureTask.Result.Info,
            });

            var kpi = kpiTask.Result.Rows.FirstOrDefault();

            model.Kpis = kpi == null ? null : new TeamsCallKpis
            {
                Calls = kpi.Calls,
                GroupCalls = kpi.GroupCalls,
                PeerToPeerCalls = kpi.PeerToPeerCalls,
                Attendees = kpi.DistinctAttendees,
                CallHours = kpi.CallSeconds / 3600.0,
                AttendeeHours = kpi.AttendeeSeconds / 3600.0,
                MeanDurationMinutes = kpi.Calls > 0 ? kpi.CallSeconds / 60.0 / kpi.Calls : 0,
                MeanAttendees = kpi.MeanAttendees,
                AfterHoursPct = TeamsExplorerScoring.Percentage(kpi.OutOfHoursCalls, kpi.Calls),
                WeekendPct = TeamsExplorerScoring.Percentage(kpi.WeekendCalls, kpi.Calls),
                OrganiserConcentrationPct =
                    TeamsExplorerScoring.TopDecileShare(organiserVolumeTask.Result.Rows.Select(r => r.Calls)),
                AttendeeEngagementPct = (kpi.AttendeeEngagement ?? 0) * 100.0,
            };

            model.Trend = trendTask.Result.Rows
                .Select(r => new TeamsCallTrendPoint
                {
                    WeekStart = r.WeekStart,
                    Calls = r.Calls,
                    Minutes = r.Minutes,
                    Attendees = r.Attendees,
                })
                .ToList();

            model.SizeDistribution = BuildSizeBuckets(sizeTask.Result.Rows);
            model.DurationDistribution = BuildDurationBuckets(durationTask.Result.Rows);

            model.Heatmap = heatTask.Result.Rows
                .Select(r => new TeamsHeatCell { DayOfWeek = r.DayOfWeek, Hour = r.Hour, Calls = r.Calls })
                .ToList();

            model.PeriodOfDay = BuildPeriodOfDay(heatTask.Result.Rows);
            model.ModalityMix = ToBuckets(modalityTask.Result.Rows);
            model.TopOrganisers = ToNamedRows(organiserTask.Result.Rows);
            model.TopAttendees = ToNamedRows(attendeeTask.Result.Rows);

            model.Quality = BuildQuality(ratingTask.Result.Rows, failureTask.Result.Rows);

            return model;
        }

        /// <summary>Recorded session counts per call, bucketed in C#.</summary>
        private static List<TeamsBucketRow> BuildSizeBuckets(List<CallSizeRow> rows)
        {
            var buckets = new[]
            {
                new { Key = "1", Label = "0 or 1", Max = 1L },
                new { Key = "2", Label = "2", Max = 2L },
                new { Key = "3-5", Label = "3-5", Max = 5L },
                new { Key = "6-10", Label = "6-10", Max = 10L },
                new { Key = "11-25", Label = "11-25", Max = 25L },
                new { Key = "26-50", Label = "26-50", Max = 50L },
                new { Key = "50+", Label = "More than 50", Max = long.MaxValue },
            };

            var counts = buckets.ToDictionary(b => b.Key, b => 0L);

            foreach (var row in rows)
            {
                var bucket = buckets.First(b => row.Attendees <= b.Max);
                counts[bucket.Key] += row.Calls;
            }

            var total = counts.Values.Sum();

            return buckets
                .Select(b => new TeamsBucketRow
                {
                    Key = b.Key,
                    Label = b.Label,
                    Count = counts[b.Key],
                    SharePct = TeamsExplorerScoring.Percentage(counts[b.Key], total),
                })
                .ToList();
        }

        /// <summary>Call-duration buckets, in minutes.</summary>
        private static List<TeamsBucketRow> BuildDurationBuckets(List<CallDurationRow> rows)
        {
            var buckets = new[]
            {
                new { Key = "<5", Label = "Under 5 minutes", Max = 4 },
                new { Key = "5-15", Label = "5-15 minutes", Max = 15 },
                new { Key = "15-30", Label = "15-30 minutes", Max = 30 },
                new { Key = "30-60", Label = "30-60 minutes", Max = 60 },
                new { Key = "60-120", Label = "1-2 hours", Max = 120 },
                new { Key = "120+", Label = "More than 2 hours", Max = int.MaxValue },
            };

            var counts = buckets.ToDictionary(b => b.Key, b => 0L);

            foreach (var row in rows)
            {
                var bucket = buckets.First(b => row.Minutes <= b.Max);
                counts[bucket.Key] += row.Calls;
            }

            var total = counts.Values.Sum();

            return buckets
                .Select(b => new TeamsBucketRow
                {
                    Key = b.Key,
                    Label = b.Label,
                    Count = counts[b.Key],
                    SharePct = TeamsExplorerScoring.Percentage(counts[b.Key], total),
                })
                .ToList();
        }

        /// <summary>
        /// The archived Power BI report's "period of day", rebuilt from the heatmap rather than from a
        /// second query - the hour buckets already contain the answer.
        /// </summary>
        private static List<TeamsBucketRow> BuildPeriodOfDay(List<HeatRow> rows)
        {
            var buckets = new[]
            {
                new { Key = "early", Label = "Early morning (before 09:00)", Max = 8 },
                new { Key = "late-morning", Label = "Late morning (09:00-12:00)", Max = 11 },
                new { Key = "afternoon", Label = "Afternoon (12:00-17:00)", Max = 16 },
                new { Key = "evening", Label = "Evening (17:00-21:00)", Max = 20 },
                new { Key = "night", Label = "Night (after 21:00)", Max = 23 },
            };

            var counts = buckets.ToDictionary(b => b.Key, b => 0L);

            foreach (var row in rows)
            {
                var bucket = buckets.First(b => row.Hour <= b.Max);
                counts[bucket.Key] += row.Calls;
            }

            var total = counts.Values.Sum();

            return buckets
                .Select(b => new TeamsBucketRow
                {
                    Key = b.Key,
                    Label = b.Label,
                    Count = counts[b.Key],
                    SharePct = TeamsExplorerScoring.Percentage(counts[b.Key], total),
                })
                .ToList();
        }

        private static TeamsCallQuality BuildQuality(List<FeedbackRatingRow> ratings, List<FailureRow> failures)
        {
            var quality = new TeamsCallQuality
            {
                FeedbackCount = ratings.Sum(r => r.Feedback),
                FailureCount = failures.Sum(f => f.Failures),
            };

            quality.Ratings = ratings
                .Select(r => new TeamsBucketRow
                {
                    Key = r.Rating,
                    Label = r.Rating,
                    Count = r.Feedback,
                    SharePct = TeamsExplorerScoring.Percentage(r.Feedback, quality.FeedbackCount),
                })
                .ToList();

            quality.FailureReasons = failures
                .GroupBy(f => f.Reason)
                .Select(g => new TeamsBucketRow
                {
                    Key = g.Key,
                    Label = g.Key,
                    Count = g.Sum(f => f.Failures),
                    SharePct = TeamsExplorerScoring.Percentage(g.Sum(f => f.Failures), quality.FailureCount),
                })
                .OrderByDescending(b => b.Count)
                .ToList();

            quality.FailureStages = failures
                .GroupBy(f => f.Stage)
                .Select(g => new TeamsBucketRow
                {
                    Key = g.Key,
                    Label = g.Key,
                    Count = g.Sum(f => f.Failures),
                    SharePct = TeamsExplorerScoring.Percentage(g.Sum(f => f.Failures), quality.FailureCount),
                })
                .OrderByDescending(b => b.Count)
                .ToList();

            return quality;
        }

        #endregion

        #region Collaboration

        public async Task<TeamsCollaboration> GetCollaborationAsync(TeamsExplorerQuery query)
        {
            var window = TeamsExplorerWindow.From(query);
            var championDays = TeamsExplorerScoring.MinimumPowerDays(window.WorkingDays);

            var kpiTask = RunAsync<CollaborationKpiRow>("collab-kpis", TeamsExplorerSql.CollaborationKpis, query, championDays);
            var teamTask = RunAsync<TeamLeaderboardRow>("collab-teams", TeamsExplorerSql.TeamLeaderboard, query, championDays);
            var channelTask = RunAsync<ChannelLeaderboardRow>("collab-channels", TeamsExplorerSql.ChannelLeaderboard, query, championDays);
            var ownerlessTask = RunAsync<NameCountRow>("collab-ownerless", TeamsExplorerSql.OwnerlessTeams, query, championDays);
            var dormantTask = RunAsync<NameCountRow>("collab-dormant", TeamsExplorerSql.DormantTeams, query, championDays);
            var reactionTask = RunAsync<NamePeopleCountRow>("collab-reactions", TeamsExplorerSql.ReactionMix, query, championDays);
            var tabTask = RunAsync<NameCountRow>("collab-tabs", TeamsExplorerSql.TabUsage, query, championDays);
            var membershipTask = RunAsync<MembershipTrendRow>("collab-membership", TeamsExplorerSql.MembershipTrend(), query, championDays);

            await Task.WhenAll(kpiTask, teamTask, channelTask, ownerlessTask, dormantTask, reactionTask, tabTask, membershipTask)
                .ConfigureAwait(false);

            var model = new TeamsCollaboration { Window = window, ReadTop = query.Top };
            model.Queries.AddRange(new[]
            {
                kpiTask.Result.Info, teamTask.Result.Info, channelTask.Result.Info,
                ownerlessTask.Result.Info, dormantTask.Result.Info, reactionTask.Result.Info,
                tabTask.Result.Info, membershipTask.Result.Info,
            });

            var kpi = kpiTask.Result.Rows.FirstOrDefault() ?? new CollaborationKpiRow();
            model.Kpis = new TeamsCollaborationKpis
            {
                TotalTeams = kpi.TotalTeams,
                ActiveTeams = kpi.ActiveTeams,
                DormantTeams = Math.Max(0, kpi.AuthorisedTeams - kpi.ActiveTeams),
                OwnerlessTeams = kpi.OwnerlessTeams,
                AuthorisedTeams = kpi.AuthorisedTeams,
                TotalChannels = kpi.TotalChannels,
                ActiveChannels = kpi.ActiveChannels,
                ChannelMessages = kpi.ChannelMessages,
                Reactions = kpi.Reactions,
            };

            model.Teams = teamTask.Result.Rows
                .Select(r => new TeamsTeamRow
                {
                    Id = r.Id,
                    Name = r.Name,
                    Members = r.Members,
                    Owners = r.Owners,
                    Channels = r.Channels,
                    Tabs = r.Tabs,
                    Messages = r.Messages,
                    Reactions = r.Reactions,
                    ReactingUsers = r.ReactingUsers,
                    Sentiment = r.Sentiment,
                    ActiveDays = r.ActiveDays,
                    Authorised = r.Authorised == 1,
                })
                .ToList();

            model.Channels = channelTask.Result.Rows
                .Select(r => new TeamsChannelRow
                {
                    Id = r.Id,
                    Name = r.Name,
                    TeamName = r.TeamName,
                    Tabs = r.Tabs,
                    Messages = r.Messages,
                    Reactions = r.Reactions,
                    ReactingUsers = r.ReactingUsers,
                    Sentiment = r.Sentiment,
                    ActiveDays = r.ActiveDays,
                    TeamMembers = r.TeamMembers,
                })
                .ToList();

            model.OwnerlessTeams = ToNamedRows(ownerlessTask.Result.Rows);
            model.DormantTeams = ToNamedRows(dormantTask.Result.Rows);
            model.ReactionMix = ToBuckets(reactionTask.Result.Rows);
            model.TabUsage = ToNamedRows(tabTask.Result.Rows);

            model.MembershipTrend = membershipTask.Result.Rows
                .Select(r => new TeamsTrendPoint { WeekStart = r.WeekStart, ActiveUsers = r.ActiveUsers })
                .ToList();

            return model;
        }

        #endregion

        #region Conversations

        public async Task<TeamsConversations> GetConversationsAsync(TeamsExplorerQuery query, bool cognitiveAvailable)
        {
            var window = TeamsExplorerWindow.From(query);
            var championDays = TeamsExplorerScoring.MinimumPowerDays(window.WorkingDays);

            var keywordTask = RunAsync<NameCountRow>("conv-keywords", TeamsExplorerSql.Keywords, query, championDays);
            var languageTask = RunAsync<NameCountRow>("conv-languages", TeamsExplorerSql.Languages, query, championDays);
            var trendTask = RunAsync<SentimentTrendRow>("conv-sentiment-trend", TeamsExplorerSql.SentimentTrend(), query, championDays);
            var teamTask = RunAsync<SentimentRow>("conv-sentiment-team", TeamsExplorerSql.SentimentByTeam, query, championDays);
            var channelTask = RunAsync<SentimentRow>("conv-sentiment-channel", TeamsExplorerSql.SentimentByChannel, query, championDays);
            var scoredTask = RunAsync<ScoredChannelDaysRow>("conv-scored-days", TeamsExplorerSql.ScoredChannelDays, query, championDays);

            await Task.WhenAll(keywordTask, languageTask, trendTask, teamTask, channelTask, scoredTask)
                .ConfigureAwait(false);

            var model = new TeamsConversations
            {
                Window = window,
                ReadTop = query.Top,
                CognitiveAvailable = cognitiveAvailable,
                ScoredChannelDays = scoredTask.Result.Rows.FirstOrDefault()?.ScoredChannelDays ?? 0,
            };

            model.Queries.AddRange(new[]
            {
                keywordTask.Result.Info, languageTask.Result.Info, trendTask.Result.Info,
                teamTask.Result.Info, channelTask.Result.Info, scoredTask.Result.Info,
            });

            model.Keywords = ToNamedRows(keywordTask.Result.Rows);
            model.Languages = ToNamedRows(languageTask.Result.Rows);

            model.SentimentTrend = trendTask.Result.Rows
                .Select(r => new TeamsSentimentPoint
                {
                    WeekStart = r.WeekStart,
                    Sentiment = r.Sentiment,
                    Messages = r.Messages,
                })
                .ToList();

            model.SentimentByTeam = ToSentimentRows(teamTask.Result.Rows);
            model.SentimentByChannel = ToSentimentRows(channelTask.Result.Rows);

            return model;
        }

        #endregion

        #region People

        public async Task<TeamsPeople> GetPeopleAsync(TeamsExplorerQuery query)
        {
            var window = TeamsExplorerWindow.From(query);
            var championDays = TeamsExplorerScoring.MinimumPowerDays(window.WorkingDays);

            var championTask = RunAsync<PersonRow>("people-champions", TeamsExplorerSql.Champions, query, championDays);
            var dormantTask = RunAsync<PersonRow>("people-dormant", TeamsExplorerSql.DormantUsers, query, championDays);
            // Every department when the query asks for every group (a reader without See PII, whose departments are folded
            // before any cut: TeamsPeople.WithoutIndividualData); the lists of people keep the query's top.
            var departmentQuery = query.EveryGroup ? query.WithEveryRow() : query;
            var departmentTask = RunAsync<NameCountRow>("people-departments", TeamsExplorerSql.ChampionsByDepartment, departmentQuery, championDays);
            var obfuscationTask = RunAsync<ObfuscationProbeRow>("people-obfuscation", TeamsExplorerSql.ObfuscationProbe, query, championDays);
            var coverageTask = RunAsync<UsageCoverageRow>("people-coverage", TeamsExplorerSql.UsageCoverage, query, championDays);
            // Read over the directory population - for a reader without See PII - the departments add up to the Power segment
            // the Overview and Adoption tabs publish over the same people, so this section reads the engagement mix too, and
            // never gives back a Power segment those tabs withhold (TeamsPeople.PowerSegmentWithheld).
            var segmentTask = query.DirectoryPopulation
                ? RunAsync<ActiveDayHistogramRow>("people-segments", TeamsExplorerSql.SegmentHistogram, query, championDays)
                : Task.FromResult<QueryResult<ActiveDayHistogramRow>>(null);

            await Task.WhenAll(championTask, dormantTask, departmentTask, obfuscationTask, coverageTask, segmentTask).ConfigureAwait(false);

            var model = new TeamsPeople { Window = window, ReadTop = departmentQuery.Top };
            model.Queries.AddRange(new[]
            {
                championTask.Result.Info, dormantTask.Result.Info,
                departmentTask.Result.Info, obfuscationTask.Result.Info, coverageTask.Result.Info,
            });

            model.Dormancy = Dormancy(coverageTask.Result);

            model.Champions = championTask.Result.Rows
                .Select(r => ToPerson(r, window.WorkingDays))
                .ToList();

            model.Dormant = dormantTask.Result.Rows
                .Select(r => ToPerson(r, window.WorkingDays))
                .ToList();

            model.ChampionsByDepartment = ToNamedRows(departmentTask.Result.Rows);

            var segments = segmentTask.Result;
            if (segments != null)
            {
                model.Queries.Add(segments.Info);
                // A copy of the dormancy answer: building the mix counts the unmeasured people into it, which this tab never shows.
                model.SegmentMix = segments.Info.Error == null
                    ? BuildSegmentMix(segments.Rows, window.WorkingDays, model.Dormancy?.Copy())
                    : new List<TeamsSegmentSlice>();
            }

            var probe = obfuscationTask.Result.Rows.FirstOrDefault();
            // Only conclude obfuscation from a real sample. A tenant with no reported users at all
            // would otherwise be told its usage reports are anonymised, which is a different problem
            // with a different fix.
            model.NamesObfuscated = probe != null && probe.Sampled > 0 && probe.WithAddress == 0;

            return model;
        }

        private static TeamsPersonRow ToPerson(PersonRow row, int workingDays)
        {
            return new TeamsPersonRow
            {
                UserPrincipalName = row.UserPrincipalName,
                Department = row.Department,
                ActiveDays = row.ActiveDays,
                ChannelMessages = row.ChannelMessages,
                PrivateMessages = row.PrivateMessages,
                MeetingsOrganised = row.MeetingsOrganised,
                MeetingsAttended = row.MeetingsAttended,
                CallsHosted = row.CallsHosted,
                CallsAttended = row.CallsAttended,
                Segment = TeamsExplorerScoring.SegmentLabel(
                    TeamsExplorerScoring.Segment(row.ActiveDays, workingDays)),
                LastActivity = row.LastActivity,
            };
        }

        #endregion

        #region Execution

        private sealed class QueryResult<T>
        {
            public List<T> Rows { get; set; } = new List<T>();
            public TeamsExplorerQueryInfo Info { get; set; }
        }

        /// <summary>
        /// Runs one statement, timing it and converting any failure into a per-section error.
        /// </summary>
        private async Task<QueryResult<T>> RunAsync<T>(
            string key,
            string sql,
            TeamsExplorerQuery query,
            int championDays)
        {
            var info = new TeamsExplorerQueryInfo
            {
                Key = key,
            };

            var result = new QueryResult<T> { Info = info };

            // Read over the directory population for a reader without See PII, and otherwise exactly as written
            // (TeamsExplorerSql.ApplyPopulation). Then narrowed to the people the report's scope covers, or - with no filter -
            // as it stands. A statement that cannot be narrowed is refused and reported as this section's error, never run
            // tenant-wide for a reader whose figures must be filtered.
            sql = TeamsExplorerSql.ApplyPopulation(sql, query.DirectoryPopulation);
            string scopedSql;
            try
            {
                scopedSql = ReportScopeSql.Apply(sql, query.UserScope);
            }
            catch (ReportScopeNotAppliedException ex)
            {
                info.Sql = TeamsExplorerSql.Describe(sql, query, championDays);
                info.Error = ex.Message;
                return result;
            }

            info.Sql = TeamsExplorerSql.Describe(scopedSql, query, championDays);
            var watch = Stopwatch.StartNew();

            // Bounded, so a queue degrades one section to a message rather than holding the whole request past the App
            // Service limit: the command timeout below only starts once a slot is held.
            if (!await _querySlots.WaitAsync(_queueTimeout).ConfigureAwait(false))
            {
                watch.Stop();
                info.ElapsedMs = watch.ElapsedMilliseconds;
                info.Error = QueueTimeoutMessage;
                info.ErrorCode = QueueTimeoutErrorCode;
                LogQueueTimeout(key, watch.ElapsedMilliseconds);
                return result;
            }

            try
            {
                using (var db = _contextFactory.Create())
                {
                    db.Database.CommandTimeout = _commandTimeoutSeconds;
                    result.Rows = await db.Database
                        .SqlQuery<T>(scopedSql, ReportScopeSql.WithScope(Parameters(query, championDays), query.UserScope))
                        .ToListAsync()
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                // Every reader of the page sees the section's error: the reason and an error reference, never
                // SqlClient's text, which names servers, databases, logins and objects.
                var failure = ReportQueryFailure.From(ex);
                info.Error = failure.EnglishText;
                info.ErrorReason = failure.Reason;
                info.ErrorReference = failure.Reference;
                watch.Stop();
                LogQueryFailure(key, watch.ElapsedMilliseconds, ex, failure.Reference);
            }
            finally
            {
                _querySlots.Release();
                watch.Stop();
                info.ElapsedMs = watch.ElapsedMilliseconds;
            }

            return result;
        }

        private void LogQueueTimeout(string key, long elapsedMs)
        {
            if (_logger == null) return;

            try
            {
                var message = $"TeamsExplorer query not run: key={key} elapsedMs={elapsedMs} reason={QueueTimeoutErrorCode} slots={MaxConcurrentQueries}";
                _logger.Log(LogLevel.Warning, 0, message, null, (state, _) => state);
            }
            catch (Exception)
            {
                // Logging must not turn a degraded section into a failed page.
            }
        }

        /// <summary>
        /// One Warning per failed statement: the section degrades to a message and the page carries on, so nothing else
        /// records it server-side. Exception type, SQL error number, timeout flag and the error reference the reader was
        /// shown - never the message, which can carry SQL text or object names.
        /// </summary>
        private void LogQueryFailure(string key, long elapsedMs, Exception ex, string errorReference)
        {
            if (_logger == null) return;

            try
            {
                var root = ex;
                SqlException sql = null;
                for (var current = ex; current != null; current = current.InnerException)
                {
                    root = current;
                    if (sql == null) sql = current as SqlException;
                }

                var timedOut = (sql != null && sql.Number == -2) || ex is TimeoutException || root is TimeoutException;
                var sqlNumber = sql != null ? sql.Number.ToString() : "none";
                var message = $"TeamsExplorer query failed: key={key} elapsedMs={elapsedMs} exceptionType={root.GetType().Name} sqlError={sqlNumber} timedOut={timedOut.ToString().ToLowerInvariant()} errorReference={errorReference}";
                _logger.Log(LogLevel.Warning, 0, message, null, (state, _) => state);
            }
            catch (Exception)
            {
                // Logging must not turn a degraded section into a failed page.
            }
        }

        /// <summary>
        /// The one parameter list every statement is executed with.
        /// </summary>
        /// <remarks>
        /// SQL Server accepts parameters that a statement does not reference, so a single list keeps
        /// the executed command and the SQL shown in the UI's popover in step by construction. New
        /// instances every call: a <see cref="SqlParameter"/> belongs to one command at a time, and
        /// these statements run in parallel.
        /// </remarks>
        private static SqlParameter[] Parameters(TeamsExplorerQuery query, int championDays)
        {
            return new[]
            {
                DateParameter("from", query.FromUtc),
                DateParameter("to", query.ToExclusiveUtc),
                DateParameter("usageFrom", query.UsageFromUtc),
                DateParameter("usageTo", query.UsageToExclusiveUtc),
                DateParameter("wauFrom", TeamsExplorerSql.WeeklyActiveFrom(query)),
                DateParameter("mauFrom", TeamsExplorerSql.MonthlyActiveFrom(query)),
                DateParameter("midpoint", TeamsExplorerSql.Midpoint(query)),
                IntParameter("top", query.Top),
                IntParameter("workStart", TeamsExplorerScoring.WorkingDayStartHour),
                IntParameter("workEnd", TeamsExplorerScoring.WorkingDayEndHour),
                IntParameter("championDays", championDays),
                new SqlParameter("groupFiltered", SqlDbType.Bit) { Value = query.UsageReportsGroupFiltered },
            };
        }

        /// <summary>
        /// A date-only parameter. These tables store dates at midnight, so comparing against a
        /// <c>date</c> keeps the predicate an index seek and matches the SQL the popover shows.
        /// </summary>
        private static SqlParameter DateParameter(string name, DateTime value)
        {
            return new SqlParameter(name, SqlDbType.Date) { Value = value.Date };
        }

        private static SqlParameter IntParameter(string name, int value)
        {
            return new SqlParameter(name, SqlDbType.Int) { Value = value };
        }

        #endregion

        #region Shared projections

        private static List<TeamsNamedCountRow> ToNamedRows(List<NameCountRow> rows)
        {
            var total = rows.Sum(r => r.Count);

            return rows
                .Select(r => new TeamsNamedCountRow
                {
                    Name = r.Name,
                    Count = r.Count,
                    SharePct = total > 0 ? TeamsExplorerScoring.Percentage(r.Count, total) : (double?)null,
                })
                .ToList();
        }

        private static List<TeamsBucketRow> ToBuckets(List<NameCountRow> rows)
        {
            var total = rows.Sum(r => r.Count);

            return rows
                .Select(r => new TeamsBucketRow
                {
                    Key = r.Name,
                    Label = r.Name,
                    Count = r.Count,
                    SharePct = TeamsExplorerScoring.Percentage(r.Count, total),
                })
                .ToList();
        }

        /// <summary><see cref="ToBuckets(List{NameCountRow})"/> for a query that also counts the people behind each bucket.</summary>
        private static List<TeamsBucketRow> ToBuckets(List<NamePeopleCountRow> rows)
        {
            var total = rows.Sum(r => r.Count);

            return rows
                .Select(r => new TeamsBucketRow
                {
                    Key = r.Name,
                    Label = r.Name,
                    Count = r.Count,
                    SharePct = TeamsExplorerScoring.Percentage(r.Count, total),
                    People = r.People,
                })
                .ToList();
        }

        private static List<TeamsSentimentRow> ToSentimentRows(List<SentimentRow> rows)
        {
            return rows
                .Select(r => new TeamsSentimentRow
                {
                    Name = r.Name,
                    Sentiment = r.Sentiment,
                    Messages = r.Messages,
                    Members = r.Members,
                })
                .ToList();
        }

        #endregion
    }
}

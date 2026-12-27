using Common.Entities;
using Common.Entities.Entities;
using Common.Entities.Entities.Teams;
using Common.Entities.Teams;
using Common.Entities.TeamsExplorer;
using Common.Entities.UserFilters;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Data.Entity.Migrations;
using System.Linq;
using System.Threading.Tasks;
using Configuration = Common.Entities.Migrations.Configuration;

namespace Tests.UnitTests
{
    /// <summary>
    /// Runs every Teams Explorer query against a real, throwaway SQL Server database.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The store executes hand-written SQL, so a typo, a wrong column name or a type that EF cannot
    /// materialise is invisible to the compiler and only appears when an admin opens the page. This
    /// test exists to make that failure happen in CI instead.
    /// </para>
    /// <para>
    /// It also pins the three definitions the page's credibility rests on, each of which is easy to
    /// get quietly wrong:
    /// </para>
    /// <list type="number">
    /// <item>The usage report is POSITIVE-ONLY. The importer reads Graph's Teams user-activity report one
    /// date at a time, and Microsoft documents that form as listing the users who performed activity on
    /// that date - so the seed below never writes a row for somebody who did nothing. A licensed person
    /// with no row is not "measured and idle"; whether they are dormant depends on the window having been
    /// imported in full (see <c>TeamsExplorerDormancySqlIntegrationTests</c>), which this fixture's window
    /// deliberately is not.</item>
    /// <item>Per-day metrics sum across the window. The report is requested per date, so the values
    /// are daily figures rather than rolling totals - if that ever changed, every total on the page
    /// would be multiplied by the window length.</item>
    /// <item>Channel sentiment is weighted by scored message count, and 0.5 is neutral.</item>
    /// </list>
    /// </remarks>
    [TestClass]
    [TestCategory("SqlIntegration")]
    public class TeamsExplorerSqlIntegrationTests
    {
        private static ScratchDatabase _database;

        /// <summary>
        /// "Καλημέρα κόσμε" on a genuinely Unicode column.
        /// </summary>
        /// <remarks>
        /// Deliberately a TEAM name, not a user principal name. <c>dbo.users.user_name</c> is
        /// <c>varchar(250)</c> because Entra restricts a UPN to ASCII, so a non-Latin value there
        /// would be corrupted at rest and a test asserting it round-trips would be asserting a bug.
        /// <c>teams.name</c> is <c>nvarchar</c>, so this crosses a real encoding boundary.
        /// </remarks>
        private const string GreekTeamName = "\u039A\u03B1\u03BB\u03B7\u03BC\u03AD\u03C1\u03B1 \u03BA\u03CC\u03C3\u03BC\u03B5";

        private static DateTime Today => DateTime.UtcNow.Date;

        /// <summary>
        /// The day the seeded calls happen on: a weekday, and inside the live reporting window.
        /// </summary>
        /// <remarks>
        /// Pinned to a weekday deliberately. Seeding calls on "today minus four days" makes the
        /// out-of-hours assertions depend on what day of the week the test happens to run: when that
        /// lands on a Saturday, a 10:00 call is correctly classified as out of hours and the expected
        /// value silently changes. The first run of this test failed exactly that way.
        /// </remarks>
        private static DateTime CallDay
        {
            get
            {
                var day = Today.AddDays(-4);
                while (day.DayOfWeek == DayOfWeek.Saturday || day.DayOfWeek == DayOfWeek.Sunday)
                {
                    day = day.AddDays(-1);
                }

                return day;
            }
        }

        [ClassInitialize]
        public static void CreateMigratedDatabase(TestContext context)
        {
            _database = ScratchDatabase.Create("TeamsExplorerIntegration");

            // The full migration chain, so the queries run against the schema customers actually get
            // rather than a hand-built subset that could omit the very column a query needs.
            var migrationConfig = new Configuration
            {
                TargetDatabase = new System.Data.Entity.Infrastructure.DbConnectionInfo(
                    _database.ConnectionString, "Microsoft.Data.SqlClient"),
            };
            new DbMigrator(migrationConfig).Update();

            Seed();
        }

        [ClassCleanup]
        public static void DropDatabase() => _database?.Drop(timeoutSeconds: 30);

        private static SqlTeamsExplorerStore NewStore() =>
            new SqlTeamsExplorerStore(new ConnectionStringAnalyticsDbContextFactory(_database.ConnectionString));

        private static TeamsExplorerQuery NewQuery(int days = 28) =>
            TeamsExplorerQuery.Create(days, DateTime.UtcNow);

        #region Seeding

        /// <summary>
        /// A tiny but deliberately awkward tenant: one heavy user, one light user, one person licensed for
        /// Teams who did nothing - and so, the report being positive-only, has no usage row at all - and
        /// one user who is in the directory without a Teams licence.
        /// </summary>
        private static void Seed()
        {
            using (var db = new AnalyticsEntitiesContext(_database.ConnectionString, true, false))
            {
                var engineering = new UserDepartment { Name = "Engineering" };
                var sales = new UserDepartment { Name = "Sales" };
                db.UserDepartments.Add(engineering);
                db.UserDepartments.Add(sales);
                db.SaveChanges();

                // UPNs are ASCII by Entra policy - see the Greek sample on the team name instead.
                var heavy = new User { UserPrincipalName = "ada@contoso.com", AccountEnabled = true, DepartmentId = engineering.ID };
                var light = new User { UserPrincipalName = "grace@contoso.com", AccountEnabled = true, DepartmentId = engineering.ID };
                var idle = new User { UserPrincipalName = "alan@contoso.com", AccountEnabled = true, DepartmentId = sales.ID };
                var unreported = new User { UserPrincipalName = "katherine@contoso.com", AccountEnabled = true, DepartmentId = sales.ID };
                db.users.Add(heavy);
                db.users.Add(light);
                db.users.Add(idle);
                db.users.Add(unreported);
                db.SaveChanges();

                // Office 365 E3 includes Teams; Power BI Pro does not.
                var e3 = new LicenseType { Name = "Office 365 E3", SKUID = "ENTERPRISEPACK" };
                var powerBi = new LicenseType { Name = "Power BI Pro", SKUID = "POWER_BI_PRO" };
                db.LicenseTypes.Add(e3);
                db.LicenseTypes.Add(powerBi);
                db.SaveChanges();
                foreach (var licensed in new[] { heavy, light, idle })
                {
                    db.UserLicenseTypeLookups.Add(new UserLicenseTypeLookup { UserId = licensed.ID, LicenseTypeId = e3.ID });
                }
                db.UserLicenseTypeLookups.Add(new UserLicenseTypeLookup { UserId = unreported.ID, LicenseTypeId = powerBi.ID });
                db.SaveChanges();

                SeedUsage(db, heavy, light);
                SeedCalls(db, heavy, light);
                SeedTeams(db, heavy, light);

                db.SaveChanges();
            }
        }

        private static void SeedUsage(AnalyticsEntitiesContext db, User heavy, User light)
        {
            // Two days inside the usage window (which ends three days before today), so the totals
            // below prove that per-day values are summed rather than read from one snapshot. Rows only
            // for the people active on each day: Graph's per-date report lists nobody else.
            foreach (var offset in new[] { 5, 6 })
            {
                db.TeamUserActivityLogs.Add(new GlobalTeamsUserUsageLog
                {
                    UserID = heavy.ID,
                    Date = Today.AddDays(-offset),
                    LastActivityDate = Today.AddDays(-5),
                    TeamChatMessageCount = 10,
                    PostMessages = 5,
                    ReplyMessages = 3,
                    PrivateChatMessageCount = 2,
                    MeetingsAttendedCount = 4,
                    MeetingsOrganizedCount = 1,
                    CallCount = 2,
                    AudioDurationSeconds = 3600,
                    VideoDurationSeconds = 1800,
                    ScreenShareDurationSeconds = 900,
                });
            }

            db.TeamUserActivityLogs.Add(new GlobalTeamsUserUsageLog
            {
                UserID = light.ID,
                Date = Today.AddDays(-5),
                LastActivityDate = Today.AddDays(-5),
                PrivateChatMessageCount = 1,
            });

            db.TeamsUserDeviceUsageLog.Add(new GlobalTeamsUserDeviceUsageLog
            {
                UserID = heavy.ID,
                Date = Today.AddDays(-5),
                UsedWindows = true,
                UsedIOS = true,
                UsedWeb = false,
            });

            db.TeamsUserDeviceUsageLog.Add(new GlobalTeamsUserDeviceUsageLog
            {
                UserID = light.ID,
                Date = Today.AddDays(-5),
                UsedMac = true,
            });
        }

        private static void SeedCalls(AnalyticsEntitiesContext db, User heavy, User light)
        {
            var group = new CallType { Name = "groupCall" };
            var p2p = new CallType { Name = "peerToPeer" };
            db.CallTypes.Add(group);
            db.CallTypes.Add(p2p);

            var audio = new CallModality { Name = "audio" };
            var video = new CallModality { Name = "video" };
            db.CallModalities.Add(audio);
            db.CallModalities.Add(video);
            db.SaveChanges();

            // A daytime group call with two attendees, one of whom joined late.
            var daytime = new CallRecord
            {
                GraphID = Guid.NewGuid().ToString(),
                OrganizerID = heavy.ID,
                CallTypeID = group.ID,
                StartDateTime = CallDay.AddHours(10),
                EndDateTime = CallDay.AddHours(11),
            };
            db.CallRecords.Add(daytime);

            // A 22:00 one-to-one call on the same weekday: out of hours by time, not by weekend.
            var lateNight = new CallRecord
            {
                GraphID = Guid.NewGuid().ToString(),
                OrganizerID = light.ID,
                CallTypeID = p2p.ID,
                StartDateTime = CallDay.AddHours(22),
                EndDateTime = CallDay.AddHours(22).AddMinutes(15),
            };
            db.CallRecords.Add(lateNight);
            db.SaveChanges();

            var full = new CallSession
            {
                CallRecordID = daytime.ID,
                AttendeeUserID = heavy.ID,
                Start = daytime.StartDateTime,
                End = daytime.EndDateTime,
            };
            var latecomer = new CallSession
            {
                CallRecordID = daytime.ID,
                AttendeeUserID = light.ID,
                Start = daytime.StartDateTime.AddMinutes(30),
                End = daytime.EndDateTime,
            };
            var solo = new CallSession
            {
                CallRecordID = lateNight.ID,
                AttendeeUserID = light.ID,
                Start = lateNight.StartDateTime,
                End = lateNight.EndDateTime,
            };
            db.CallSessions.Add(full);
            db.CallSessions.Add(latecomer);
            db.CallSessions.Add(solo);
            db.SaveChanges();

            db.CallModalityLookups.Add(new CallSessionModalityLookup { CallSessionID = full.ID, CallModalityID = audio.ID });
            db.CallModalityLookups.Add(new CallSessionModalityLookup { CallSessionID = full.ID, CallModalityID = video.ID });
            db.CallModalityLookups.Add(new CallSessionModalityLookup { CallSessionID = latecomer.ID, CallModalityID = audio.ID });

            db.CallFeedback.Add(new CallFeedback { CallID = daytime.ID, UserID = light.ID, Rating = "poor", Text = "choppy audio" });
            db.CallFailures.Add(new CallFailureReasonLookup { CallID = lateNight.ID, Reason = "MediaTimeout", Stage = "midcall" });
        }

        private static void SeedTeams(AnalyticsEntitiesContext db, User heavy, User light)
        {
            // An authorised team with real channel conversation, and a Greek name so the query path
            // is proven to be Unicode-safe end to end.
            var busy = new TeamDefinition
            {
                Name = GreekTeamName,
                GraphID = "00000000-0000-0000-0000-000000000001",
                FirstDiscovered = Today.AddDays(-100),
                HasRefreshToken = true,
            };

            // An authorised team nobody has posted in: genuinely dormant.
            var quiet = new TeamDefinition
            {
                Name = "Contoso Dormant",
                GraphID = "00000000-0000-0000-0000-000000000002",
                FirstDiscovered = Today.AddDays(-200),
                HasRefreshToken = true,
            };

            // Never authorised: unmeasured rather than quiet, and must not be reported as dormant.
            var unauthorised = new TeamDefinition
            {
                Name = "Contoso Unauthorised",
                GraphID = "00000000-0000-0000-0000-000000000003",
                FirstDiscovered = Today.AddDays(-50),
                HasRefreshToken = false,
            };

            db.Teams.Add(busy);
            db.Teams.Add(quiet);
            db.Teams.Add(unauthorised);
            db.SaveChanges();

            // Only the busy team has an owner, so the other two are governance findings.
            db.TeamOwners.Add(new TeamOwners { TeamID = busy.ID, OwnerID = heavy.ID, Discovered = Today.AddDays(-100) });

            db.TeamMembershipLogs.Add(new TeamMembershipLog { TeamID = busy.ID, UserID = heavy.ID, Date = Today.AddDays(-4) });
            db.TeamMembershipLogs.Add(new TeamMembershipLog { TeamID = busy.ID, UserID = light.ID, Date = Today.AddDays(-4) });
            // An older snapshot that must NOT be added to the current membership count.
            db.TeamMembershipLogs.Add(new TeamMembershipLog { TeamID = busy.ID, UserID = heavy.ID, Date = Today.AddDays(-20) });

            var general = new TeamChannel { TeamID = busy.ID, Name = "General", GraphID = "channel-1" };
            var quietChannel = new TeamChannel { TeamID = quiet.ID, Name = "General", GraphID = "channel-2" };
            db.TeamChannels.Add(general);
            db.TeamChannels.Add(quietChannel);

            var tab = new TeamTabDefinition { Name = "Planner", GraphID = "tab-1" };
            db.TeamTabDefinitions.Add(tab);

            var keyword = new KeyWord { Name = "\u03B1\u03BD\u03AC\u03BB\u03C5\u03C3\u03B7" };
            db.KeyWords.Add(keyword);

            var language = new Language { Name = "Greek" };
            db.Languages.Add(language);

            var reactionType = new TeamsReactionType { Name = "like" };
            db.TeamsReactionTypes.Add(reactionType);
            db.SaveChanges();

            db.ChannelTabLogs.Add(new ChannelTabLog { ChannelID = general.ID, TabID = tab.ID, Date = Today.AddDays(-4) });

            var recentDay = Today.AddDays(-7);
            var monday = recentDay.AddDays(-((int)recentDay.DayOfWeek + 6) % 7);
            // Three negatives and one positive (0.25); weighting by all messages would yield 0.75.
            var negativeDay = new ChannelStatsLog
            {
                ChannelID = general.ID,
                Date = monday,
                ChatsCount = 10,
                ScoredMessagesCount = 3,
                SentimentScore = 0.0,
            };
            var positiveDay = new ChannelStatsLog
            {
                ChannelID = general.ID,
                Date = monday.AddDays(1),
                ChatsCount = 30,
                ScoredMessagesCount = 1,
                SentimentScore = 1.0,
            };
            db.TeamChannelStats.Add(negativeDay);
            db.TeamChannelStats.Add(positiveDay);
            db.TeamChannelStats.Add(new ChannelStatsLog
            {
                ChannelID = general.ID, Date = monday.AddDays(2), ChatsCount = 50, ScoredMessagesCount = 0,
            });
            db.TeamChannelStats.Add(new ChannelStatsLog
            {
                ChannelID = general.ID, Date = monday.AddDays(3), ChatsCount = 100, SentimentScore = 1.0,
            });
            db.TeamChannelStats.Add(new ChannelStatsLog
            {
                ChannelID = general.ID, Date = monday.AddDays(-7), ChatsCount = 200, SentimentScore = 1.0,
            });
            db.SaveChanges();

            db.TeamChannelStatKeywords.Add(new ChannelLogKeyword
            {
                ChannelStatsLogID = positiveDay.ID,
                KeyWordID = keyword.ID,
                KeyWordCount = 7,
            });
            db.TeamChannelStatLanguages.Add(new ChannelLogLanguage
            {
                ChannelStatsLogID = positiveDay.ID,
                LanguageID = language.ID,
            });

            db.TeamsUserReactions.Add(new TeamsUserReaction
            {
                ChannelID = general.ID,
                UserID = light.ID,
                ReactionID = reactionType.ID,
                Date = Today.AddDays(-4),
            });
        }

        #endregion

        #region Tests

        /// <summary>
        /// Every section, in one pass. The assertion that matters most is that nothing errored: each
        /// query is raw SQL, so this is the only place a bad column name is caught.
        /// </summary>
        [TestMethod]
        public async Task EverySectionExecutesWithoutASqlError()
        {
            var store = NewStore();
            var query = NewQuery();

            var sections = new TeamsExplorerSection[]
            {
                await store.GetOverviewAsync(query, new TeamsExplorerSources()),
                await store.GetAdoptionAsync(query),
                await store.GetMeetingsAsync(query),
                await store.GetCollaborationAsync(query),
                await store.GetConversationsAsync(query, true),
                await store.GetPeopleAsync(query),
            };

            foreach (var section in sections)
            {
                Assert.IsTrue(section.Queries.Count > 0, $"{section.GetType().Name} ran no queries.");

                var failed = section.Queries.Where(q => q.Error != null).ToList();
                Assert.AreEqual(
                    0,
                    failed.Count,
                    string.Join(" | ", failed.Select(q => $"{q.Key}: {q.Error}")));

                foreach (var q in section.Queries)
                {
                    StringAssert.Contains(q.Sql, "DECLARE @usageFrom",
                        $"'{q.Key}' must publish the parameters it was run with, so the SQL can be pasted into SSMS.");
                }
            }
        }

        [TestMethod]
        public async Task EveryGroupingProducesAWorkingBreakdown()
        {
            var store = NewStore();

            foreach (var grouping in TeamsExplorerQuery.Groupings)
            {
                var adoption = await store.GetAdoptionAsync(
                    TeamsExplorerQuery.Create(28, DateTime.UtcNow, grouping));

                var breakdown = adoption.Queries.Single(q => q.Key == "adoption-breakdown");
                Assert.IsNull(breakdown.Error, $"Grouping '{grouping}' failed: {breakdown.Error}");
                Assert.AreEqual(grouping, adoption.GroupBy);
            }
        }

        /// <summary>
        /// The single most important definition on the page.
        /// </summary>
        [TestMethod]
        public async Task ReachIsActiveEnabledPeopleAgainstEnabledDirectoryUsers()
        {
            var overview = await NewStore().GetOverviewAsync(NewQuery(), new TeamsExplorerSources());

            // Two people did something counted in Teams; the licensed person who did nothing has no row at all.
            Assert.AreEqual(2, overview.Kpis.ActiveUsers);

            // Four users are in the directory, so reach is 2 of 4.
            Assert.AreEqual(4, overview.Kpis.KnownUsers);
            Assert.AreEqual(50, overview.Kpis.ReachPct.Value, 0.001);
        }

        [TestMethod]
        public async Task PerDayMetricsAreSummedAcrossTheWindow()
        {
            var overview = await NewStore().GetOverviewAsync(NewQuery(), new TeamsExplorerSources());

            // The heavy user sent 10 channel messages on each of two days. Reading one snapshot instead
            // would report 10. Their 5 posts and 3 replies a day are already among the 10, so adding
            // them again would report 36.
            Assert.AreEqual(20, overview.Kpis.ChannelMessages);

            // 2 private chats x 2 days for the heavy user, plus 1 for the light user.
            Assert.AreEqual(5, overview.Kpis.PrivateMessages);

            // 4 attended x 2 days.
            Assert.AreEqual(8, overview.Kpis.MeetingsAttended);

            // 3600 audio seconds x 2 days = 2 hours.
            Assert.AreEqual(2, overview.Kpis.AudioHours.Value, 0.001);
        }

        [TestMethod]
        public async Task ModalityDurationsAreReportedAsSharesNotAddedTogether()
        {
            var overview = await NewStore().GetOverviewAsync(NewQuery(), new TeamsExplorerSources());

            // 1800s video against 3600s audio, and 900s of sharing against the same.
            Assert.AreEqual(50, overview.Kpis.VideoSharePct.Value, 0.001);
            Assert.AreEqual(25, overview.Kpis.ScreenShareSharePct.Value, 0.001);
        }

        [TestMethod]
        public async Task OpenCollaborationComparesChannelAgainstPrivateChat()
        {
            var overview = await NewStore().GetOverviewAsync(NewQuery(), new TeamsExplorerSources());

            // 20 channel messages against 5 private ones.
            Assert.AreEqual(20.0 / 25.0 * 100.0, overview.Kpis.OpenCollaborationPct.Value, 0.001);
        }

        [TestMethod]
        public async Task CallFiguresSeparateGroupFromOneToOneAndSpotOutOfHours()
        {
            var meetings = await NewStore().GetMeetingsAsync(NewQuery());

            Assert.AreEqual(2, meetings.Kpis.Calls);
            Assert.AreEqual(1, meetings.Kpis.GroupCalls, "Call types must match case-insensitively ('groupCall').");
            Assert.AreEqual(1, meetings.Kpis.PeerToPeerCalls);

            // The 22:00 call is outside 08:00-18:00; the 10:00 one is not, and both are on a weekday.
            Assert.AreEqual(50, meetings.Kpis.AfterHoursPct.Value, 0.001);
            Assert.AreEqual(0, meetings.Kpis.WeekendPct.Value, 0.001);

            // Two distinct people joined a call.
            Assert.AreEqual(2, meetings.Kpis.Attendees);
        }

        [TestMethod]
        public async Task CallHeadlinesAndJudgements_WithholdTheSameSmallWindowInOverviewAndMeetings()
        {
            var store = NewStore();
            var query = NewQuery();
            var sources = new TeamsExplorerSources { Calls = true };
            var meetings = await store.GetMeetingsAsync(query);
            var privileged = await store.GetOverviewAsync(query, sources);
            var reader = (await store.GetOverviewAsync(query.WithDirectoryPopulation(), sources)).WithoutSmallGroups(5);
            Assert.AreEqual(2L, meetings.Kpis.Calls);
            Assert.AreEqual(2L, (long?)privileged.Kpis.Calls);
            Assert.IsTrue(privileged.Judgements.Any(j => j.Key == "after-hours"));
            Assert.IsNull(meetings.WithoutSmallGroups(5).Kpis);
            Assert.IsNull(reader.Kpis.Calls);
            Assert.IsFalse(reader.Judgements.Any(j => j.Key == "after-hours" || j.Key == "organiser-concentration"));

            var oneAttendee = await store.GetOverviewAsync(
                query.WithUserScope(ReportUserScope.ForUsers(new[] { await FindUserIdAsync("ada@contoso.com") }))
                    .WithDirectoryPopulation(),
                sources);
            Assert.AreEqual(1L, (long?)oneAttendee.Kpis.Calls);
            Assert.IsNull(oneAttendee.WithoutSmallGroups(2).Kpis.Calls,
                "The in-scope organiser's out-of-scope attendee cannot qualify the window.");
            var unscoped = await store.GetOverviewAsync(query.WithDirectoryPopulation(), sources);
            Assert.AreEqual(2L, (long?)unscoped.WithoutSmallGroups(2).Kpis.Calls);
            Assert.AreEqual(2L, meetings.WithoutSmallGroups(2).Kpis.Calls);

            var empty = TeamsExplorerQuery.Create(7, CallDay.AddDays(-30));
            Assert.AreEqual(0L, (long?)(await store.GetOverviewAsync(empty.WithDirectoryPopulation(), sources))
                .WithoutSmallGroups(5).Kpis.Calls);
            Assert.AreEqual(0L, (await store.GetMeetingsAsync(empty)).WithoutSmallGroups(5).Kpis.Calls);
        }

        [TestMethod]
        public async Task CallSessionBucketsCountCallsWithoutSessionsAndRepeatAttendeeSessions()
        {
            // Use an earlier window so these calls don't affect the normal report fixture.
            var start = CallDay.AddDays(-56).AddHours(10);
            using (var db = new AnalyticsEntitiesContext(_database.ConnectionString, true, false))
            {
                var existing = db.CallRecords.First();
                var calls = Enumerable.Range(0, 3).Select(i => new CallRecord
                {
                    GraphID = Guid.NewGuid().ToString(),
                    OrganizerID = existing.OrganizerID,
                    CallTypeID = existing.CallTypeID,
                    StartDateTime = start.AddHours(i),
                    EndDateTime = start.AddHours(i + 1),
                }).ToArray();
                db.CallRecords.AddRange(calls);
                db.SaveChanges();

                var attendeeId = db.CallSessions.First().AttendeeUserID;
                db.CallSessions.AddRange(new[] { calls[1], calls[2], calls[2], calls[2] }.Select((call, i) => new CallSession
                {
                    CallRecordID = call.ID,
                    AttendeeUserID = attendeeId,
                    Start = call.StartDateTime.AddMinutes(i * 5),
                    End = call.EndDateTime,
                }));
                db.SaveChanges();
            }

            var meetings = await NewStore().GetMeetingsAsync(TeamsExplorerQuery.Create(28, start.AddDays(7)));

            Assert.AreEqual(3, meetings.Kpis.Calls);
            Assert.AreEqual(1, meetings.Kpis.Attendees);
            Assert.AreEqual(4.0 / 3.0, meetings.Kpis.MeanAttendees, 0.001);
            var smallest = meetings.SizeDistribution.Single(b => b.Key == "1");
            Assert.AreEqual(2, smallest.Count);
            Assert.AreEqual("0 or 1", smallest.Label);
            Assert.AreEqual(1, meetings.SizeDistribution.Single(b => b.Key == "3-5").Count);
        }

        [TestMethod]
        public async Task CallPeople_CountsTheDifferentPeopleBehindEachFigure_AsTheFiguresAreGrouped()
        {
            // A week of its own, long before the shared fixture's.
            var monday = CallDay.AddDays(-112 - ((int)CallDay.DayOfWeek + 6) % 7);
            var window = TeamsExplorerQuery.Create(7, monday.AddDays(6));
            using (var db = new AnalyticsEntitiesContext(_database.ConnectionString, true, false))
            {
                var people = new[] { "ada", "grace", "alan", "katherine" }
                    .Select(name => name + "@contoso.com").Select(upn => db.users.Single(u => u.UserPrincipalName == upn)).ToArray();
                User ada = people[0], grace = people[1], alan = people[2];
                var group = db.CallTypes.Single(t => t.Name == "groupCall");
                var peer = db.CallTypes.Single(t => t.Name == "peerToPeer");
                var neither = db.CallTypes.Add(new CallType { Name = "unknown" });
                db.SaveChanges();

                CallRecord Call(CallType type, DateTime start, int minutes, params User[] sessions)
                {
                    var call = db.CallRecords.Add(new CallRecord
                    {
                        GraphID = Guid.NewGuid().ToString(), OrganizerID = ada.ID, CallTypeID = type.ID,
                        StartDateTime = start, EndDateTime = start.AddMinutes(minutes),
                    });
                    db.SaveChanges();
                    db.CallSessions.AddRange(sessions.Select((user, i) => new CallSession
                    {
                        CallRecordID = call.ID, AttendeeUserID = user.ID, Start = start.AddSeconds(i), End = call.EndDateTime,
                    }));
                    return call;
                }

                var everyone = Call(group, monday.AddHours(8), 5, people);
                Call(peer, monday.AddDays(5).AddHours(11), 4, ada, grace);
                Call(neither, monday.AddHours(18), 61, alan);
                var rejoined = Call(group, monday.AddHours(23), 45, ada, ada);

                db.CallFeedback.Add(new CallFeedback { CallID = everyone.ID, UserID = grace.ID, Rating = "good", Text = "synthetic" });
                db.CallFeedback.Add(new CallFeedback { CallID = everyone.ID, UserID = alan.ID, Rating = "good", Text = "synthetic" });
                db.CallFeedback.Add(new CallFeedback { CallID = everyone.ID, UserID = ada.ID, Rating = " ", Text = "synthetic" });
                db.CallFailures.Add(new CallFailureReasonLookup { CallID = everyone.ID, Reason = "MediaTimeout", Stage = "midcall" });
                db.CallFailures.Add(new CallFailureReasonLookup { CallID = rejoined.ID, Reason = null, Stage = "callSetup" });
                db.SaveChanges();
            }

            var privileged = await NewStore().GetMeetingsAsync(window);
            Assert.AreEqual(11, privileged.Queries.Count, "A See PII reader's section runs the queries it always ran.");
            Assert.IsNull(privileged.People);

            var meetings = await NewStore().GetMeetingsAsync(window.WithDirectoryPopulation());
            CollectionAssert.AreEqual(new string[0], meetings.Queries.Where(q => q.Error != null).Select(q => q.Key + ": " + q.Error).ToArray());
            Assert.AreEqual(4L, meetings.Kpis.Calls);

            void Expect(TeamsMeetings of, string kind, string figures) =>
                Assert.AreEqual(figures, string.Join(", ", figures.Split(new[] { ", " }, StringSplitOptions.None)
                    .Select(f => f.Substring(0, f.LastIndexOf(' '))).Select(key => key + " " + of.People.Behind(kind, key, true))), kind);

            Expect(meetings, TeamsCallPeople.Cell, "8 4, 131 2, 18 1, 23 1");
            Expect(meetings, TeamsCallPeople.Size, "3-5 4, 2 2, 1 1");
            Expect(meetings, TeamsCallPeople.Duration, "5-15 4, <5 2, 30-60 1, 60-120 1");
            Expect(meetings, TeamsCallPeople.Period, "early 4, late-morning 2, evening 1, night 1");
            Expect(meetings, TeamsCallPeople.Type, "group 4, peer 2, other 1");
            Expect(meetings, TeamsCallPeople.When,
                "outOfHours 3, inHours 4, weekend 2, weekday 4, weekdayOutOfHours 2, outOfHoursBeforeNight 3");
            Expect(meetings, TeamsCallPeople.Feedback, " 3");
            Expect(meetings, TeamsCallPeople.Rating, "good 2, (none) 1");
            Expect(meetings, TeamsCallPeople.Failure, " 4");
            Expect(meetings, TeamsCallPeople.FailureReason, "MediaTimeout 4, (not stated) 1");
            Expect(meetings, TeamsCallPeople.FailureStage, "midcall 4, callSetup 1");

            // Every figure the store groups has a counted key, so none is withheld only because the two were grouped apart.
            CollectionAssert.AreEquivalent(new[] { 4, 2, 1, 1 }, meetings.Heatmap.Select(c => meetings.People.Behind(c)).ToArray());
            foreach (var row in meetings.SizeDistribution.Where(b => b.Count > 0)) Assert.IsTrue("3-5 2 1".Split(' ').Contains(row.Key), row.Key);

            // A reader scoped to one person: the size still counts every session, the people only that one.
            var scoped = await NewStore().GetMeetingsAsync(window
                .WithUserScope(ReportUserScope.ForUsers(new[] { await FindUserIdAsync("katherine@contoso.com") })).WithDirectoryPopulation());
            Expect(scoped, TeamsCallPeople.Size, "3-5 1");
            Expect(scoped, TeamsCallPeople.When, "inHours 1");

            var overview = await NewStore().GetOverviewAsync(window.WithDirectoryPopulation(), new TeamsExplorerSources { Calls = true });
            Assert.AreEqual(4, overview.CallAttendees);
            Assert.AreEqual(4L, overview.Kpis.Calls);
            Assert.AreEqual("3 4 3 1", string.Join(" ", overview.CallFinding.OutOfHoursAttendees, overview.CallFinding.InHoursAttendees,
                overview.CallFinding.OutOfHoursBeforeNightAttendees, overview.CallFinding.Organisers));
        }

        [TestMethod]
        public async Task AttendeePresenceDetectsLateJoining()
        {
            var meetings = await NewStore().GetMeetingsAsync(NewQuery());

            // Sessions: 60/60, 30/60 and 15/15 -> mean 0.8333 -> 83.3%.
            Assert.AreEqual(83.333, meetings.Kpis.AttendeeEngagementPct, 0.01);
        }

        [TestMethod]
        public async Task CallQualityReportsWhatLittleTheSourceActuallyCarries()
        {
            var meetings = await NewStore().GetMeetingsAsync(NewQuery());

            Assert.AreEqual(1, meetings.Quality.FeedbackCount);
            Assert.AreEqual(1, meetings.Quality.FailureCount);
            Assert.AreEqual("poor", meetings.Quality.Ratings.Single().Label);
            Assert.AreEqual("MediaTimeout", meetings.Quality.FailureReasons.Single().Label);
        }

        [TestMethod]
        public async Task GovernanceFindingsSeparateUnmeasuredTeamsFromSilentOnes()
        {
            var collaboration = await NewStore().GetCollaborationAsync(NewQuery());

            Assert.AreEqual(3, collaboration.Kpis.TotalTeams);
            Assert.AreEqual(2, collaboration.Kpis.AuthorisedTeams);
            Assert.AreEqual(1, collaboration.Kpis.ActiveTeams);
            Assert.AreEqual(2, collaboration.Kpis.OwnerlessTeams);
            Assert.AreEqual(1, collaboration.Kpis.Reactions);
            Assert.AreEqual(1, collaboration.Kpis.ReactingPeople, "The privacy floor asks how many people reacted.");

            var dormant = collaboration.DormantTeams.Select(t => t.Name).ToList();
            CollectionAssert.Contains(dormant, "Contoso Dormant");
            CollectionAssert.DoesNotContain(
                dormant,
                "Contoso Unauthorised",
                "An unauthorised team is unmeasured, not dormant - listing it would send an admin to archive a busy team.");
        }

        [TestMethod]
        public async Task TeamMembershipUsesTheLatestSnapshotNotTheWholeHistory()
        {
            var collaboration = await NewStore().GetCollaborationAsync(NewQuery());

            var busy = collaboration.Teams.Single(t => t.Name == GreekTeamName);

            // Two members on the latest snapshot date; the older row for the same person must not add
            // a third.
            Assert.AreEqual(2, busy.Members);
            Assert.AreEqual(1, busy.Owners);
            Assert.IsTrue(busy.Authorised);
        }

        [TestMethod]
        public async Task NonLatinTeamAndKeywordNamesSurviveTheQueryPath()
        {
            var store = NewStore();

            var collaboration = await store.GetCollaborationAsync(NewQuery());
            Assert.IsTrue(
                collaboration.Teams.Any(t => t.Name == GreekTeamName),
                "A Greek team name must survive the nvarchar column and the query unchanged.");

            var conversations = await store.GetConversationsAsync(NewQuery(), true);
            Assert.IsTrue(
                conversations.Keywords.Any(k => k.Name == "\u03B1\u03BD\u03AC\u03BB\u03C5\u03C3\u03B7"),
                "A Greek key phrase must survive unchanged.");
        }

        [TestMethod]
        public async Task EverySentimentAggregateWeightsScoredMessagesWithoutDroppingActivity()
        {
            var store = NewStore();
            var conversations = await store.GetConversationsAsync(NewQuery(), true);
            var team = conversations.SentimentByTeam.Single();
            var channel = conversations.SentimentByChannel.Single();

            Assert.AreEqual(0.25, team.Sentiment, 0.0001);
            Assert.AreEqual(0.25, channel.Sentiment, 0.0001);
            Assert.AreEqual(390, team.Messages);
            Assert.AreEqual(390, channel.Messages);
            Assert.AreEqual(2, conversations.ScoredChannelDays);

            var trend = conversations.SentimentTrend;
            Assert.AreEqual(2, trend.Count);
            Assert.IsNull(trend[0].Sentiment, "A week with only legacy scores has no usable sentiment.");
            Assert.AreEqual(200, trend[0].Messages);
            Assert.AreEqual(0.25, trend[1].Sentiment.Value, 0.0001);
            Assert.AreEqual(190, trend[1].Messages);
            Assert.AreEqual(0, trend[0].Members, "No team was scored that week.");
            Assert.AreEqual(2, trend[1].Members, "The privacy floor asks how large the largest team scored that week is.");

            var collaboration = await store.GetCollaborationAsync(NewQuery());
            var teamLeaderboard = collaboration.Teams.Single(t => t.Name == GreekTeamName);
            var channelLeaderboard = collaboration.Channels.Single(c => c.TeamName == GreekTeamName);
            Assert.AreEqual(0.25, teamLeaderboard.Sentiment.Value, 0.0001);
            Assert.AreEqual(0.25, channelLeaderboard.Sentiment.Value, 0.0001);
            Assert.AreEqual(390, teamLeaderboard.Messages);
            Assert.AreEqual(390, channelLeaderboard.Messages);
        }

        [TestMethod]
        public async Task PeopleAreRankedAndTheirSegmentIsResolved()
        {
            var people = await NewStore().GetPeopleAsync(NewQuery());

            Assert.AreEqual(2, people.Champions.Count, "Only users with at least one active day are ranked.");

            var top = people.Champions.First();
            Assert.AreEqual("ada@contoso.com", top.UserPrincipalName);
            Assert.AreEqual("Engineering", top.Department);
            Assert.AreEqual(2, top.ActiveDays);
            Assert.AreEqual(20, top.ChannelMessages);
            Assert.AreEqual(1, top.CallsHosted);
            Assert.IsFalse(string.IsNullOrWhiteSpace(top.Segment));

            // Alan holds a Teams licence and did nothing, but only two days of this 28-day window have a report
            // imported: he could have been active on any of the other 26, so he must not be called dormant.
            Assert.AreEqual(0, people.Dormant.Count,
                "A licensed person with no usage row is dormant only when every day of the window was imported.");
            Assert.IsFalse(people.Dormancy.Known);
            Assert.AreEqual(TeamsDormancy.IncompleteImport, people.Dormancy.Reason);
            Assert.AreEqual(2, people.Dormancy.ImportedDays);
            Assert.AreEqual(28, people.Dormancy.ExpectedDays);
            Assert.AreEqual(3, people.Dormancy.TeamsLicensedUsers);
        }

        [TestMethod]
        public async Task ObfuscationIsNotClaimedWhenNamesLookLikeRealAddresses()
        {
            var people = await NewStore().GetPeopleAsync(NewQuery());

            Assert.IsFalse(people.NamesObfuscated,
                "Every seeded user has an address-shaped name, so the anonymisation probe must not fire.");
        }

        [TestMethod]
        public async Task DeviceMixCountsAUserOncePerPlatform()
        {
            var adoption = await NewStore().GetAdoptionAsync(NewQuery());

            var windows = adoption.Devices.Single(d => d.Platform == "Windows");
            var mobile = adoption.Devices.Single(d => d.Platform == "Mobile (any)");

            Assert.AreEqual(1, windows.Users);
            Assert.AreEqual(1, mobile.Users, "The iOS user must be counted once in the mobile roll-up.");
        }

        [TestMethod]
        public async Task LifecycleSplitsTheWindowInHalf()
        {
            var adoption = await NewStore().GetAdoptionAsync(NewQuery());

            // All the seeded activity is in the second half of a 28-day window, so both active users
            // read as newly active rather than returning.
            Assert.AreEqual(2, adoption.Lifecycle.NewUsers);
            Assert.AreEqual(0, adoption.Lifecycle.ReturningUsers);
            Assert.AreEqual(0, adoption.Lifecycle.LapsedUsers);
        }

        /// <summary>
        /// Under a restricted scope - the administrator's global filter, or a reader's own - every section
        /// must still execute, the figures about people must narrow, and the team-level figures, which are
        /// tenant-wide by design, must not claim to be narrowed. The markers' SQL exists only under a scope,
        /// so this is the one test that runs it.
        /// </summary>
        [TestMethod]
        public async Task UnderARestrictedScope_EverySectionRunsAndNarrowsThePeopleFigures()
        {
            var ada = await FindUserIdAsync("ada@contoso.com");
            var store = NewStore();
            var query = NewQuery().WithUserScope(ReportUserScope.ForUsers(new[] { ada }));

            var overview = await store.GetOverviewAsync(query, new TeamsExplorerSources());
            var meetings = await store.GetMeetingsAsync(query);
            var collaboration = await store.GetCollaborationAsync(query);
            var sections = new TeamsExplorerSection[]
            {
                overview,
                await store.GetAdoptionAsync(query),
                meetings,
                collaboration,
                await store.GetConversationsAsync(query, true),
                await store.GetPeopleAsync(query),
            };

            var failed = sections.SelectMany(s => s.Queries).Where(q => q.Error != null).ToList();
            Assert.AreEqual(0, failed.Count, string.Join(" | ", failed.Select(q => $"{q.Key}: {q.Error}")));

            Assert.AreEqual(1, overview.Kpis.ActiveUsers);
            Assert.AreEqual(1, overview.Kpis.KnownUsers, "Reach is measured against the people in scope.");

            // Ada organised the group call. Grace's late-night one-to-one is outside the scope, and so is
            // Grace as an attendee of Ada's call.
            Assert.AreEqual(1, meetings.Kpis.Calls);
            Assert.AreEqual(1, meetings.Kpis.GroupCalls);
            Assert.AreEqual(0, meetings.Kpis.PeerToPeerCalls);
            Assert.AreEqual(1, meetings.Kpis.Attendees);

            // Attendee-hours and presence are about the people attending, so Grace's late half-hour in Ada's
            // call counts in neither. The call's size still includes her: it was a two-person meeting.
            Assert.AreEqual(1.0, meetings.Kpis.AttendeeHours, 0.001);
            Assert.AreEqual(100.0, meetings.Kpis.AttendeeEngagementPct, 0.01);
            Assert.AreEqual(2.0, meetings.Kpis.MeanAttendees, 0.001);

            Assert.IsTrue(overview.Queries.Any(q => q.Sql.Contains("DECLARE @scopeUsers")));
            Assert.IsFalse(
                collaboration.Queries.Any(q => q.Sql.Contains("DECLARE @scopeUsers")),
                "Team-level figures are tenant-wide by design and must not claim to be narrowed.");
        }

        private static async Task<int> FindUserIdAsync(string upn)
        {
            using (var connection = new SqlConnection(_database.ConnectionString))
            using (var command = connection.CreateCommand())
            {
                await connection.OpenAsync();
                command.CommandText = "SELECT id FROM dbo.users WHERE user_name = @upn";
                command.Parameters.Add(new SqlParameter("@upn", upn));
                return Convert.ToInt32(await command.ExecuteScalarAsync());
            }
        }

        #endregion
    }
}

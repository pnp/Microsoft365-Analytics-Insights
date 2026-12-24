using Common.Entities.Localisation;
using Common.Entities.Xlsx;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Common.Entities.TeamsExplorer
{
    /// <summary>Writes only the displayed columns of an already reader-projected tab, never the cached source or its diagnostics.</summary>
    public sealed class TeamsExplorerWorkbook
    {
        private readonly XlsxWriter _book;
        private readonly XlsxSheet _summary;
        private readonly PortalCatalog _text;
        private readonly bool _seePii;

        public static byte[] Build(TeamsExplorerSection visible, TeamsExplorerQuery query, PortalLanguage language, bool seePii)
        {
            using (var book = new XlsxWriter())
            {
                var report = new TeamsExplorerWorkbook(book, language, seePii);
                report.Scope(visible, query);
                switch (visible)
                {
                    case TeamsOverview overview: report.Overview(overview); break;
                    case TeamsAdoption adoption: report.Adoption(adoption, query.GroupBy); break;
                    case TeamsMeetings meetings: report.Meetings(meetings); break;
                    case TeamsCollaboration collaboration: report.Collaboration(collaboration); break;
                    case TeamsConversations conversations: report.Conversations(conversations); break;
                    case TeamsPeople people: report.People(people); break;
                    default: throw new ArgumentException("Unknown Teams tab.", nameof(visible));
                }
                return book.ToArray();
            }
        }

        private TeamsExplorerWorkbook(XlsxWriter book, PortalLanguage language, bool seePii)
        {
            _book = book;
            _text = PortalCatalog.For("teamsExplorer", language);
            _seePii = seePii;
            _summary = book.AddSheet(T("excel.summary")).SetColumnWidths(42, 90);
            _summary.AddTitle(T("page.title"));
            _summary.AddHeaderRow(T("excel.metric"), T("excel.value"));
            _summary.FreezeTopRows(2);
        }

        private string T(string key) => _text.Text("teamsExplorer." + key);
        private string Label(string key, string fallback) => _text.Has("teamsExplorer." + key) ? T(key) : fallback;
        private string Segment(string key) => Label("segment." + key + ".label", key);
        private object Figure(object value) => value ?? T("privacy.withheldHint");
        private static double? Rounded(double? value, int decimals = 1) =>
            value.HasValue ? Math.Round(value.Value, decimals, MidpointRounding.AwayFromZero) : (double?)null;
        private static double? Hours(double? value) => Rounded(value, value >= 100 ? 0 : 1);
        private object Percent(double? value) => value.HasValue ? (object)XlsxCell.Percent(Rounded(value).Value / 100) : Figure(null);
        private void Metric(string key, object value) => _summary.AddRow(T(key), Figure(value));

        private void Scope(TeamsExplorerSection tab, TeamsExplorerQuery query)
        {
            var window = tab.Window ?? TeamsExplorerWindow.From(query);
            Metric("page.reportingPeriodAria", window.Days);
            Metric("excel.from", window.FromUtc);
            Metric("excel.to", window.ToUtc);
            if (tab is TeamsOverview || tab is TeamsAdoption || tab is TeamsPeople)
            {
                Metric("excel.usageFrom", window.UsageFromUtc);
                Metric("excel.usageTo", window.UsageToUtc);
            }
            var global = PortalCatalog.For("globalFilter", _text.Language);
            _summary.AddRow(global.Text("globalFilter.print.heading"), XlsxCell.Wrapped(query.UserScope.IsRestricted
                ? T("excel.filtered") + " " + global.Text("globalFilter.note.teams")
                : T("excel.unfiltered")));
            if (!_seePii) Metric("excel.privacy", XlsxCell.Wrapped(T("excel.limits")));
        }

        private string AllSmall(string key, int? minimum, bool suppressed) =>
            suppressed && minimum.HasValue
                ? _text.Text("teamsExplorer." + key, ("count", minimum.Value.ToString(_text.Culture)))
                : null;

        private void Table<TRow>(string title, IEnumerable<TRow> rows, Func<TRow, object[]> cells, params string[] columns) =>
            Table(title, rows, null, cells, columns);

        private void Table<TRow>(string title, IEnumerable<TRow> rows, string emptyMessage, Func<TRow, object[]> cells, params string[] columns)
        {
            var label = T(title);
            var sheet = _book.AddSheet(label).SetColumnWidths(columns.Select((_, i) => i == 0 ? 42d : 28d).ToArray());
            sheet.AddTitle(label);
            sheet.AddHeaderRow(columns.Select(T).ToArray());
            sheet.FreezeTopRows(2);
            foreach (var row in rows) sheet.AddRow(cells(row));
            if (sheet.CurrentRow > 2) sheet.AddAutoFilter(2, sheet.CurrentRow, 1, columns.Length);
            else sheet.AddRow(XlsxCell.Wrapped(emptyMessage ?? T("excel.empty")));
        }

        private void Dormancy(TeamsDormancy dormancy)
        {
            if (dormancy?.Reason == null) return;
            Metric("people.dormant.title", XlsxCell.Wrapped(_text.Text("teamsExplorer.dormancy." + dormancy.Reason,
                ("imported", dormancy.ImportedDays.ToString(_text.Culture)), ("expected", dormancy.ExpectedDays.ToString(_text.Culture)))));
        }

        private void Overview(TeamsOverview tab)
        {
            Metric("page.sectionsAria", T("page.tab.overview"));
            var k = tab.Kpis;
            foreach (var finding in tab.Judgements) Finding(finding, k);
            Metric("overview.kpi.teamsReach.label", Percent(k.ReachPct));
            Metric("overview.series.activeUsers", k.ActiveUsers);
            Metric("excel.directory", k.KnownUsers);
            Metric("overview.kpi.openCollaboration.label", Percent(k.OpenCollaborationPct));
            Metric("overview.kpi.meetingsPerActiveUser.label", Rounded(k.MeetingsPerActiveUser));
            Metric("overview.series.meetingsAttended", k.MeetingsAttended);
            Metric("overview.kpi.audioHours.label", Hours(k.AudioHours));
            Metric("excel.video", Percent(k.VideoSharePct));
            Metric("excel.screen", Percent(k.ScreenShareSharePct));
            Metric("overview.kpi.callsRecorded.label", k.Calls == null && _seePii ? (object)T("shared.callFiguresUnavailable") : k.Calls);
            Metric("overview.kpi.activeTeams.label", k.ActiveTeams);
            Metric("collaboration.kpi.teams.label", k.TotalTeams);
            Metric("collaboration.kpi.activeChannels.label", k.ActiveChannels);
            Metric("column.channels", k.TotalChannels);
            Dormancy(tab.Dormancy);
            if (tab.Dormancy?.Reason != null && tab.Dormancy.UnmeasuredUsers != 0)
            {
                var unmeasured = tab.Dormancy.UnmeasuredUsers;
                var key = unmeasured.HasValue ? "unmeasured" : "unmeasuredWithheld";
                Metric("overview.engagementMix.title", XlsxCell.Wrapped(_text.Text("teamsExplorer.dormancy." + key,
                    ("count", CountText(unmeasured ?? tab.MinimumGroupSize.Value)))));
            }
            Table("overview.whatPeopleAreDoing.title", tab.Trend, p => new object[] { p.WeekStart, Figure(p.ActiveUsers),
                Figure(p.ChannelMessages), Figure(p.PrivateMessages), Figure(p.MeetingsAttended) },
                "excel.week", "overview.series.activeUsers", "overview.series.channelMessages",
                "overview.series.privateChatMessages", "overview.series.meetingsAttended");
            Table("overview.engagementMix.title", tab.SegmentMix, s => new[] { Segment(s.Segment), Figure(s.Users) },
                "column.segment", "page.tab.people");
        }

        private string CountText(int value) =>
            value.ToString(_text.Language == PortalLanguage.Spanish && value < 10000 ? "0" : "#,0", _text.Culture);

        private void Finding(TeamsJudgement finding, TeamsOverviewKpis k)
        {
            string Share(double value) => Rounded(value).Value.ToString("0.#", _text.Culture) + "%";
            var prefix = "teamsExplorer.judgement." + finding.Key + ".";
            var detail = "detail";
            (string Name, string Value)[] values;
            switch (finding.Key)
            {
                case "reach" when k.ReachPct.HasValue && k.ActiveUsers.HasValue && k.KnownUsers.HasValue:
                    var reach = k.ReachPct.Value;
                    var band = reach < TeamsExplorerScoring.NeedsAttentionUpperPct ? "needsAttention"
                        : reach < TeamsExplorerScoring.ProgressingUpperPct ? "progressing" : "healthy";
                    values = new[] { ("reach", Share(reach)), ("active", CountText(k.ActiveUsers.Value)),
                        ("known", CountText(k.KnownUsers.Value)), ("band", T("judgement.reach.band." + band).ToLower(_text.Culture)) };
                    break;
                case "open-collaboration" when k.OpenCollaborationPct.HasValue:
                    values = new[] { ("share", Share(k.OpenCollaborationPct.Value)) };
                    detail += finding.Tone == "warning" ? ".warning" : ".neutral";
                    break;
                case "after-hours" when k.Calls.HasValue && finding.SharePct.HasValue:
                case "organiser-concentration" when k.Calls.HasValue && finding.SharePct.HasValue:
                    values = new[] { ("share", Share(finding.SharePct.Value)) };
                    break;
                case "meeting-load" when k.Calls.HasValue && k.MeetingsPerActiveUser.HasValue:
                    values = new[] { ("meetingsPerActiveUser", Rounded(k.MeetingsPerActiveUser).Value.ToString("0.0", _text.Culture)) };
                    break;
                case "ownerless-teams" when finding.OwnerlessTeams.HasValue:
                    values = new[] { ("ownerless", CountText(finding.OwnerlessTeams.Value)), ("total", CountText(k.TotalTeams)) };
                    break;
                case "team-sprawl":
                    values = new[] { ("active", CountText(k.ActiveTeams)), ("total", CountText(k.TotalTeams)),
                        ("share", Share(TeamsExplorerScoring.Percentage(k.ActiveTeams, k.TotalTeams))),
                        ("dormant", CountText(k.TotalTeams - k.ActiveTeams)) };
                    detail += finding.Tone == "warning" ? ".warning" : ".good";
                    break;
                default: return;
            }
            _summary.AddRow(XlsxCell.Wrapped(_text.Text(prefix + "headline", values)), XlsxCell.Wrapped(_text.Text(prefix + detail, values)));
        }

        private void Adoption(TeamsAdoption tab, string groupBy)
        {
            Metric("page.sectionsAria", T("page.tab.adoption"));
            var group = "adoption.group." + groupBy;
            Metric("adoption.groupBy", T(group));
            Metric("adoption.kpi.averageDailyUsers.label", Rounded(tab.Rhythm.MeanDailyActiveUsers));
            Metric("adoption.kpi.weeklyActiveUsers.label", tab.Rhythm.WeeklyActiveUsers);
            Metric("adoption.kpi.monthlyActiveUsers.label", tab.Rhythm.MonthlyActiveUsers);
            Metric("adoption.kpi.stickiness.label", Percent(tab.Rhythm.StickinessPct));
            Metric("adoption.kpi.newlyActive.label", tab.Lifecycle.NewUsers);
            Metric("adoption.kpi.lapsed.label", tab.Lifecycle.LapsedUsers);
            Table("adoption.engagementOverTime.title", tab.SegmentTrend,
                p => new[] { (object)p.WeekStart, Figure(p.Power), Figure(p.Regular), Figure(p.Light) },
                "excel.week", "adoption.segment.power", "adoption.segment.regular", "adoption.segment.light");
            Table("page.tab.adoption", tab.Breakdown, AllSmall("adoption.reachBy.allGroupsSmall", tab.MinimumGroupSize, tab.OtherGroups > 0),
                r => new object[] { r.Other ? T("excel.combined") : GroupName(r.Name), r.ActiveUsers, Percent(r.ReachPct) },
                group, "overview.series.activeUsers", "overview.kpi.teamsReach.label");
            Table("adoption.devices.title", tab.Devices, d => new[] {
                Label("adoption.devices.platform." + d.PlatformKey, d.Platform), Figure(d.Users) }, "excel.platform", "page.tab.people");
        }

        private void Meetings(TeamsMeetings tab)
        {
            Metric("page.sectionsAria", T("page.tab.meetings"));
            var k = tab.Kpis;
            if (k != null)
            {
                Metric("meetings.kpi.calls.label", k.Calls);
                Metric("excel.groupCalls", k.GroupCalls);
                Metric("excel.peerCalls", k.PeerToPeerCalls);
                Metric("meetings.kpi.attendeeHours.label", Hours(k.AttendeeHours));
                Metric("excel.callHours", Hours(k.CallHours));
                Metric("meetings.kpi.averageAttendees.label", Rounded(k.MeanAttendees));
                Metric("excel.duration", Rounded(k.MeanDurationMinutes));
                Metric("meetings.kpi.outOfHours.label", Percent(k.AfterHoursPct));
                Metric("excel.weekend", Percent(k.WeekendPct));
                Metric("meetings.kpi.organiserConcentration.label", Percent(k.OrganiserConcentrationPct));
                Metric("meetings.kpi.attendeePresence.label", Percent(k.AttendeeEngagementPct));
            }
            Table("meetings.meetingVolume.title", tab.Trend,
                p => new object[] { p.WeekStart, Figure(p.Calls), Figure(p.Attendees), Figure(p.Minutes) },
                "excel.week", "meetings.series.calls", "meetings.series.distinctAttendees", "meetings.series.meetingMinutes");
            Table("meetings.whenMeetingsHappen.title", tab.Heatmap, tab.WithheldCells > 0 ? T("privacy.withheldHint") : null, c => new object[] {
                _text.Culture.DateTimeFormat.GetDayName((DayOfWeek)((c.DayOfWeek + 1) % 7)), c.Hour, c.Calls },
                "excel.day", "excel.hour", "meetings.series.calls");
            var allSmall = AllSmall("meetings.buckets.allSmall", tab.MinimumGroupSize, k?.Calls > 0);
            Buckets("meetings.meetingSize.title", tab.SizeDistribution, "meetingSize", allSmall);
            Buckets("meetings.meetingLength.title", tab.DurationDistribution, "meetingDuration", allSmall);
            Buckets("meetings.timeOfDay.title", tab.PeriodOfDay, "meetingPeriod", allSmall);
            Buckets("meetings.modalities.title", tab.ModalityMix, "modality",
                AllSmall("meetings.modalities.allSmall", tab.MinimumGroupSize, tab.OtherModalities > 0));
            if (_seePii)
            {
                Counts("meetings.topOrganisers.title", tab.TopOrganisers, "column.user", "meetings.valueLabel.meetings");
                Counts("meetings.topAttendees.title", tab.TopAttendees, "column.user", "meetings.valueLabel.meetings");
            }
            var quality = tab.Quality;
            if (quality == null) return;
            Metric("excel.feedback", quality.FeedbackCount);
            Metric("meetings.callExperience.column.failures", quality.FailureCount);
            if (quality.FeedbackCount > 0) Buckets("meetings.callExperience.title", quality.Ratings, "quality", allSmall);
            if (quality.FailureCount > 0)
                Table("meetings.callExperience.column.failures", quality.FailureReasons, allSmall, r => new object[] {
                    r.Other ? T("excel.combined") : r.Label == "(not stated)" ? Placeholder("notStated") : r.Label,
                    r.Count, Percent(r.SharePct) },
                    "meetings.callExperience.column.reason", "meetings.callExperience.column.failures", "meetings.callExperience.column.share");
        }

        private void Buckets(string title, IEnumerable<TeamsBucketRow> rows, string kind, string emptyMessage)
        {
            Table(title, rows, emptyMessage, row =>
            {
                var code = row.Key;
                var key = kind == "modality" || kind == "quality"
                    ? "code." + kind + "." + (code == "(none)" ? "none" : code)
                    : "bucket." + kind + "." + (code == "late-morning" ? "lateMorning" : code) + ".label";
                return new object[] { row.Other ? T("excel.combined") : Label(key, row.Label ?? code), row.Count };
            }, "excel.category", "meetings.valueLabel.count");
        }

        private void Collaboration(TeamsCollaboration tab)
        {
            Metric("page.sectionsAria", T("page.tab.collaboration"));
            var k = tab.Kpis;
            Metric("collaboration.kpi.teams.label", k.TotalTeams);
            Metric("excel.authorised", k.AuthorisedTeams);
            Metric("collaboration.kpi.activeTeams.label", k.ActiveTeams);
            Metric("collaboration.dormant.title", k.DormantTeams);
            Metric("collaboration.kpi.ownerlessTeams.label", k.OwnerlessTeams);
            Metric("collaboration.kpi.activeChannels.label", k.ActiveChannels);
            Metric("column.channels", k.TotalChannels);
            Metric("overview.series.channelMessages", k.ChannelMessages);
            Metric("collaboration.kpi.reactions.label", k.Reactions);
            Table("collaboration.teamLeaderboard.title", tab.Teams, tab.WithheldTeams > 0 ? T("privacy.withheldHint") : null, r => new object[] {
                r.Name, r.Members, r.Owners, r.Channels, r.Tabs, r.Messages, Figure(r.ReactionsWithheld ? null : r.Reactions),
                r.ActiveDays, Rounded(r.Sentiment, 2), r.Authorised ? null : T("collaboration.badge.notMeasured") },
                "column.team", "column.members", "column.owners", "column.channels", "column.tabs", "column.messages",
                "column.reactions", "column.activeDays", "column.sentiment", "excel.note");
            Table("collaboration.channelLeaderboard.title", tab.Channels, tab.WithheldChannels > 0 ? T("privacy.withheldHint") : null, r => new object[] {
                r.Name, r.TeamName, r.Messages, Figure(r.ReactionsWithheld ? null : r.ReactingUsers),
                Figure(r.ReactionsWithheld ? null : r.Reactions), r.Tabs, r.ActiveDays, Rounded(r.Sentiment, 2) },
                "column.channel", "column.team", "column.messages", "column.peopleReacting", "column.reactions",
                "column.tabs", "column.activeDays", "column.sentiment");
            Counts("collaboration.ownerless.title", tab.OwnerlessTeams, "column.team", "column.daysSinceDiscovered");
            Counts("collaboration.dormant.title", tab.DormantTeams, "column.team", "column.channels");
            if (!tab.TabUsageWithheld) Counts("collaboration.appsTabs.title", tab.TabUsage, "column.tabs", "column.channels");
            Table("collaboration.reactionsUsed.title", tab.ReactionMix,
                AllSmall("collaboration.reactionsUsed.allSmall", tab.MinimumGroupSize, tab.OtherReactions > 0), r => new object[] {
                r.Other ? T("excel.combined") : r.Label == "(unknown)" ? Placeholder("unknown") : r.Label, r.Count },
                "excel.category", "column.reactions");
            Table("collaboration.membership.title", tab.MembershipTrend, r => new object[] { r.WeekStart, r.ActiveUsers },
                "excel.week", "collaboration.series.membersSeen");
        }

        private void Conversations(TeamsConversations tab)
        {
            Metric("page.sectionsAria", T("page.tab.conversations"));
            Metric("excel.scored", tab.ScoredChannelDays);
            Metric("column.sentiment", XlsxCell.Wrapped(PortalCatalog.For("common", _text.Language).Text("common.sentiment.scaleNote")));
            if (!tab.KeywordsWithheld) Counts("conversations.keywords.title", tab.Keywords, "excel.phrase", "valueLabel.mentions");
            if (!tab.LanguagesWithheld) Counts("conversations.languages.title", tab.Languages, "excel.language", "valueLabel.channelDays");
            Table("conversations.sentimentOverTime.title", tab.SentimentTrend,
                r => new object[] { r.WeekStart, r.Withheld ? Figure(null) : r.Sentiment }, "excel.week", "column.sentiment");
            Table("conversations.sentimentByTeam.title", tab.SentimentByTeam, tab.WithheldSentimentTeams > 0 ? T("privacy.withheldHint") : null,
                r => new object[] { r.Name, r.Messages, Rounded(r.Sentiment, 2) }, "column.team", "column.messages", "column.sentiment");
            Table("conversations.sentimentByChannel.title", tab.SentimentByChannel, tab.WithheldSentimentChannels > 0 ? T("privacy.withheldHint") : null,
                r => new object[] { r.Name, r.Messages, Rounded(r.Sentiment, 2) }, "column.channel", "column.messages", "column.sentiment");
        }

        private void Counts(string title, IEnumerable<TeamsNamedCountRow> rows, string name, string count) =>
            Table(title, rows, r => new object[] { r.Name, r.Count }, name, count);

        private string Placeholder(string key) => PortalCatalog.For("common", _text.Language).Text("common.serverPlaceholder." + key);
        private string GroupName(string name) => name == "(not set)" ? Placeholder("notSet") : name;

        private void People(TeamsPeople tab)
        {
            Metric("page.sectionsAria", T("page.tab.people"));
            Table("people.championDepartments.title", tab.ChampionsByDepartment,
                AllSmall("people.championDepartments.allSmall", tab.MinimumGroupSize, tab.OtherChampionDepartments > 0),
                r => new object[] { r.Other ? T("excel.combined") : GroupName(r.Name), r.Count },
                "column.department", "people.valueLabel.powerUsers");
            if (!_seePii) return;
            Metric("excel.privacy", XlsxCell.Wrapped(T("people.privacyNotice")));
            if (tab.NamesObfuscated)
                Metric("excel.note", XlsxCell.Wrapped(_text.Text("teamsExplorer.people.namesObfuscated",
                    ("reports", T("people.namesObfuscated.reports")), ("setting", T("people.namesObfuscated.setting")))));
            Dormancy(tab.Dormancy);
            PeopleList("people.champions.title", tab.Champions);
            PeopleList("people.dormant.title", tab.Dormant);
        }

        private void PeopleList(string title, IEnumerable<TeamsPersonRow> rows) =>
            Table(title, rows, p => new object[] { p.UserPrincipalName, p.Department, Segment(p.Segment), p.ActiveDays,
                p.ChannelMessages, p.PrivateMessages, p.MeetingsOrganised, p.MeetingsAttended, p.CallsHosted, p.CallsAttended, p.LastActivity },
                "column.user", "column.department", "column.segment", "column.activeDays", "overview.series.channelMessages",
                "column.privateChat", "column.organised", "column.attended", "column.callsHosted", "column.callsJoined", "column.lastSeen");
    }
}

using Common.Entities.CopilotAdoption;
using Common.Entities.State;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;

namespace Tests.UnitTests
{
    [TestClass]
    public class CopilotMeetingWorkloadTests
    {
        private static readonly DateTime Start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        [TestMethod]
        public void Scope_RebuildsBothAxesAndDoesNotMutateTheCachedTenant()
        {
            var service = new CopilotAdoptionService(CopilotAdoptionOptions.Default);
            var analysis = new CopilotAdoptionAnalysis
            {
                LicensedUsers = Enumerable.Range(1, 4).Select(id => new LicensedUserAdoptionRow
                {
                    UserId = id,
                    EmailDomain = id <= 2 ? "contoso.com" : "fabrikam.example",
                }).ToList(),
                MeetingWorkload = Window(
                    new MeetingWorkloadRow { UserId = 1, Organiser = true, HasMeetingContext = true, RecurringOrganised = 8 },
                    new MeetingWorkloadRow { UserId = 2, OneTimeAttended = 6 },
                    new MeetingWorkloadRow { UserId = 3, Organiser = true, HasMeetingContext = true, RecurringOrganised = 4 },
                    new MeetingWorkloadRow { UserId = 4, HasMeetingContext = true, OneTimeAttended = 7 },
                    new MeetingWorkloadRow { UserId = 5, Organiser = true, HasMeetingContext = true, RecurringOrganised = 99 }),
            };
            service.FinaliseSummary(analysis);
            var scoped = CopilotAdoptionScopeFilter.Apply(analysis,
                CopilotAdoptionScope.ForEmailDomain("contoso.com"), service.FinaliseSummary);

            var organisers = scoped.Summary.MeetingWorkload.Cohorts.Single(c => c.Kind == "organisers");
            Assert.AreEqual(1, organisers.People);
            Assert.AreEqual(1, organisers.ObservedPeople);
            Assert.AreEqual(8L, organisers.Profile["recurringOrganised"]);
            var attendees = scoped.Summary.MeetingWorkload.Cohorts.Single(c => c.Kind == "attendees");
            Assert.AreEqual(1, attendees.People);
            Assert.IsNull(attendees.ObservedPeople, "No retained evidence cannot be promoted to zero use.");
            Assert.IsNull(attendees.Profile["recurringAttended"], "Omitted/default-zero fields are not proof of no activity.");
            Assert.AreEqual(12L, analysis.Summary.MeetingWorkload.Cohorts[0].Profile["recurringOrganised"]);
        }

        [TestMethod]
        public void ExactTeamsWindow_IsRequiredForComparison_AndEmptyIsDistinctFromUnknown()
        {
            var snapshot = Window();
            var teams = new UsageReportCoverage { Source = "teams", Status = "complete", FromUtc = Start, ThroughUtc = Start.AddDays(5) };
            Assert.IsFalse(snapshot.IsCertified(new[] { teams }), "Six verified days cannot vouch for a seven-day comparison.");
            teams.ThroughUtc = snapshot.ThroughUtc;
            teams.Status = "partial";
            Assert.IsFalse(snapshot.IsCertified(new[] { teams }));
            teams.Status = "empty";
            Assert.IsTrue(snapshot.IsCertified(new[] { teams }));

            var assessed = new[] { new LicensedUserAdoptionRow { UserId = 1 } };
            Assert.AreEqual("noQualifiers", CopilotMeetingWorkload.Build(snapshot, assessed).Status);
            foreach (var status in new[] { "teamsUnverified", "populationCapped", "populationUnknown", "queryFailed" })
            {
                snapshot.Status = status;
                var result = CopilotMeetingWorkload.Build(snapshot, assessed);
                Assert.AreEqual(status, result.Status);
                Assert.IsNull(result.Cohorts);
            }
        }

        [TestMethod]
        public void PrivacyFloor_ProtectsCohortComplement_AndSparseObservationAndProfile_OnACopy()
        {
            var workload = Window(Enumerable.Range(1, 12).Select(id => new MeetingWorkloadRow
            {
                UserId = id,
                Organiser = true,
                HasMeetingContext = id <= 9,
                AudioSeconds = 120,
                VideoSeconds = id <= 3 ? 120 : 0,
            }).ToArray());
            var users = Enumerable.Range(1, 17).Select(id => new LicensedUserAdoptionRow { UserId = id }).ToArray();
            var report = new CopilotAdoptionSummary { MeetingWorkload = CopilotMeetingWorkload.Build(workload, users) };
            var restricted = report.WithoutIndividualData().MeetingWorkload.Cohorts[0];
            Assert.AreEqual(12, restricted.People);
            Assert.IsTrue(restricted.ObservationWithheld, "Twelve minus nine would expose the three with no retained observation.");
            Assert.IsNull(restricted.ObservedPeople);
            Assert.IsNull(restricted.Profile["videoSeconds"]);
            Assert.AreEqual(1440L, restricted.Profile["audioSeconds"]);
            Assert.AreEqual(9, report.MeetingWorkload.Cohorts[0].ObservedPeople, "Redaction must not contaminate the shared cached result.");
            Assert.AreEqual(360L, report.MeetingWorkload.Cohorts[0].Profile["videoSeconds"]);
            var wire = JObject.FromObject(restricted);
            Assert.IsNull(wire["contributors"]);
            Assert.IsNull(wire["userId"]);

            report.MeetingWorkload = CopilotMeetingWorkload.Build(workload, users.Take(13).ToArray());
            var withheld = report.WithoutIndividualData().MeetingWorkload;
            Assert.AreEqual("withheld", withheld.Status, "The existing seat total would expose the one person outside the cohorts.");
            Assert.IsNull(withheld.Cohorts);
            report.MeetingWorkload = CopilotMeetingWorkload.Build(Window(workload.Rows.Take(4).ToArray()), users);
            Assert.AreEqual("withheld", report.WithoutIndividualData().MeetingWorkload.Status, "A cohort of four is also private.");
        }

        internal static MeetingWorkloadSnapshot Window(params MeetingWorkloadRow[] rows) =>
            new MeetingWorkloadSnapshot(Start, Start.AddDays(6)) { Status = "available", Rows = rows };
    }
}

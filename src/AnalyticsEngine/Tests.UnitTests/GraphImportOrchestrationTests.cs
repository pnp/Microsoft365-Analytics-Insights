using Common.Entities;
using Common.Entities.Config;
using DataUtils;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnitTests.FakeLoaderClasses;
using WebJob.Office365ActivityImporter.Engine;
using WebJob.Office365ActivityImporter.Engine.Graph;
using WebJob.Office365ActivityImporter.Engine.Graph.Sections;

namespace Tests.UnitTests
{
    /// <summary>
    /// Coverage for the <see cref="GraphImporter"/> orchestration loop introduced by issue #376: section
    /// selection, per-section cadence gating, and the rule that the last-run timestamp is written only when
    /// the section actually succeeded.
    ///
    /// None of these touch SQL Server, Graph, Azure Storage or Service Bus - the sections are fakes, which is the
    /// whole point of lifting composition out into <see cref="IGraphImportSectionFactory"/>. Before this,
    /// the only way to find out whether the Teams import had been correctly skipped was to run a real import
    /// against a real tenant.
    /// </summary>
    [TestClass]
    [DoNotParallelize]
    public class GraphImportOrchestrationTests
    {
        private const string FirstSectionCadence = "first-test-section-cadence";
        private const string SecondSectionCadence = "second-test-section-cadence";
        private static readonly DateTime Now = new DateTime(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

        /// <summary>
        /// Settings with the force flags explicitly off. Read explicitly rather than trusting the defaults:
        /// AppConfig populates itself from the local App.config, so a machine with
        /// ForceGraphMetadataImport=true would otherwise silently make every gating test pass.
        /// </summary>
        private static AppConfig GatingSettings()
        {
            return new AppConfig
            {
                ForceGraphMetadataImport = false,
                ImportJobSettings = new ImportTaskSettings(),
            };
        }

        private static GraphImporter BuildImporter(AppConfig settings, IImportLastRunStore store, IClock clock, params IGraphImportSection[] sections)
        {
            return new GraphImporter(AnalyticsLogger.ConsoleOnlyTracer(), settings,
                new FakeGraphImportSectionFactory(sections), store, clock);
        }

        private static async Task<string> CaptureConsole(Func<Task> action)
        {
            var captured = new StringWriter();
            var original = Console.Out;
            Console.SetOut(captured);
            try
            {
                await action();
            }
            finally
            {
                Console.SetOut(original);
            }

            return captured.ToString();
        }

        [DataTestMethod]
        [DataRow(1, 24, 1)]
        [DataRow(2, 24, 2)]
        [DataRow(3, 24, 4)]
        [DataRow(5, 24, 16)]
        [DataRow(6, 24, 24)]
        [DataRow(40, 24, 24)]
        [DataRow(3, 2, 2)]
        [DataRow(3, 0, 0)]
        public void ImportFailureBackoff_GrowsFromAnHourUpToTheNormalInterval(int failures, int intervalHours, int expectedHours)
        {
            Assert.AreEqual(TimeSpan.FromHours(expectedHours), ImportFailureBackoff.DelayAfter(failures, intervalHours));
        }

        /// <summary>
        /// A crawl in which every Team fails is not a completed run, so its cadence gate stays unstamped and it used to be due again
        /// on every 10-minute cycle - re-crawling, and failing, the whole tenant each time. It now waits 1 h, 2 h, 4 h ... up to the
        /// normal interval, and is still never recorded as having run.
        /// </summary>
        [TestMethod]
        public async Task GraphImporter_ASectionThatKeepsFailing_BacksOff_AndIsNeverStampedAsRun()
        {
            var runs = 0;
            var succeed = false;
            var section = DelegateGraphImportSection.Gated("Teams-like section", "skipped", FirstSectionCadence, 24, s => true,
                () => { runs++; return Task.FromResult(succeed); }).WithFailureBackoff();
            var store = new InMemoryImportLastRunStore();
            var clock = new FixedClock(Now);
            var importer = BuildImporter(GatingSettings(), store, clock, section);

            await importer.GetAndSaveAllGraphData(GatingSettings());
            Assert.AreEqual(1, runs);

            clock.Advance(TimeSpan.FromMinutes(10));
            await importer.GetAndSaveAllGraphData(GatingSettings());
            Assert.AreEqual(1, runs, "10 minutes after a failed crawl: still backing off (1 h).");

            clock.Advance(TimeSpan.FromMinutes(51));
            await importer.GetAndSaveAllGraphData(GatingSettings());
            Assert.AreEqual(2, runs, "An hour on, it is tried again.");

            clock.Advance(TimeSpan.FromMinutes(119));
            await importer.GetAndSaveAllGraphData(GatingSettings());
            Assert.AreEqual(2, runs, "The second failure doubles the wait: 2 h.");

            clock.Advance(TimeSpan.FromMinutes(2));
            await importer.GetAndSaveAllGraphData(GatingSettings());
            Assert.AreEqual(3, runs);
            Assert.IsNull(await store.GetLastRunUtc(FirstSectionCadence), "A failed crawl is never recorded as completed.");
            Assert.AreEqual(3, (await store.GetFailureState(FirstSectionCadence)).ConsecutiveFailures);

            clock.Advance(TimeSpan.FromHours(4));
            succeed = true;
            await importer.GetAndSaveAllGraphData(GatingSettings());
            Assert.AreEqual(4, runs);
            Assert.AreEqual(clock.UtcNow, await store.GetLastRunUtc(FirstSectionCadence), "A success stamps the gate as usual...");
            Assert.IsNull(await store.GetFailureState(FirstSectionCadence), "...and ends the back-off.");
        }

        [TestMethod]
        public async Task GraphImporter_ASectionWithoutBackoff_IsStillRetriedEveryCycle()
        {
            var section = FakeGraphImportSection.Gated("Plain section", FirstSectionCadence, 24);
            section.Result = false;
            var store = new InMemoryImportLastRunStore();
            var clock = new FixedClock(Now);
            var importer = BuildImporter(GatingSettings(), store, clock, section);

            await importer.GetAndSaveAllGraphData(GatingSettings());
            clock.Advance(TimeSpan.FromMinutes(10));
            await importer.GetAndSaveAllGraphData(GatingSettings());

            Assert.AreEqual(2, section.RunCount, "Back-off is opt-in: no other section's retry behaviour changes.");
        }

        [TestMethod]
        public async Task GraphImporter_DisabledSection_IsNotRun()
        {
            var disabled = FakeGraphImportSection.Gated("Disabled section", FirstSectionCadence, 24);
            disabled.Enabled = false;
            var enabled = FakeGraphImportSection.Gated("Enabled section", SecondSectionCadence, 24);

            var store = new RecordingImportLastRunStore();
            await BuildImporter(GatingSettings(), store, new FixedClock(Now), disabled, enabled)
                .GetAndSaveAllGraphData(GatingSettings());

            Assert.AreEqual(0, disabled.RunCount, "A section the tenant has switched off must not run.");
            Assert.IsFalse(store.Reads.Contains(FirstSectionCadence), "A disabled section must not even be looked up in the cadence store.");
            Assert.AreEqual(1, enabled.RunCount, "Disabling one section must not stop the others.");
        }

        [TestMethod]
        public async Task GraphImporter_EnabledSectionWithinCadenceWindow_IsSkipped()
        {
            var section = FakeGraphImportSection.Gated("Gated section", FirstSectionCadence, 24);
            var store = new RecordingImportLastRunStore().Seed(FirstSectionCadence, Now.AddHours(-23));

            await BuildImporter(GatingSettings(), store, new FixedClock(Now), section)
                .GetAndSaveAllGraphData(GatingSettings());

            Assert.AreEqual(0, section.RunCount, "23h into a 24h window the section must be skipped.");
            Assert.AreEqual(0, store.Writes.Count, "A skipped section must not re-stamp its last-run time.");
        }

        [TestMethod]
        public async Task GraphImporter_EnabledSectionOutsideCadenceWindow_IsRun()
        {
            var section = FakeGraphImportSection.Gated("Gated section", FirstSectionCadence, 24);
            var store = new RecordingImportLastRunStore().Seed(FirstSectionCadence, Now.AddHours(-25));

            await BuildImporter(GatingSettings(), store, new FixedClock(Now), section)
                .GetAndSaveAllGraphData(GatingSettings());

            Assert.AreEqual(1, section.RunCount, "25h into a 24h window the section is due.");
        }

        [TestMethod]
        public async Task GraphImporter_ForceGraphMetadataImport_BypassesCadenceGateForEverySection()
        {
            var first = FakeGraphImportSection.Gated("First", FirstSectionCadence, 24);
            var second = FakeGraphImportSection.Gated("Second", SecondSectionCadence, 24);

            // Both ran a minute ago, so without the force flag neither would be due.
            var store = new RecordingImportLastRunStore()
                .Seed(FirstSectionCadence, Now.AddMinutes(-1))
                .Seed(SecondSectionCadence, Now.AddMinutes(-1));

            var settings = GatingSettings();
            settings.ForceGraphMetadataImport = true;

            await BuildImporter(settings, store, new FixedClock(Now), first, second).GetAndSaveAllGraphData(settings);

            Assert.AreEqual(1, first.RunCount, "ForceGraphMetadataImport must bypass the gate.");
            Assert.AreEqual(1, second.RunCount, "ForceGraphMetadataImport must bypass the gate for EVERY section, not just the first.");
            Assert.AreEqual(2, store.Writes.Count, "A forced run still re-stamps the gate, so the next cycle is throttled normally again.");
        }

        [DataTestMethod]
        [DataRow(0)]
        [DataRow(-1)]
        public async Task GraphImporter_CadenceDisabled_RunsEveryCycleAndRecordsLastCompletion(int intervalHours)
        {
            var section = FakeGraphImportSection.Gated("Ungated by interval", FirstSectionCadence, intervalHours);

            // Seeded as having run this very instant: with gating disabled that must not matter.
            var store = new RecordingImportLastRunStore().Seed(FirstSectionCadence, Now);

            var importer = BuildImporter(GatingSettings(), store, new FixedClock(Now), section);
            await importer.GetAndSaveAllGraphData(GatingSettings());
            await importer.GetAndSaveAllGraphData(GatingSettings());

            Assert.AreEqual(2, section.RunCount, "A non-positive interval runs every cycle, even with a recorded completion.");
            Assert.AreEqual(2, store.Writes.Count, "Every successful run must record its completion for the User import page.");
            foreach (var write in store.Writes)
            {
                Assert.AreEqual(FirstSectionCadence, write.Key);
                Assert.AreEqual(Now, write.Value, "The completion timestamp must use the injected UTC clock.");
            }
        }

        [DataTestMethod]
        [DataRow(24)]
        [DataRow(0)]
        public async Task GraphImporter_SectionReturnsFalse_DoesNotRecordLastRunTime(int intervalHours)
        {
            var section = FakeGraphImportSection.Gated("Failing section", FirstSectionCadence, intervalHours);
            section.Result = false;

            var store = new RecordingImportLastRunStore();
            var output = await CaptureConsole(() => BuildImporter(GatingSettings(), store, new FixedClock(Now), section)
                .GetAndSaveAllGraphData(GatingSettings()));

            Assert.AreEqual(1, section.RunCount);
            Assert.AreEqual(0, store.Writes.Count,
                "Stamping the gate after a failure would idle a broken import for a whole interval - issue #285.");
            Assert.IsFalse(output.Contains("New event '" + nameof(AnalyticsLogger.AnalyticsEvent.FinishedSectionImport) + "'"),
                "A section that returned false must not report itself as successfully finished.");
            StringAssert.Contains(output,
                "Failing section did not complete successfully; it will be retried on the next cycle.",
                "The trace must name the section and make clear that it will retry.");
        }

        [TestMethod]
        public async Task GraphImporter_SectionReturnsFalse_StillRunsSubsequentSections()
        {
            var failing = FakeGraphImportSection.Gated("Failing section", FirstSectionCadence, 24);
            failing.Result = false;
            var later = FakeGraphImportSection.Gated("Later section", SecondSectionCadence, 24);

            await BuildImporter(GatingSettings(), new RecordingImportLastRunStore(), new FixedClock(Now), failing, later)
                .GetAndSaveAllGraphData(GatingSettings());

            Assert.AreEqual(1, later.RunCount,
                "A section reporting failure must not unwind the loop - that is why these sections return bool instead of throwing.");
        }

        [TestMethod]
        public async Task GraphImporter_SectionThrows_UnwindsAndSkipsTheSectionsAfterIt()
        {
            var throwing = FakeGraphImportSection.Gated("Throwing section", FirstSectionCadence, 24);
            throwing.FailWith = new DeltaTokenUnavailableException("synthetic checkpoint outage", null);
            var later = FakeGraphImportSection.Gated("Later section", SecondSectionCadence, 24);

            var store = new RecordingImportLastRunStore();
            var importer = BuildImporter(GatingSettings(), store, new FixedClock(Now), throwing, later);

            var console = new StringWriter();
            var original = Console.Out;
            Console.SetOut(console);
            try
            {
                await Assert.ThrowsExceptionAsync<DeltaTokenUnavailableException>(() => importer.GetAndSaveAllGraphData(GatingSettings()));
            }
            finally
            {
                Console.SetOut(original);
            }

            Assert.AreEqual(1, throwing.RunCount);
            Assert.AreEqual(0, later.RunCount, "The exception remains fatal outside the user metadata section.");
            Assert.AreEqual(0, store.Writes.Count, "A section that threw must not be recorded as having run.");
            Assert.IsFalse(console.ToString().Contains("New event '" + nameof(AnalyticsLogger.AnalyticsEvent.FinishedSectionImport) + "'"),
                "A section that threw must not report itself as successfully finished.");
        }

        [DataTestMethod]
        [DataRow(24)]
        [DataRow(0)]
        public async Task GraphImporter_UserCheckpointUnavailable_ContinuesTheMainPass_AndRecoversAfterBackoff(int intervalHours)
        {
            var settings = GatingSettings();
            settings.GraphMetadataImportIntervalHours = intervalHours;
            var clock = new FixedClock(Now);
            var store = new InMemoryImportLastRunStore();
            var key = ProductionGraphImportSectionFactory.GraphUsersMetadataLastImportedKey;
            var previousSuccess = Now.AddDays(-2);
            await store.SetLastRunUtc(key, previousSuccess);
            var attempts = 0;
            var production = GraphImportSectionCompositionTests.MetadataFactory(settings, store, clock, () =>
            {
                if (++attempts == 1) throw new DeltaTokenUnavailableException("synthetic checkpoint outage", null);
                return Task.FromResult(true);
            });
            settings.ImportJobSettings.GraphUsersMetadata = true;
            var metadata = production.CreateSections(settings).Single(section => section.CadenceKey == key);
            var later = FakeGraphImportSection.Ungated("Later section");
            var importer = BuildImporter(settings, store, clock, metadata, later);

            var output = await CaptureConsole(() => importer.GetAndSaveNonDeferredGraphData(settings));
            Assert.AreEqual(1, later.RunCount);
            Assert.AreEqual(previousSuccess, await store.GetLastRunUtc(key), "An isolated failure must not change the last successful refresh.");
            Assert.AreEqual(1, (await store.GetFailureState(key)).ConsecutiveFailures);
            StringAssert.Contains(output, "New event 'ImportStage'; 'Stage=User metadata refresh;Slot=Cycle;Outcome=Failed;");
            StringAssert.Contains(output, "Reason=DeltaCheckpointUnavailable");
            StringAssert.Contains(output, "ImportBackoff: section=User metadata refresh");
            Assert.IsFalse(output.Contains("context=User metadata refresh:"), "The failed attempt must not report a finished-section event.");

            clock.Advance(TimeSpan.FromMinutes(10));
            await importer.GetAndSaveNonDeferredGraphData(settings);
            Assert.AreEqual(1, attempts);
            Assert.AreEqual(2, later.RunCount, "A waiting metadata retry does not gate other workloads.");

            clock.Advance(TimeSpan.FromMinutes(50));
            await importer.GetAndSaveNonDeferredGraphData(settings);
            Assert.AreEqual(2, attempts);
            Assert.AreEqual(3, later.RunCount);
            Assert.AreEqual(clock.UtcNow, await store.GetLastRunUtc(key));
            Assert.IsNull(await store.GetFailureState(key), "Success clears the failed attempts.");
        }

        [DataTestMethod]
        [DataRow(true, false)]
        [DataRow(true, true)]
        [DataRow(false, false)]
        public async Task GraphImporter_InterruptedUserSection_NeverStampsOrStartsTheNextSection(bool hostStopped, bool returnedNormally)
        {
            using (var stop = new CancellationTokenSource())
            {
                var user = FakeGraphImportSection.Gated("User metadata refresh", FirstSectionCadence, 24);
                user.OnRun = () => { if (hostStopped) stop.Cancel(); };
                if (!returnedNormally) user.FailWith = new OperationCanceledException();
                var later = FakeGraphImportSection.Ungated("Later section");
                var store = new RecordingImportLastRunStore();
                var settings = GatingSettings();
                var importer = new GraphImporter(AnalyticsLogger.ConsoleOnlyTracer(), settings,
                    new FakeGraphImportSectionFactory(user, later), store, new FixedClock(Now), stop.Token);
                var output = await CaptureConsole(() => Assert.ThrowsAsync<OperationCanceledException>(
                    () => importer.GetAndSaveNonDeferredGraphData(settings)));
                StringAssert.Contains(output, hostStopped ? "Outcome=Skipped;Reason=HostShutdown" : "Outcome=Failed");
                if (hostStopped) Assert.IsFalse(output.Contains("Outcome=Failed"));
                Assert.IsFalse(output.Contains("New event 'FinishedSectionImport'"));
                Assert.AreEqual(0, store.Writes.Count);
                Assert.AreEqual(0, later.RunCount);
            }
        }

        [TestMethod]
        public async Task GraphImporter_SectionSucceeds_RecordsLastRunTimeFromInjectedClock()
        {
            var section = FakeGraphImportSection.Gated("Gated section", FirstSectionCadence, 24);
            var store = new RecordingImportLastRunStore();

            await BuildImporter(GatingSettings(), store, new FixedClock(Now), section)
                .GetAndSaveAllGraphData(GatingSettings());

            Assert.AreEqual(1, store.Writes.Count);
            Assert.AreEqual(FirstSectionCadence, store.Writes[0].Key);
            Assert.AreEqual(Now, store.Writes[0].Value, "The stamp must come from the injected clock, not from wall time.");
        }

        [TestMethod]
        public async Task GraphImporter_SuccessfulSections_ReportFinishedEventsWithTheirNames()
        {
            var gated = FakeGraphImportSection.Gated("Gated telemetry section", FirstSectionCadence, 24);
            var ungated = FakeGraphImportSection.Ungated("Ungated telemetry section");

            var output = await CaptureConsole(() => BuildImporter(
                    GatingSettings(), new RecordingImportLastRunStore(), new FixedClock(Now), gated, ungated)
                .GetAndSaveAllGraphData(GatingSettings()));

            var finishedEvents = Regex.Matches(output,
                "New event '" + nameof(AnalyticsLogger.AnalyticsEvent.FinishedSectionImport) + "'").Count;
            Assert.AreEqual(2, finishedEvents, "Each successful section must emit one completion event.");
            StringAssert.Contains(output, "context=Gated telemetry section:",
                "The gated completion event must identify the section in Application Insights.");
            StringAssert.Contains(output, "context=Ungated telemetry section:",
                "The ungated completion event must identify the section in Application Insights.");
        }

        [TestMethod]
        public async Task GraphImporter_CadenceGate_UsesInjectedClock_NotWallClock()
        {
            // Named in issue #368 but never written, because GraphImporter could not be constructed without a
            // Graph client until #376. The injected clock is set 30 days in the PAST, and each section is
            // seeded so that wall time and the injected clock disagree about whether it is due - so an
            // implementation that read DateTime.UtcNow would get BOTH answers wrong, in both directions.
            var injectedNow = DateTime.UtcNow.AddDays(-30);

            var due = FakeGraphImportSection.Gated("Due by the injected clock", FirstSectionCadence, 24);
            var notDue = FakeGraphImportSection.Gated("Not due by the injected clock", SecondSectionCadence, 24);

            var store = new RecordingImportLastRunStore()
                // 25h before the injected now (due), but ~31 days before wall time - which would also be due,
                // so this one only proves the loop still runs things.
                .Seed(FirstSectionCadence, injectedNow.AddHours(-25))
                // 1h before the injected now (NOT due), but ~30 days before wall time, which WOULD be due.
                // This is the discriminating case: reading DateTime.UtcNow here runs a section that must be
                // skipped, re-crawling a whole tenant's Teams every cycle.
                .Seed(SecondSectionCadence, injectedNow.AddHours(-1));

            await BuildImporter(GatingSettings(), store, new FixedClock(injectedNow), due, notDue)
                .GetAndSaveAllGraphData(GatingSettings());

            Assert.AreEqual(1, due.RunCount, "25h before the injected 'now' is outside a 24h window.");
            Assert.AreEqual(0, notDue.RunCount,
                "1h before the injected 'now' is inside a 24h window - wall-clock time says otherwise, and must not be consulted.");

            Assert.AreEqual(1, store.Writes.Count);
            Assert.AreEqual(injectedNow, store.Writes[0].Value, "The recorded run time must be the injected instant, not wall time.");
        }

        [TestMethod]
        public async Task GraphImporter_LastRunStoreReadsFailOpenToNull_SectionStillRuns()
        {
            // PersistedImportLastRunStore returns null when the table is unreachable, deliberately, so a storage
            // blip can never skip an import. This pins the orchestrator's half of that contract.
            var recentlyRan = FakeGraphImportSection.Gated("Gated section", FirstSectionCadence, 24);
            var workingStore = new RecordingImportLastRunStore().Seed(FirstSectionCadence, Now.AddMinutes(-1));

            await BuildImporter(GatingSettings(), workingStore, new FixedClock(Now), recentlyRan)
                .GetAndSaveAllGraphData(GatingSettings());

            Assert.AreEqual(0, recentlyRan.RunCount, "Control: with a working store, a section that just ran is skipped.");

            var sameSection = FakeGraphImportSection.Gated("Gated section", FirstSectionCadence, 24);
            var failOpenStore = new RecordingImportLastRunStore { ReadsAlwaysReturnNull = true, WritesAreSwallowed = true };
            failOpenStore.Seed(FirstSectionCadence, Now.AddMinutes(-1));

            await BuildImporter(GatingSettings(), failOpenStore, new FixedClock(Now), sameSection)
                .GetAndSaveAllGraphData(GatingSettings());

            Assert.AreEqual(1, sameSection.RunCount, "With the same seeded timestamp but an unreachable cache, the import must still run.");
        }

        [TestMethod]
        public async Task GraphImporter_UngatedSection_RunsEveryCycleAndNeverTouchesTheLastRunStore()
        {
            // The activity/usage-report phase is the real case: it owns its own once-a-day throttle via
            // ISingleDateStore, so routing it through the cadence store would double-gate it.
            var section = FakeGraphImportSection.Ungated("Usage reports");
            var store = new RecordingImportLastRunStore();

            var importer = BuildImporter(GatingSettings(), store, new FixedClock(Now), section);
            await importer.GetAndSaveAllGraphData(GatingSettings());
            await importer.GetAndSaveAllGraphData(GatingSettings());

            Assert.AreEqual(2, section.RunCount);
            Assert.AreEqual(0, store.Reads.Count, "A section with no cadence key must not be looked up in the cadence store.");
            Assert.AreEqual(0, store.Writes.Count, "...nor written to it.");
        }

        [TestMethod]
        public async Task GraphImporter_UngatedSectionReturnsFalse_StillRunsSubsequentSections()
        {
            // "Throttled, nothing imported" is the ordinary answer from the usage-report phase, and it must
            // not stop the Copilot / Teams / sent-email sections that come after it.
            var throttled = FakeGraphImportSection.Ungated("Usage reports");
            throttled.Result = false;
            var later = FakeGraphImportSection.Gated("Teams import", FirstSectionCadence, 24);

            var output = await CaptureConsole(() => BuildImporter(
                    GatingSettings(), new RecordingImportLastRunStore(), new FixedClock(Now), throttled, later)
                .GetAndSaveAllGraphData(GatingSettings()));

            Assert.AreEqual(1, throttled.RunCount);
            Assert.AreEqual(1, later.RunCount);
            Assert.AreEqual(1, Regex.Matches(output,
                    "New event '" + nameof(AnalyticsLogger.AnalyticsEvent.FinishedSectionImport) + "'").Count,
                "Only the later successful section must report completion.");
            Assert.IsFalse(output.Contains("Usage reports did not complete successfully"),
                "The ungated usage-report path uses false for its ordinary throttle result and must not warn.");
        }

        [TestMethod]
        public async Task GraphImporter_RunsSectionsInFactoryOrder()
        {
            // Order is behaviour: the two cheap tenant-aggregate Copilot reports are deliberately ahead of the
            // per-user one, and user metadata is ahead of everything that joins to the users table.
            var order = new List<string>();
            var sections = new[] { "first", "second", "third" }
                .Select(name =>
                {
                    var s = FakeGraphImportSection.Ungated(name);
                    s.OnRun = () => order.Add(name);
                    return s;
                })
                .ToArray();

            await BuildImporter(GatingSettings(), new RecordingImportLastRunStore(), new FixedClock(Now), sections)
                .GetAndSaveAllGraphData(GatingSettings());

            CollectionAssert.AreEqual(new[] { "first", "second", "third" }, order,
                "Sections must run in the order the factory returns them.");
        }

        [TestMethod]
        public async Task GraphImporter_SelectsSectionsUsingTheSettingsPassedToGetAndSaveAllGraphData()
        {
            // GetAndSaveAllGraphData takes an AppConfig argument AND the class holds one. In production they
            // are the same object, so a refactor that quietly started reading the field instead would look
            // fine in every real run - and change which flags select the sections for anyone who does not
            // pass the same instance.
            var section = FakeGraphImportSection.Ungated("Any section");
            var factory = new FakeGraphImportSectionFactory(section);

            var fieldSettings = GatingSettings();
            var argumentSettings = GatingSettings();
            Assert.AreNotSame(fieldSettings, argumentSettings, "Sanity: the two settings objects must be distinct for this test to mean anything.");

            var importer = new GraphImporter(AnalyticsLogger.ConsoleOnlyTracer(), fieldSettings, factory, new RecordingImportLastRunStore(), new FixedClock(Now));
            await importer.GetAndSaveAllGraphData(argumentSettings);

            Assert.AreSame(argumentSettings, factory.LastSettingsArgument, "The factory must be given the per-cycle settings argument.");
            Assert.AreSame(argumentSettings.ImportJobSettings, section.LastEnabledCheckArgument, "Section selection must use the per-cycle settings argument.");
        }

        [TestMethod]
        public async Task GraphImporter_BuildsItsSectionsOncePerCycle()
        {
            // Sections hold per-cycle state (the shared Graph client and user-group caches), so they must be
            // rebuilt each cycle rather than cached on the importer.
            var factory = new FakeGraphImportSectionFactory(FakeGraphImportSection.Ungated("Any section"));
            var importer = new GraphImporter(AnalyticsLogger.ConsoleOnlyTracer(), GatingSettings(), factory,
                new RecordingImportLastRunStore(), new FixedClock(Now));

            await importer.GetAndSaveAllGraphData(GatingSettings());
            await importer.GetAndSaveAllGraphData(GatingSettings());

            Assert.AreEqual(2, factory.CreateSectionsCallCount);
        }

        // ---- Deferred pass (issue #706) ----------------------------------------------------------------------
        // The WebJob runs GetAndSaveNonDeferredGraphData in its import cycle and starts GetAndSaveDeferredGraphData
        // in the background (SingleFlightBackgroundRunner), so the once-a-day usage reports cannot hold the audit
        // import back.

        private static FakeGraphImportSection Deferred(FakeGraphImportSection section)
        {
            section.IsDeferred = true;
            return section;
        }

        private static FakeGraphImportSection RecordingRunsIn(List<string> order, FakeGraphImportSection section)
        {
            section.OnRun = () => order.Add(section.Name);
            return section;
        }

        [TestMethod]
        public async Task GraphImporter_MainPassSkipsDeferredSections_AndTheDeferredPassRunsOnlyThem()
        {
            // The deferred section sits in the MIDDLE of the factory list on purpose: the split must follow the
            // flag, not the position.
            var order = new List<string>();
            var users = RecordingRunsIn(order, FakeGraphImportSection.Gated("User metadata refresh", FirstSectionCadence, 24));
            var usageReports = RecordingRunsIn(order, Deferred(FakeGraphImportSection.Ungated("Usage reports")));
            var teams = RecordingRunsIn(order, FakeGraphImportSection.Gated("Teams import", SecondSectionCadence, 24));

            var importer = BuildImporter(GatingSettings(), new RecordingImportLastRunStore(), new FixedClock(Now), users, usageReports, teams);

            await importer.GetAndSaveNonDeferredGraphData(GatingSettings());

            CollectionAssert.AreEqual(new[] { "User metadata refresh", "Teams import" }, order,
                "The main pass runs before the Activity API import: everything except the deferred sections, in factory order.");

            await importer.GetAndSaveDeferredGraphData(GatingSettings());

            CollectionAssert.AreEqual(new[] { "User metadata refresh", "Teams import", "Usage reports" }, order,
                "The deferred pass runs the deferred sections only, and does not run the main-pass sections a second time.");
        }

        [TestMethod]
        public async Task GraphImporter_GetAndSaveAllGraphData_StillRunsEverySection_DeferredOnesLast()
        {
            // The one-shot entry point must not quietly drop the usage reports for a caller that never calls the
            // deferred pass. It runs the main pass first and the deferred sections after it.
            var order = new List<string>();
            var users = RecordingRunsIn(order, FakeGraphImportSection.Gated("User metadata refresh", FirstSectionCadence, 24));
            var usageReports = RecordingRunsIn(order, Deferred(FakeGraphImportSection.Ungated("Usage reports")));
            var teams = RecordingRunsIn(order, FakeGraphImportSection.Gated("Teams import", SecondSectionCadence, 24));
            var factory = new FakeGraphImportSectionFactory(users, usageReports, teams);

            await new GraphImporter(AnalyticsLogger.ConsoleOnlyTracer(), GatingSettings(), factory, new RecordingImportLastRunStore(), new FixedClock(Now))
                .GetAndSaveAllGraphData(GatingSettings());

            CollectionAssert.AreEqual(new[] { "User metadata refresh", "Teams import", "Usage reports" }, order);
            Assert.AreEqual(1, factory.CreateSectionsCallCount, "A one-shot run builds its sections once, as it always has.");
        }

        [TestMethod]
        public async Task GraphImporter_DeferredDisabledSection_IsNotRun_AndEachSkippedLineIsLoggedOnceByItsOwnPass()
        {
            var users = FakeGraphImportSection.Gated("User metadata refresh", FirstSectionCadence, 24);
            users.Enabled = false;
            users.DisabledMessage = "Skipping user metadata import";

            var usageReports = Deferred(FakeGraphImportSection.Ungated("Usage reports"));
            usageReports.Enabled = false;
            usageReports.DisabledMessage = "Skipping usage reports import";

            var importer = BuildImporter(GatingSettings(), new RecordingImportLastRunStore(), new FixedClock(Now), users, usageReports);

            var mainPassOutput = await CaptureConsole(() => importer.GetAndSaveNonDeferredGraphData(GatingSettings()));
            var deferredPassOutput = await CaptureConsole(() => importer.GetAndSaveDeferredGraphData(GatingSettings()));

            Assert.AreEqual(0, usageReports.RunCount, "A deferred section the tenant has switched off must not run.");
            StringAssert.Contains(deferredPassOutput, "Skipping usage reports import",
                "Operators grep for this line; the deferred pass must still log it.");
            Assert.IsFalse(mainPassOutput.Contains("Skipping usage reports import"),
                "The main pass must not report on a section it does not run, or the line would appear twice per cycle.");
            StringAssert.Contains(mainPassOutput, "Skipping user metadata import");
            Assert.IsFalse(deferredPassOutput.Contains("Skipping user metadata import"),
                "The deferred pass must not repeat the main pass's 'Skipping' lines.");
        }

        [TestMethod]
        public async Task GraphImporter_DeferredGatedSection_IsCadenceGatedExactlyAsInTheMainPass()
        {
            var due = Deferred(FakeGraphImportSection.Gated("Due deferred section", FirstSectionCadence, 24));
            var notDue = Deferred(FakeGraphImportSection.Gated("Not-due deferred section", SecondSectionCadence, 24));

            var store = new RecordingImportLastRunStore()
                .Seed(FirstSectionCadence, Now.AddHours(-25))
                .Seed(SecondSectionCadence, Now.AddHours(-23));

            var importer = BuildImporter(GatingSettings(), store, new FixedClock(Now), due, notDue);

            await importer.GetAndSaveNonDeferredGraphData(GatingSettings());
            Assert.AreEqual(0, store.Reads.Count, "The main pass must not even look up a deferred section's cadence stamp.");

            await importer.GetAndSaveDeferredGraphData(GatingSettings());

            Assert.AreEqual(1, due.RunCount, "25h into a 24h window the deferred section is due.");
            Assert.AreEqual(0, notDue.RunCount, "23h into a 24h window the deferred section must be skipped.");
            Assert.AreEqual(1, store.Writes.Count, "Only the section that ran and succeeded re-stamps its gate.");
            Assert.AreEqual(FirstSectionCadence, store.Writes[0].Key);
            Assert.AreEqual(Now, store.Writes[0].Value, "The stamp must come from the injected clock.");

            var forced = GatingSettings();
            forced.ForceGraphMetadataImport = true;
            await BuildImporter(forced, store, new FixedClock(Now), notDue).GetAndSaveDeferredGraphData(forced);

            Assert.AreEqual(1, notDue.RunCount, "ForceGraphMetadataImport must bypass the gate in the deferred pass too.");
        }

        [TestMethod]
        public async Task GraphImporter_DeferredUngatedSectionReturningFalse_NeitherWarnsNorStamps()
        {
            // "Throttled, nothing imported" is the usage-report phase's ordinary answer on most cycles. Moving it to
            // the deferred pass must not turn that into a warning, a completion event or cadence-store traffic.
            var usageReports = Deferred(FakeGraphImportSection.Ungated("Usage reports"));
            usageReports.Result = false;
            var store = new RecordingImportLastRunStore();

            var output = await CaptureConsole(() => BuildImporter(GatingSettings(), store, new FixedClock(Now), usageReports)
                .GetAndSaveDeferredGraphData(GatingSettings()));

            Assert.AreEqual(1, usageReports.RunCount);
            Assert.AreEqual(0, store.Reads.Count + store.Writes.Count, "An ungated section never touches the cadence store.");
            Assert.IsFalse(output.Contains("Usage reports did not complete successfully"));
            Assert.IsFalse(output.Contains("New event '" + nameof(AnalyticsLogger.AnalyticsEvent.FinishedSectionImport) + "'"),
                "A section that returned false must not report itself as finished.");

            usageReports.Result = true;
            output = await CaptureConsole(() => BuildImporter(GatingSettings(), store, new FixedClock(Now), usageReports)
                .GetAndSaveDeferredGraphData(GatingSettings()));

            StringAssert.Contains(output, "context=Usage reports:",
                "A successful deferred section still reports its FinishedSectionImport event under its own name.");
        }

        [TestMethod]
        public async Task GraphImporter_MainPassThrowing_DoesNotStopTheDeferredPass()
        {
            // The WebJob starts the deferred pass separately, in the background, whether or not the cycle's main pass
            // succeeded. That only works if the deferred pass does not depend on the main pass having succeeded.
            var throwing = FakeGraphImportSection.Gated("Throwing section", FirstSectionCadence, 24);
            throwing.FailWith = new InvalidOperationException("main pass blew up");
            var usageReports = Deferred(FakeGraphImportSection.Ungated("Usage reports"));

            var importer = BuildImporter(GatingSettings(), new RecordingImportLastRunStore(), new FixedClock(Now), throwing, usageReports);

            await CaptureConsole(() => Assert.ThrowsExceptionAsync<InvalidOperationException>(
                () => importer.GetAndSaveNonDeferredGraphData(GatingSettings())));
            Assert.AreEqual(0, usageReports.RunCount, "The main pass never runs a deferred section, even when it fails.");

            await importer.GetAndSaveDeferredGraphData(GatingSettings());

            Assert.AreEqual(1, usageReports.RunCount, "A failed main pass must not stop the deferred pass.");
        }

        [TestMethod]
        public async Task GraphImporter_DeferredPassThrowing_DoesNotAffectTheMainPass()
        {
            var users = FakeGraphImportSection.Gated("User metadata refresh", FirstSectionCadence, 0);
            var usageReports = Deferred(FakeGraphImportSection.Ungated("Usage reports"));
            usageReports.FailWith = new InvalidOperationException("deferred pass blew up");

            var importer = BuildImporter(GatingSettings(), new RecordingImportLastRunStore(), new FixedClock(Now), users, usageReports);

            await importer.GetAndSaveNonDeferredGraphData(GatingSettings());
            await CaptureConsole(() => Assert.ThrowsExceptionAsync<InvalidOperationException>(
                () => importer.GetAndSaveDeferredGraphData(GatingSettings())));
            Assert.AreEqual(1, users.RunCount, "The deferred pass must not re-run a main-pass section, even when it fails.");

            // The next cycle.
            await importer.GetAndSaveNonDeferredGraphData(GatingSettings());

            Assert.AreEqual(2, users.RunCount, "A failed deferred pass must leave nothing behind that stops the next main pass.");
        }

        [TestMethod]
        public async Task GraphImporter_OneShotRun_ThrowingSection_StillSkipsEverythingAfterIt_DeferredSectionsIncluded()
        {
            // Pins the one-shot contract: unchanged per-section error handling, so a throw unwinds out of
            // GetAndSaveAllGraphData. Only the WebJob, which calls the two passes separately, isolates them.
            var throwing = FakeGraphImportSection.Gated("Throwing section", FirstSectionCadence, 24);
            throwing.FailWith = new InvalidOperationException("section blew up");
            var usageReports = Deferred(FakeGraphImportSection.Ungated("Usage reports"));

            var importer = BuildImporter(GatingSettings(), new RecordingImportLastRunStore(), new FixedClock(Now), throwing, usageReports);

            await CaptureConsole(() => Assert.ThrowsExceptionAsync<InvalidOperationException>(
                () => importer.GetAndSaveAllGraphData(GatingSettings())));

            Assert.AreEqual(0, usageReports.RunCount);
        }

        [TestMethod]
        public async Task GraphImporter_DeferredPass_UsesTheSettingsPassedToIt_AndBuildsItsOwnSections()
        {
            var usageReports = Deferred(FakeGraphImportSection.Ungated("Usage reports"));
            var factory = new FakeGraphImportSectionFactory(usageReports);

            var fieldSettings = GatingSettings();
            var argumentSettings = GatingSettings();
            var importer = new GraphImporter(AnalyticsLogger.ConsoleOnlyTracer(), fieldSettings, factory, new RecordingImportLastRunStore(), new FixedClock(Now));

            await importer.GetAndSaveNonDeferredGraphData(argumentSettings);
            await importer.GetAndSaveDeferredGraphData(argumentSettings);

            Assert.AreEqual(2, factory.CreateSectionsCallCount,
                "Each pass builds its own sections, so the deferred pass does not depend on the main pass's.");
            Assert.AreSame(argumentSettings, factory.LastSettingsArgument, "The factory must be given the per-cycle settings argument.");
            Assert.AreSame(argumentSettings.ImportJobSettings, usageReports.LastEnabledCheckArgument,
                "Deferred-section selection must use the per-cycle settings argument.");
        }

        // ---- End-of-cycle pass (#847) ------------------------------------------------------------------------
        // Sent email. The WebJob runs GetAndSaveEndOfCycleGraphData after every other import of the cycle.

        [TestMethod]
        public async Task GraphImporter_EndOfCyclePass_RunsWhateverFailedBeforeIt_AndItsOwnFailureStopsNothingElse()
        {
            // Sent email sits first in the factory list on purpose: the split must follow the flag, not the position.
            var order = new List<string>();
            var sentEmail = RecordingRunsIn(order, FakeGraphImportSection.Ungated("Sent emails import"));
            sentEmail.RunsAtEndOfCycle = true;
            sentEmail.FailWith = new InvalidOperationException("sent email blew up");
            var users = RecordingRunsIn(order, FakeGraphImportSection.Ungated("User metadata refresh"));
            var history = RecordingRunsIn(order, FakeGraphImportSection.Ungated("Copilot interaction history import"));
            var usageReports = RecordingRunsIn(order, Deferred(FakeGraphImportSection.Ungated("Usage reports")));
            var importer = BuildImporter(GatingSettings(), new RecordingImportLastRunStore(), new FixedClock(Now), sentEmail, users, history, usageReports);
            async Task Fails(Func<Task> pass) => await CaptureConsole(() => Assert.ThrowsExceptionAsync<InvalidOperationException>(pass));

            await importer.GetAndSaveNonDeferredGraphData(GatingSettings());
            await importer.GetAndSaveDeferredGraphData(GatingSettings());
            await Fails(() => importer.GetAndSaveEndOfCycleGraphData(GatingSettings()));

            CollectionAssert.AreEqual(new[] { "User metadata refresh", "Copilot interaction history import", "Usage reports", "Sent emails import" }, order);

            // The next cycle: both earlier passes fail, and sent email still runs.
            order.Clear();
            users.FailWith = usageReports.FailWith = new InvalidOperationException("an earlier import blew up");
            sentEmail.FailWith = null;
            await Fails(() => importer.GetAndSaveNonDeferredGraphData(GatingSettings()));
            await Fails(() => importer.GetAndSaveDeferredGraphData(GatingSettings()));
            await importer.GetAndSaveEndOfCycleGraphData(GatingSettings());

            CollectionAssert.AreEqual(new[] { "User metadata refresh", "Usage reports", "Sent emails import" }, order);
        }

        [TestMethod]
        public async Task GraphImporter_OneShotRun_RunsTheEndOfCycleSectionLast_EvenWhenADeferredSectionFails()
        {
            // Sent email used to run before the usage reports in a one-shot run, so their failure must not skip it now.
            var order = new List<string>();
            var sentEmail = RecordingRunsIn(order, FakeGraphImportSection.Ungated("Sent emails import"));
            sentEmail.RunsAtEndOfCycle = true;
            var users = RecordingRunsIn(order, FakeGraphImportSection.Ungated("User metadata refresh"));
            var usageReports = RecordingRunsIn(order, Deferred(FakeGraphImportSection.Ungated("Usage reports")));
            usageReports.FailWith = new InvalidOperationException("usage reports blew up");
            var importer = BuildImporter(GatingSettings(), new RecordingImportLastRunStore(), new FixedClock(Now), sentEmail, users, usageReports);

            await CaptureConsole(() => Assert.ThrowsExceptionAsync<InvalidOperationException>(() => importer.GetAndSaveAllGraphData(GatingSettings())));

            CollectionAssert.AreEqual(new[] { "User metadata refresh", "Usage reports", "Sent emails import" }, order);
        }
    }
}

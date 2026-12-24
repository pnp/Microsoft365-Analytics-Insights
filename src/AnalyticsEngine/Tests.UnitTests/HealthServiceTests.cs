extern alias AnalyticsWeb;

using AnalyticsWeb::Web.AnalyticsWeb.Controllers;
using AnalyticsWeb::Web.AnalyticsWeb.Models;
using AnalyticsWeb::Web.AnalyticsWeb.Models.Health;
using Common.Entities;
using Common.Entities.Config;
using Common.Entities.CopilotCosts;
using Common.Entities.Entities.UsageReports;
using DataUtils.AppInsights;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using UnitTests.FakeLoaderClasses;

namespace Tests.UnitTests
{
    /// <summary>
    /// Tests for the Health page's caching policy and its "Data overview" section building - the parts
    /// that used to be locked behind <c>static</c> methods over <c>new AnalyticsEntitiesContext()</c> and
    /// <c>MemoryCache.Default</c>. Everything here runs against <see cref="FakeHealthDataSource"/> and
    /// <see cref="InMemoryHealthCache"/>, so there is no SQL Server, App Insights or Service Bus
    /// dependency. See issue #379.
    ///
    /// The App Insights sections (liveness / exceptions / components) are deliberately not exercised:
    /// they would need a real telemetry endpoint, and their roll-up rules are already covered by
    /// <see cref="HealthRollupTests"/>.
    /// </summary>
    [TestClass]
    public class HealthServiceTests
    {
        private static HealthService Build(FakeHealthDataSource source, InMemoryHealthCache cache)
            => new HealthService(source, cache, costApiHealth: NoCostApiHealth);

        private static Task<CostApiConnectionHealth[]> NoCostApiHealth(AppConfig config, CancellationToken token)
            => Task.FromResult(new CostApiConnectionHealth[0]);

        [TestMethod]
        public async Task CostApiRefusalDegradesHealthEvenWhenSavedConnectionIsConnected()
        {
            var service = new HealthService(new FakeHealthDataSource(), new InMemoryHealthCache(),
                _ => Task.FromResult("connected"),
                (_, __) => Task.FromResult(new[]
                {
                    CostApiHealthReader.Build("graph", "permissionDenied", new CostApiHealth()),
                    CostApiHealthReader.Build("studio", "disabled", null)
                }));
            var components = await service.LoadComponentsAsync(AgentCostHealthConfig(true, false));
            var row = components.ComponentHealth.Single(c => c.Component == "CopilotCostApi");
            Assert.AreEqual("Unhealthy", row.Status);
            Assert.AreEqual("costApi.permissionDenied", row.ReasonKey);
            Assert.IsFalse(components.ComponentHealth.Any(c => c.Component == "CopilotStudioConsumption"));
            Assert.AreEqual("Unhealthy", components.Status);
        }

        [DataTestMethod]
        [DataRow("connected", "Healthy", "agentCostConnection.connected")]
        [DataRow("disconnected", "Degraded", "agentCostConnection.disconnected")]
        [DataRow("reconnectNeeded", "Degraded", "agentCostConnection.reconnectNeeded")]
        [DataRow("adminRoleRequired", "Degraded", "agentCostConnection.adminRoleRequired")]
        public async Task AgentCostConnection_Enabled_ReportsStatusAndRollsUp(
            string connectionStatus, string expectedStatus, string reasonKey)
        {
            var reads = 0;
            var service = new HealthService(new FakeHealthDataSource(), new InMemoryHealthCache(), _ =>
            {
                reads++;
                return Task.FromResult(connectionStatus);
            }, costApiHealth: NoCostApiHealth);
            var config = AgentCostHealthConfig(true, false);

            var components = await service.LoadComponentsAsync(config);
            var row = components.ComponentHealth.Single(c => c.Component == "PowerPlatformConnection");
            Assert.AreEqual(expectedStatus, row.Status);
            Assert.AreEqual(reasonKey, row.ReasonKey);
            Assert.AreEqual(HealthStatusNames.Degraded, components.Status, "Client-secret expiry is unknown even when billing is connected.");

            var summary = await service.LoadSummaryAsync(config);
            Assert.AreEqual(HealthStatusNames.Degraded, summary.OverallStatus);
            if (expectedStatus == HealthStatusNames.Degraded)
                Assert.IsTrue(summary.OverallReasons.Any(r => r.Contains(row.Detail)));
            Assert.AreEqual(1, reads, "The summary must reuse the cached component check.");
        }

        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task AgentCostConnection_CreditsDisabled_OmitsCheckEvenWithAzureCosts(bool azureCosts)
        {
            var reads = 0;
            var service = new HealthService(new FakeHealthDataSource(), new InMemoryHealthCache(),
                _ => { reads++; return Task.FromResult("disconnected"); }, costApiHealth: NoCostApiHealth);
            var components = await service.LoadComponentsAsync(AgentCostHealthConfig(false, azureCosts));
            Assert.AreEqual(0, reads, "Disabled credit tracking must not access the connection store.");
            Assert.IsFalse(components.ComponentHealth.Any(c => c.Component == "PowerPlatformConnection"));
            Assert.AreEqual(HealthStatusNames.Degraded, components.Status, "A running web app is not proof of credential health.");
        }

        [DataTestMethod]
        [DataRow(null)]
        [DataRow("unexpected")]
        public async Task AgentCostConnection_UnreadableOrUnknown_DegradesWithoutLeakingError(string status)
        {
            var service = new HealthService(new FakeHealthDataSource(), new InMemoryHealthCache(),
                _ => status == null
                    ? Task.FromException<string>(new InvalidOperationException("Private diagnostic"))
                    : Task.FromResult(status), costApiHealth: NoCostApiHealth);
            var components = await service.LoadComponentsAsync(AgentCostHealthConfig(true, false));
            var row = components.ComponentHealth.Single(c => c.Component == "PowerPlatformConnection");
            Assert.AreEqual("agentCostConnection.checkFailed", row.ReasonKey);
            Assert.AreEqual(HealthStatusNames.Degraded, components.Status);
            Assert.IsFalse(row.Detail.Contains("Private diagnostic"));
        }

        /// <summary>
        /// A dependency that never answers used to hold its section's single-flight gate - and the Overview, which
        /// waits for that section - for as long as it took: an App Insights query could take over 400 seconds,
        /// longer than App Service lets a request run.
        /// </summary>
        [TestMethod]
        [Timeout(60000)]
        public async Task Components_ADependencyThatNeverAnswers_IsCutOffAtTheSectionDeadline()
        {
            var never = new TaskCompletionSource<string>();
            var service = new HealthService(new FakeHealthDataSource(), new InMemoryHealthCache(), _ => never.Task, TimeSpan.FromMilliseconds(200));

            var load = service.LoadComponentsAsync(AgentCostHealthConfig(true, false));

            Assert.AreSame(load, await Task.WhenAny(load, Task.Delay(TimeSpan.FromSeconds(15))),
                "The section must answer at its deadline, not when the dependency does.");
            var section = await load;
            StringAssert.Contains(section.ComponentHealthError, "Timed out");
            Assert.AreNotEqual(HealthStatusNames.Healthy, section.Status);
        }

        [TestMethod]
        [Timeout(60000)]
        public async Task Components_ATimedOutBuildIsSharedByItsWaiters_AndRetriedOnceItsShortTtlEnds()
        {
            var calls = 0;
            var never = new TaskCompletionSource<string>();
            var reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cache = new InMemoryHealthCache();
            var service = new HealthService(new FakeHealthDataSource(), cache, _ =>
            {
                Interlocked.Increment(ref calls);
                reached.TrySetResult(true);
                return never.Task;
            }, TimeSpan.FromMilliseconds(200));
            var config = AgentCostHealthConfig(true, false);

            var first = service.LoadComponentsAsync(config);
            await reached.Task;
            var second = service.LoadComponentsAsync(config);
            var answers = await Task.WhenAll(first, second);

            Assert.AreEqual(1, calls, "Two callers of a cold section must share one build, even one that times out.");
            Assert.AreSame(answers[0], answers[1]);

            await service.LoadComponentsAsync(config);
            Assert.AreEqual(1, calls, "A section that timed out is not retried by every page load.");

            cache.Advance(TimeSpan.FromSeconds(HealthService.TimedOutCacheSeconds + 1));
            await service.LoadComponentsAsync(config);
            Assert.AreEqual(2, calls, "Once its short TTL has passed, the section is built again - the gate was released.");
        }

        private static AppConfig AgentCostHealthConfig(bool credits, bool azureCosts)
        {
            var config = new TestsAppConfig
            {
                ImportJobSettings = new ImportTaskSettings { CopilotStudioCredits = credits, AzureCostManagement = azureCosts },
                UseClientCertificate = false,
                AppInsightsConnectionString = null,
                TenantGUID = Guid.Empty,
                ClientID = "00000000-0000-0000-0000-000000000000",
                ClientSecret = "synthetic-test-secret"
            };
            config.ConnectionStrings.ServiceBusConnectionString = null;
            return config;
        }

        [DataTestMethod]
        [DataRow("Healthy", "Unhealthy", 5, "Unhealthy", "defaultHealth.failed")]
        [DataRow("Unhealthy", "Healthy", 5, "Unhealthy", null)]
        [DataRow("Healthy", "Healthy", 31, "Degraded", "defaultHealth.stale")]
        [DataRow("Degraded", "Degraded", 5, "Degraded", "defaultHealth.secretExpiryUnknown")]
        public void DefaultCredentialTelemetry_DoesNotHideFailuresOrTreatStaleSuccessAsCurrent(
            string localStatus, string eventStatus, int minutesOld, string expectedStatus, string expectedReason)
        {
            var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var section = new ComponentsSection();
            section.ComponentHealth.Add(new ComponentHealthRow { Component = "Credential", Status = localStatus });
            var reason = eventStatus == "Unhealthy" ? "defaultHealth.failed" : eventStatus == "Degraded"
                ? "defaultHealth.secretExpiryUnknown" : "defaultHealth.certificateValid";
            var table = new AppInsightsQueryTable
            {
                Columns = new[] { "Component", "Status", "ReasonKey", "Detail", "LastSeen" }
                    .Select(n => new AppInsightsQueryColumn { Name = n }).ToList(),
                Rows = new List<List<object>> { new List<object> { "Credential", eventStatus, reason, "synthetic", now.AddMinutes(-minutesOld) } }
            };
            HealthService.ApplyComponentTelemetry(table, section, now);
            var credential = section.ComponentHealth.Single();
            Assert.AreEqual(expectedStatus, credential.Status);
            Assert.AreEqual(expectedReason, credential.ReasonKey);
        }

        #region Caching

        [TestMethod]
        public async Task Data_CachedResult_IsReturnedWithoutRequeryingTheSource()
        {
            var source = new FakeHealthDataSource();
            var cache = new InMemoryHealthCache();
            var service = Build(source, cache);

            var first = await service.LoadDataAsync();
            var second = await service.LoadDataAsync();

            Assert.AreEqual(1, source.CountsCallCount, "the second request must be served from cache");
            Assert.AreSame(first, second);
        }

        [TestMethod]
        public async Task Data_CacheExpired_RequeriesTheSource()
        {
            var source = new FakeHealthDataSource();
            var cache = new InMemoryHealthCache();
            var service = Build(source, cache);

            await service.LoadDataAsync();
            cache.Advance(TimeSpan.FromSeconds(HealthService.CacheSeconds + 1));
            await service.LoadDataAsync();

            Assert.AreEqual(2, source.CountsCallCount, "a stale Health page would hide a failure that has just started");
        }

        [TestMethod]
        public async Task Data_ResultIsCachedEvenWhenItCarriesAnError()
        {
            // Deliberate: caching failures too is what stops a broken database being hammered by every
            // page refresh. If this ever stops being true it should be a conscious decision.
            var source = new FakeHealthDataSource
            {
                CountsResult = new DatabaseCountsResult { DataError = "Login failed for user 'analytics'." }
            };
            var cache = new InMemoryHealthCache();
            var service = Build(source, cache);

            var first = await service.LoadDataAsync();
            var second = await service.LoadDataAsync();

            Assert.AreEqual(HealthStatusNames.Unhealthy, first.Status);
            Assert.AreEqual(1, source.CountsCallCount);
            Assert.AreSame(first, second);
        }

        /// <summary>
        /// The per-section single-flight gates are instance state, so the API must serve every request
        /// from one shared instance. A per-request instance would let a burst of page opens stampede a
        /// cold section with N simultaneous builds - each of which scans the two biggest fact tables.
        /// This asserts the controller's own wiring, so replacing <c>HealthService.Default</c> with
        /// <c>new HealthService(...)</c> in that constructor fails here.
        /// </summary>
        [TestMethod]
        public void DefaultService_IsTheOneEveryRequestIsServedFrom()
        {
            var first = new HealthAPIController();
            var second = new HealthAPIController();

            Assert.AreSame(HealthService.Default, first.Service);
            Assert.AreSame(first.Service, second.Service, "two requests must not each get their own gates");
        }

        /// <summary>
        /// The section's <c>loadedAtUtc</c> is shown on the Health page and must mean "when this load
        /// started", as it always has. Stamping it after the scans would report a time tens of seconds
        /// later on a big tenant, where those scans run to their 20-second command timeout.
        /// </summary>
        [TestMethod]
        public async Task Data_LoadedAtIsStampedBeforeTheScans_NotAfterThem()
        {
            var source = new FakeHealthDataSource { CountsDelay = TimeSpan.FromMilliseconds(250) };
            var service = Build(source, new InMemoryHealthCache());

            var before = DateTime.UtcNow;
            var section = await service.LoadDataAsync();
            var after = DateTime.UtcNow;

            Assert.IsTrue(after - before >= TimeSpan.FromMilliseconds(200), "the fake must actually have been slow for this test to mean anything");
            Assert.IsTrue(section.LoadedAtUtc < before.AddMilliseconds(200),
                $"loadedAtUtc ({section.LoadedAtUtc:O}) was stamped after the scans, not before them (load started {before:O})");
        }

        #endregion

        #region Data section - failure handling

        [TestMethod]
        public async Task Data_DatabaseUnreachable_IsUnhealthyWithoutThrowing()
        {
            var source = new FakeHealthDataSource
            {
                CountsResult = new DatabaseCountsResult { DataError = "A network-related or instance-specific error occurred." }
            };
            var service = Build(source, new InMemoryHealthCache());

            var section = await service.LoadDataAsync();

            Assert.AreEqual(HealthStatusNames.Unhealthy, section.Status);
            Assert.AreEqual(1, section.Reasons.Count);
            StringAssert.Contains(section.Reasons[0], "A network-related or instance-specific error occurred.");
        }

        /// <summary>
        /// A hard connection failure means there is nothing to scan; firing the two heavy fact-table
        /// scans anyway would just make an already-broken page slower.
        /// </summary>
        [TestMethod]
        public async Task Data_DatabaseUnreachable_SkipsTheHeavyVolumeScans()
        {
            var source = new FakeHealthDataSource
            {
                CountsResult = new DatabaseCountsResult { DataError = "database is unreachable" }
            };
            var service = Build(source, new InMemoryHealthCache());

            await service.LoadDataAsync();

            Assert.AreEqual(0, source.RecentVolumeRequests.Count);
        }

        [TestMethod]
        public async Task Data_ScansBothFactTables_WhenTheDatabaseIsReachable()
        {
            var source = new FakeHealthDataSource();
            var service = Build(source, new InMemoryHealthCache());

            await service.LoadDataAsync();

            CollectionAssert.AreEquivalent(new[] { "hits", "audit_events" }, source.RecentVolumeRequests);
        }

        /// <summary>
        /// The DMV counts need VIEW DATABASE STATE, which a locked-down SQL login won't have. Losing them
        /// must not take the rest of the section - especially the "is data still flowing" figures - with it.
        /// </summary>
        [TestMethod]
        public async Task Data_ApproximateCountsUnavailable_KeepsTheVolumeAndTrackedTeamsFigures()
        {
            var source = new FakeHealthDataSource
            {
                CountsResult = new DatabaseCountsResult
                {
                    CountsError = "VIEW DATABASE STATE permission was denied",
                    TeamsBeingTrackedCount = 7,
                }
            };
            source.RecentVolumeByTable["hits"] = new RecentVolumeResult { Last24h = 10, Last7d = 70, Newest = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc) };
            source.RecentVolumeByTable["audit_events"] = new RecentVolumeResult { Last24h = 3, Last7d = 21 };
            var service = Build(source, new InMemoryHealthCache());

            var section = await service.LoadDataAsync();

            Assert.AreEqual(HealthStatusNames.Degraded, section.Status);
            Assert.IsTrue(section.Reasons.Any(r => r.StartsWith("Approximate counts unavailable:")));
            Assert.AreEqual(7, section.TeamsBeingTrackedCount);
            Assert.AreEqual(10, section.HitsLast24h);
            Assert.AreEqual(70, section.HitsLast7d);
            Assert.AreEqual(3, section.AuditEventsLast24h);
            Assert.IsNull(section.RecentVolumeError);
        }

        /// <summary>
        /// ...and the other way round: the bounded volume scans are the ones that time out on a very
        /// large tenant, and losing them must not blank the cheap DMV counts.
        /// </summary>
        [TestMethod]
        public async Task Data_VolumeScanFails_KeepsTheApproximateCountsAndLeavesVolumesUnset()
        {
            var source = new FakeHealthDataSource
            {
                CountsResult = new DatabaseCountsResult { ActivityCount = 12_000_000, HitCount = 500_000, DatabaseSizeMb = 4096 }
            };
            source.RecentVolumeByTable["hits"] = new RecentVolumeResult { Error = "Execution Timeout Expired." };
            source.RecentVolumeByTable["audit_events"] = new RecentVolumeResult { Last24h = 3, Last7d = 21 };
            var service = Build(source, new InMemoryHealthCache());

            var section = await service.LoadDataAsync();

            Assert.AreEqual(HealthStatusNames.Degraded, section.Status);
            Assert.AreEqual(12_000_000, section.ActivityCount);
            Assert.AreEqual(4096, section.DatabaseSizeMb);
            StringAssert.Contains(section.RecentVolumeError, "Execution Timeout Expired.");
            Assert.IsNull(section.HitsLast24h, "a timed-out scan must not be reported as a real zero");
            Assert.AreEqual(3, section.AuditEventsLast24h, "the table that did scan still reports");
        }

        [TestMethod]
        public async Task Data_BothVolumeScansFailWithTheSameError_ReportsItOnce()
        {
            var source = new FakeHealthDataSource();
            source.RecentVolumeByTable["hits"] = new RecentVolumeResult { Error = "Execution Timeout Expired." };
            source.RecentVolumeByTable["audit_events"] = new RecentVolumeResult { Error = "Execution Timeout Expired." };
            var service = Build(source, new InMemoryHealthCache());

            var section = await service.LoadDataAsync();

            Assert.AreEqual("Execution Timeout Expired.", section.RecentVolumeError);
        }

        [TestMethod]
        public async Task Data_EverythingLoads_IsHealthy()
        {
            var source = new FakeHealthDataSource
            {
                CountsResult = new DatabaseCountsResult { ActivityCount = 10, UserCount = 200_000 }
            };
            var service = Build(source, new InMemoryHealthCache());

            var section = await service.LoadDataAsync();

            Assert.AreEqual(HealthStatusNames.Healthy, section.Status);
            CollectionAssert.AreEqual(new[] { "All checks passing." }, section.Reasons);
            Assert.IsTrue(section.CountsAreApproximate);
        }

        #endregion

        #region Data section - Copilot usage-report imports

        [TestMethod]
        public async Task Data_ConcealedIdentities_AreSurfacedAsDegradedWithTheAdminFix()
        {
            var source = new FakeHealthDataSource
            {
                CountsResult = new DatabaseCountsResult
                {
                    CopilotUsageReportImports = new List<CopilotUsageReportImportRow>
                    {
                        new CopilotUsageReportImportRow
                        {
                            ReportName = CopilotUsageReportNames.UsageUserDetail,
                            ImportedUtc = new DateTime(2026, 5, 1, 6, 0, 0, DateTimeKind.Utc),
                            IsUpnObfuscated = true,
                        }
                    }
                }
            };
            var service = Build(source, new InMemoryHealthCache());

            var section = await service.LoadDataAsync();

            Assert.IsTrue(section.CopilotUsageReportsIdentitiesConcealed);
            Assert.AreEqual(HealthStatusNames.Degraded, section.Status);
            // Without the admin-centre instruction this reads exactly like "no Copilot usage in this tenant".
            Assert.IsTrue(section.Reasons.Any(r => r.Contains("Display concealed user, group and site names in all reports")));
        }

        [TestMethod]
        public async Task Data_ConcealedIdentitiesOnADifferentReport_IsNotFlagged()
        {
            // Only the per-user detail report can't be linked to a user when identities are concealed.
            var source = new FakeHealthDataSource
            {
                CountsResult = new DatabaseCountsResult
                {
                    CopilotUsageReportImports = new List<CopilotUsageReportImportRow>
                    {
                        new CopilotUsageReportImportRow
                        {
                            ReportName = "SomeOtherReport",
                            ImportedUtc = new DateTime(2026, 5, 1, 6, 0, 0, DateTimeKind.Utc),
                            IsUpnObfuscated = true,
                        }
                    }
                }
            };
            var service = Build(source, new InMemoryHealthCache());

            var section = await service.LoadDataAsync();

            Assert.IsFalse(section.CopilotUsageReportsIdentitiesConcealed);
            Assert.AreEqual(HealthStatusNames.Healthy, section.Status);
        }

        [TestMethod]
        public async Task Data_CopilotImportErrors_AreListedAndDegradeTheSection()
        {
            var source = new FakeHealthDataSource
            {
                CountsResult = new DatabaseCountsResult
                {
                    CopilotUsageReportImports = new List<CopilotUsageReportImportRow>
                    {
                        new CopilotUsageReportImportRow { ReportName = "ReportA", ImportedUtc = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc), Error = "403 Forbidden" },
                        new CopilotUsageReportImportRow { ReportName = "ReportB", ImportedUtc = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc) },
                    }
                }
            };
            var service = Build(source, new InMemoryHealthCache());

            var section = await service.LoadDataAsync();

            CollectionAssert.AreEqual(new[] { "ReportA: 403 Forbidden" }, section.CopilotUsageReportErrors);
            Assert.AreEqual(HealthStatusNames.Degraded, section.Status);
            Assert.IsTrue(section.Reasons.Any(r => r.Contains("ReportA: 403 Forbidden")));
        }

        [TestMethod]
        public async Task Data_LastCopilotImport_IsTheNewestAcrossReports()
        {
            var newest = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
            var source = new FakeHealthDataSource
            {
                CountsResult = new DatabaseCountsResult
                {
                    CopilotUsageReportImports = new List<CopilotUsageReportImportRow>
                    {
                        new CopilotUsageReportImportRow { ReportName = "ReportA", ImportedUtc = new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc) },
                        new CopilotUsageReportImportRow { ReportName = "ReportB", ImportedUtc = newest },
                        new CopilotUsageReportImportRow { ReportName = "ReportC", ImportedUtc = new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc) },
                    }
                }
            };
            var service = Build(source, new InMemoryHealthCache());

            var section = await service.LoadDataAsync();

            Assert.AreEqual(newest, section.CopilotUsageReportLastImportUtc);
        }

        [TestMethod]
        public async Task Data_NoCopilotImportsRecorded_LeavesTheImportFieldsUnset()
        {
            var service = Build(new FakeHealthDataSource(), new InMemoryHealthCache());

            var section = await service.LoadDataAsync();

            Assert.IsNull(section.CopilotUsageReportLastImportUtc);
            Assert.IsFalse(section.CopilotUsageReportsIdentitiesConcealed);
            Assert.AreEqual(0, section.CopilotUsageReportErrors.Count);
        }

        /// <summary>
        /// #692: builds 1833 to 1846 logged an import of a Cowork report Graph never had, and every one of those
        /// rows carries an error ("Report not available: ..." from #632 onwards). This build never imports it, so
        /// the last such row is frozen; read as current it would keep the Data section degraded for good.
        /// </summary>
        [TestMethod]
        public async Task Data_ARetiredCoworkReportRow_IsIgnored_AndDegradesNothing()
        {
            var current = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
            var source = new FakeHealthDataSource
            {
                CountsResult = new DatabaseCountsResult
                {
                    CopilotUsageReportImports = new List<CopilotUsageReportImportRow>
                    {
                        new CopilotUsageReportImportRow { ReportName = CopilotUsageReportNames.UsageUserDetail, ImportedUtc = current },
                        new CopilotUsageReportImportRow
                        {
                            ReportName = CopilotUsageReportNames.RetiredCoworkUsageUserDetail,
                            // Later than the live report, so it would also have become the "last import".
                            ImportedUtc = current.AddDays(1),
                            Error = "Report not available: BadRequest",
                        },
                    }
                }
            };
            var service = Build(source, new InMemoryHealthCache());

            var section = await service.LoadDataAsync();

            Assert.AreEqual(0, section.CopilotUsageReportErrors.Count, "A report this build never imports is not an error to act on.");
            Assert.AreEqual(current, section.CopilotUsageReportLastImportUtc, "Only reports this build imports date the import.");
            Assert.AreEqual(HealthStatusNames.Healthy, section.Status);
        }

        #endregion

        #region Overview probe row

        [DataTestMethod]
        [DataRow(1L, (long)int.MaxValue, 0, false)]
        [DataRow(1610612735L, (long)int.MaxValue, 749, false)]
        [DataRow(1610612736L, (long)int.MaxValue, 750, true)]
        [DataRow(int.MaxValue - 1L, (long)int.MaxValue, 999, true)]
        [DataRow(1610612736L, long.MaxValue, 0, false)]
        [DataRow(int.MaxValue + 1L, long.MaxValue, 0, false)]
        [DataRow(6917529027641081855L, long.MaxValue, 749, false)]
        [DataRow(6917529027641081856L, long.MaxValue, 750, true)]
        [DataRow(long.MaxValue - 1, long.MaxValue, 999, true)]
        public async Task Overview_ShowsIdentityHeadroomAndWarnsAt75Percent(long identity, long maximum, int tenthsOfPercent, bool warns)
        {
            var source = new FakeHealthDataSource { ProbeResult = new DatabaseProbeResult { CopilotInteractionIdentity = identity, CopilotInteractionIdentityMaximum = maximum } };
            var summary = await Build(source, new InMemoryHealthCache()).LoadSummaryAsync(new TestsAppConfig());

            Assert.AreEqual(tenthsOfPercent / 10m, summary.CopilotInteractionIdUsedPercent);
            Assert.AreEqual(warns, summary.OverallReasons.Contains("copilotInteractionId.capacityWarning"));
            CollectionAssert.DoesNotContain(summary.OverallReasons, "copilotInteractionId.capacityExhausted");
            Assert.AreEqual(0, source.CountsCallCount, "The Overview must never scan interaction rows for identity headroom.");
        }

        [DataTestMethod]
        [DataRow((long)int.MaxValue)]
        [DataRow(long.MaxValue)]
        public async Task Overview_ReportsExhaustedInteractionIdentityAsUnhealthy(long maximum)
        {
            var source = new FakeHealthDataSource
            {
                ProbeResult = new DatabaseProbeResult { CopilotInteractionIdentity = maximum, CopilotInteractionIdentityMaximum = maximum }
            };
            var summary = await Build(source, new InMemoryHealthCache()).LoadSummaryAsync(new TestsAppConfig());

            Assert.AreEqual(100m, summary.CopilotInteractionIdUsedPercent);
            Assert.AreEqual(HealthStatusNames.Unhealthy, summary.OverallStatus);
            CollectionAssert.Contains(summary.OverallReasons, "copilotInteractionId.capacityExhausted");
            CollectionAssert.DoesNotContain(summary.OverallReasons, "copilotInteractionId.capacityWarning");
        }

        [TestMethod]
        public async Task Overview_LeavesUnavailableIdentityHeadroomUnknown()
        {
            var summary = await Build(new FakeHealthDataSource(), new InMemoryHealthCache()).LoadSummaryAsync(new TestsAppConfig());

            Assert.IsNull(summary.CopilotInteractionIdUsedPercent);
            Assert.IsFalse(summary.OverallReasons.Contains("copilotInteractionId.capacityWarning"));
            Assert.AreEqual(HealthStatusNames.Healthy, summary.Sections.Single(s => s.Key == "data").Status);
        }

        [TestMethod]
        public void OverviewDataRow_ReportsUnhealthyWhenTheProbeFailed()
        {
            var failed = HealthDataSectionRules.DataProbeStatus("Login failed for user 'analytics'.");

            Assert.AreEqual("data", failed.Key);
            Assert.AreEqual(HealthStatusNames.Unhealthy, failed.Status);
            StringAssert.Contains(failed.Reasons.Single(), "Login failed for user 'analytics'.");
        }

        [TestMethod]
        public void OverviewDataRow_ReportsHealthyWhenTheProbeSucceeded()
        {
            var ok = HealthDataSectionRules.DataProbeStatus(null);

            Assert.AreEqual("data", ok.Key);
            Assert.AreEqual(HealthStatusNames.Healthy, ok.Status);
            StringAssert.Contains(ok.Reasons.Single(), "Database reachable");
        }

        #endregion

        #region Config section

        [DataTestMethod]
        [DataRow(true, true, true, null, true, true)]
        [DataRow(true, true, true, "contoso-synthetic", false, false)]
        [DataRow(true, false, true, "", true, false)]
        [DataRow(true, true, false, " ", false, true)]
        [DataRow(true, false, false, null, false, false)]
        [DataRow(false, true, true, null, true, true)]
        public async Task Config_DiagnosesOnlyEnabledCapabilitiesWithoutARuntimeSecret(
            bool useCertificate, bool calls, bool teams, string runtimeSecret, bool warnTeams, bool warnCalls)
        {
            const string teamsKey = "health.reason.teamsChannelContentNeedsRuntimeSecret";
            const string callsKey = "health.reason.teamsCallRecordsNeedRuntimeSecret";
            var config = new TestsAppConfig
            {
                UseClientCertificate = useCertificate,
                KeyVaultUrl = null,
                AppInsightsConnectionString = null,
                ClientSecret = runtimeSecret,
                ImportJobSettings = new ImportTaskSettings { GraphTeams = teams, Calls = calls }
            };
            var source = new FakeHealthDataSource
            {
                PendingMigrations = new List<string>(),
                CallWebhookStatus = new CallWebhookStatusResult
                {
                    CallsImportEnabled = calls,
                    WebhookState = calls ? "Active" : "Disabled"
                },
                CallWebhookStatusException = warnCalls ? new InvalidOperationException("The subscription probe should be skipped.") : null
            };
            var service = Build(source, new InMemoryHealthCache());

            var section = await service.LoadConfigAsync(config);
            Assert.IsNull(section.ConfigError);
            Assert.AreEqual(true, section.SchemaUpToDate);
            Assert.AreEqual(warnTeams, section.Reasons.Contains(teamsKey));
            Assert.AreEqual(warnCalls, section.Reasons.Contains(callsKey));
            Assert.AreEqual(warnTeams || warnCalls ? HealthStatusNames.Degraded : HealthStatusNames.Healthy, section.Status);
            Assert.AreEqual(warnCalls ? "MissingRuntimeSecret" : calls ? "Active" : "Disabled", section.WebhookState);

            var summary = await service.LoadSummaryAsync(config);
            Assert.AreEqual(warnTeams, summary.OverallReasons.Contains(teamsKey));
            Assert.AreEqual(warnCalls, summary.OverallReasons.Contains(callsKey));
        }

        [TestMethod]
        public async Task ServiceConfiguration_ReportsMissingCallsSecretBeforeCheckingTheWebhookUrl()
        {
            var status = new SystemStatus(null);
            await status.LoadCallWebhookStatus(new TestsAppConfig
            {
                UseClientCertificate = true,
                ClientSecret = null,
                WebAppURL = null,
                ImportJobSettings = new ImportTaskSettings { Calls = true }
            });

            Assert.AreEqual("MissingRuntimeSecret", status.CallWebhookState.ToString());
            Assert.IsNull(status.CallWebhookStatusDetail);
            Assert.IsNull(status.CallWebhookExpiry);
        }

        [TestMethod]
        public async Task Config_SchemaReadFailure_IsReportedWithoutLosingTheRestOfTheSection()
        {
            var source = new FakeHealthDataSource
            {
                PendingMigrationsException = new InvalidOperationException("Cannot open database"),
                CallWebhookStatus = new CallWebhookStatusResult { CallsImportEnabled = true, WebhookState = "Active" },
            };
            var service = Build(source, new InMemoryHealthCache());

            var section = await service.LoadConfigAsync(new TestsAppConfig());

            StringAssert.Contains(section.SchemaError, "Cannot open database");
            Assert.IsNull(section.SchemaUpToDate, "an unreadable schema is 'unknown', not 'up to date'");
            Assert.IsTrue(section.CallsImportEnabled, "the webhook block still ran");
            Assert.AreEqual("Active", section.WebhookState);
            Assert.AreNotEqual(HealthStatusNames.Healthy, section.Status);
            Assert.IsTrue(section.Reasons.Contains("Some configuration couldn't be read."));
        }

        [TestMethod]
        public async Task Config_WebhookReadFailure_IsReportedAsAConfigError()
        {
            var source = new FakeHealthDataSource
            {
                PendingMigrations = new List<string>(),
                CallWebhookStatusException = new InvalidOperationException("Graph call failed"),
            };
            var service = Build(source, new InMemoryHealthCache());

            var section = await service.LoadConfigAsync(new TestsAppConfig());

            StringAssert.Contains(section.ConfigError, "Graph call failed");
            Assert.AreEqual(true, section.SchemaUpToDate, "the schema check still ran and found nothing pending");
            Assert.AreNotEqual(HealthStatusNames.Healthy, section.Status);
        }

        [TestMethod]
        [DataRow(true, "defaultHealth.sqlUpgradeUnfinished")]
        [DataRow(false, "defaultHealth.sqlSchemaNewer")]
        public async Task Config_ZeroPendingDoesNotHideAnUnfinishedOrNewerSchema(bool checkpoint, string reason)
        {
            var source = new FakeHealthDataSource
            {
                Schema = new Common.Entities.Health.SqlSchemaState(new[] { "a" }, new[] { "a", "b" }, checkpoint)
            };
            var section = await Build(source, new InMemoryHealthCache()).LoadConfigAsync(new TestsAppConfig());
            Assert.AreEqual(false, section.SchemaUpToDate);
            Assert.AreEqual(0, section.PendingMigrations.Count);
            Assert.AreEqual(reason, section.SchemaIssueKey);
            Assert.AreEqual("Unhealthy", section.Status);
            CollectionAssert.Contains(section.Reasons, reason);
        }

        [TestMethod]
        public async Task Config_PendingMigrations_MeanTheSchemaIsBehindTheBuild()
        {
            var source = new FakeHealthDataSource
            {
                PendingMigrations = new List<string> { "202601010000001_SomethingNew" },
            };
            var service = Build(source, new InMemoryHealthCache());

            var section = await service.LoadConfigAsync(new TestsAppConfig());

            Assert.AreEqual(false, section.SchemaUpToDate);
            CollectionAssert.AreEqual(new[] { "202601010000001_SomethingNew" }, section.PendingMigrations);
            Assert.IsNull(section.SchemaError);
        }

        [TestMethod]
        public void AppInsightsSqlCapacityQuery_OnlyCountsCapacityAndReadOnlySqlFailures()
        {
            var query = (string)typeof(HealthService)
                .GetField("QuerySqlCapacityExceptions", BindingFlags.NonPublic | BindingFlags.Static)
                .GetValue(null);

            StringAssert.DoesNotMatch(query, new System.Text.RegularExpressions.Regex("type\\s+contains\\s+\"SqlException\""));
            StringAssert.DoesNotMatch(query, new System.Text.RegularExpressions.Regex("has_any\\s*\\(\\s*\"\\d"),
                "SqlException.Message never contains the error number, so matching bare numbers only adds false positives.");
            StringAssert.Matches(query, new System.Text.RegularExpressions.Regex("\\| where outerMessage has \"read-only\""),
                "The where clause must open with a predicate, not a dangling 'or'.");
            StringAssert.Contains(query, "outerMessage contains \"has reached its size quota\"");
            StringAssert.Contains(query, "innermostMessage contains \"Could not allocate space\"");
            StringAssert.Contains(query, "outerMessage has \"read-only\"");
            StringAssert.Contains(query, "innermostMessage contains \"insufficient disk space\"");
            StringAssert.Contains(query, "outerMessage has \"transaction\" and outerMessage has \"log\" and outerMessage has \"full\"");
        }

        [TestMethod]
        public async Task Config_EveryImportToggleHasAnEnabledImportBadge()
        {
            var importToggleNames = typeof(ImportTaskSettings)
                .GetProperties()
                .Where(property => property.PropertyType == typeof(bool)
                                   && Attribute.IsDefined(
                                       property,
                                       typeof(ImportTaskSettings.ImportPropAttribute)))
                .Select(property => property.Name)
                .OrderBy(name => name)
                .ToArray();

            CollectionAssert.AreEqual(
                importToggleNames,
                HealthService.ImportLabelsBySettingProperty.Keys.OrderBy(name => name).ToArray(),
                "Every public bool ImportTaskSettings import toggle must have a Health page label.");

            var config = new TestsAppConfig
            {
                ImportJobSettings = new ImportTaskSettings(),
            };
            foreach (var propertyName in importToggleNames)
            {
                typeof(ImportTaskSettings).GetProperty(propertyName)
                    .SetValue(config.ImportJobSettings, true);
            }

            var source = new FakeHealthDataSource
            {
                PendingMigrations = new List<string>(),
            };
            var service = Build(source, new InMemoryHealthCache());

            var section = await service.LoadConfigAsync(config);

            CollectionAssert.AreEquivalent(
                HealthService.ImportLabelsBySettingProperty.Values.ToArray(),
                section.EnabledImports.ToArray());
            CollectionAssert.Contains(
                section.EnabledImports,
                "Copilot AI interaction history (tenant-wide unless scoped)");
        }

        #endregion

        #region Constructor guards

        [TestMethod]
        [ExpectedException(typeof(ArgumentNullException))]
        public void Constructor_RejectsAMissingDataSource()
        {
            new HealthService(null, new InMemoryHealthCache());
        }

        [TestMethod]
        [ExpectedException(typeof(ArgumentNullException))]
        public void Constructor_RejectsAMissingCache()
        {
            new HealthService(new FakeHealthDataSource(), null);
        }

        #endregion
    }
}

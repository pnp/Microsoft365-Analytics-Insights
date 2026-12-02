using Common.Entities;
using Common.Entities.Config;
using Common.Entities.CopilotAuditBackfill;
using Common.Entities.State;
using DataUtils;
using DataUtils.Health;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using WebJob.Office365ActivityImporter.Engine;
using WebJob.Office365ActivityImporter.Engine.ActivityAPI;
using WebJob.Office365ActivityImporter.Engine.Entities;
using WebJob.Office365ActivityImporter.Engine.Entities.Serialisation;
using WebJob.Office365ActivityImporter.Engine.Graph;
using WebJob.Office365ActivityImporter.Engine.Graph.Copilot.AuditBackfill;

namespace Tests.UnitTests
{
    [TestClass]
    public partial class CopilotAuditBackfillTests
    {
        [TestMethod]
        public void Slicer_UsesNewestDayFirstAndClampsToRetention()
        {
            var now = new DateTime(2026, 10, 2, 12, 0, 0, DateTimeKind.Utc);
            var start = CopilotAuditBackfillSlicer.ClampStart(new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc), now);
            Assert.AreEqual(now.AddDays(-180), start);

            var slices = CopilotAuditBackfillSlicer.BuildDaySlices(now.AddDays(-2), now);
            Assert.AreEqual(3, slices.Count);
            Assert.AreEqual(now, slices[0].EndUtc);
            Assert.AreEqual(new DateTime(2026, 10, 2, 0, 0, 0, DateTimeKind.Utc), slices[0].StartUtc);
            Assert.AreEqual(4, CopilotAuditBackfillSlicer.SplitForTruncation(new CopilotAuditBackfillSlice
            {
                StartUtc = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc),
                EndUtc = new DateTime(2026, 10, 2, 0, 0, 0, DateTimeKind.Utc),
            }).Count);
        }

        [DataTestMethod]
        [DataRow(AppTokenPermissionAccess.NotGranted, CopilotAuditBackfillPermissionStates.Missing)]
        [DataRow(AppTokenPermissionAccess.NoIdentityToInspect, CopilotAuditBackfillPermissionStates.NoIdentity)]
        public async Task Importer_MissingPermissionFailsOnceBeforeSubmittingQuery(AppTokenPermissionAccess access, string permissionStatus)
        {
            var source = new FakeAuditSearchSource { Access = access };
            var state = await NewStateWithJobAsync();
            var importer = NewImporter(state, source, new CountingPersistence());

            var job = await importer.AdvanceLatestAsync();

            Assert.AreEqual(CopilotAuditBackfillStates.Failed, job.State);
            Assert.AreEqual(CopilotAuditBackfillErrorCodes.MissingPermission, job.LastErrorCode);
            Assert.AreEqual(permissionStatus, job.PermissionStatus);
            Assert.AreEqual(0, source.SubmitCount);
        }

        [TestMethod]
        public async Task Importer_RefusesWhenCopilotAuditImportIsOff()
        {
            var state = await NewStateWithJobAsync();
            var settings = new AppConfig { ImportJobSettings = new ImportTaskSettings { Copilot = false } };
            var importer = new CopilotAuditBackfillImporter(state, new FakeAuditSearchSource(), new CountingPersistence(), settings, NullLogger.Instance);

            var job = await importer.AdvanceLatestAsync();

            Assert.AreEqual(CopilotAuditBackfillStates.Failed, job.State);
            Assert.AreEqual(CopilotAuditBackfillErrorCodes.CopilotImportOff, job.LastErrorCode);
        }

        [TestMethod]
        public async Task Importer_SubmitsUpToFourQueriesBeforePolling()
        {
            var state = await NewStateWithJobAsync(days: 10);
            var source = new FakeAuditSearchSource();
            var importer = NewImporter(state, source, new CountingPersistence());

            await importer.AdvanceLatestAsync();

            Assert.AreEqual(CopilotAuditBackfillImporter.MaxInFlightQueries, source.SubmitCountBeforeFirstPoll);
        }

        [TestMethod]
        public async Task Importer_TruncatedDayIsSplitIntoHoursAndNotImported()
        {
            var state = await NewStateWithJobAsync();
            var source = new FakeAuditSearchSource
            {
                Query = new CopilotAuditSearchQuery { Status = "succeeded" },
                Queries = new Queue<CopilotAuditSearchQuery>(new[] { new CopilotAuditSearchQuery { Status = "succeeded", IsTruncated = true } }),
            };
            var persistence = new CountingPersistence();
            var importer = NewImporter(state, source, persistence);

            var job = await importer.AdvanceLatestAsync();

            Assert.AreEqual(1, job.SlicesSplit);
            Assert.AreEqual(0, persistence.CommitCount);
        }

        [TestMethod]
        public async Task Importer_RetriesFailedSliceWithoutCompletingWhileItIsPending()
        {
            var state = await NewStateWithJobAsync();
            var source = new FakeAuditSearchSource { Query = new CopilotAuditSearchQuery { Status = "failed", Error = "syntheticFailure" } };
            var importer = NewImporter(state, source, new CountingPersistence());

            var job = await importer.AdvanceLatestAsync();

            Assert.AreEqual(CopilotAuditBackfillStates.Running, job.State);
            Assert.AreEqual(1, source.SubmitCount);
            Assert.AreEqual(1, job.PendingSlices.Count);
            Assert.AreEqual(CopilotAuditBackfillErrorCodes.QueryFailed, job.LastErrorCode);
        }

        [TestMethod]
        public async Task Importer_TruncatedHourSplitsIntoQuarterHoursThatKeepTheirRecordsAndStayIncomplete()
        {
            // An hour is no longer the floor: a truncated hour is split like any other parent (and its own
            // partial result discarded, because its children re-read the same window). A quarter-hour that is
            // STILL truncated has nothing narrower to retry with, so the records Graph did return are imported
            // rather than thrown away - and the slice is still recorded as incomplete, because it is.
            var state = new CopilotAuditBackfillStateStore(new InMemoryKeyValueStore(), false, () => new DateTime(2026, 10, 2, 12, 0, 0, DateTimeKind.Utc));
            var job = await state.CreateAsync(new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 10, 1, 1, 0, 0, DateTimeKind.Utc), "admin@contoso.com");
            job.PendingSlices[0].SplitLevel = 2;
            await state.SaveAsync(job);
            var source = new FakeAuditSearchSource { Query = new CopilotAuditSearchQuery { Status = "succeeded", IsTruncated = true } };
            for (var i = 1; i <= 4; i++)
            {
                source.Pages.Enqueue(new CopilotAuditSearchRecordPage
                {
                    Records = new List<CopilotAuditSearchRecord> { SyntheticRecord($"00000000-0000-0000-0000-{i:000000000000}") }
                });
            }
            var persistence = new CountingPersistence();
            var importer = NewImporter(state, source, persistence);

            var cycles = 0;
            do
            {
                job = await importer.AdvanceLatestAsync();
                Assert.IsTrue(++cycles <= 10, "The split hour did not converge.");
            } while (job.IsActive);

            Assert.AreEqual(CopilotAuditBackfillStates.CompletedWithGaps, job.State);
            Assert.AreEqual(1, job.SlicesSplit, "The truncated hour is split, not recorded as a gap.");
            Assert.AreEqual(5, source.SubmitCount, "One hourly query, then one per quarter-hour.");
            Assert.AreEqual(4, source.RecordPagesRead, "Only the quarter-hours' records are read - never the split hour's.");
            Assert.AreEqual(4, persistence.CommitCount);
            Assert.AreEqual(4L, job.RecordsImported, "A truncated quarter-hour keeps the records Graph returned.");
            Assert.AreEqual(0, job.SlicesCompleted, "A truncated slice is incomplete, not completed.");
            Assert.AreEqual(4, job.Gaps.Count);
            Assert.IsTrue(job.Gaps.All(g => g.Incomplete && g.ErrorCode == CopilotAuditBackfillErrorCodes.QueryTruncated));
            var windows = job.Gaps.OrderBy(g => g.StartUtc).ToList();
            Assert.AreEqual(new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc), windows.First().StartUtc);
            Assert.AreEqual(new DateTime(2026, 10, 1, 1, 0, 0, DateTimeKind.Utc), windows.Last().EndUtc);
            for (var i = 0; i < windows.Count; i++)
            {
                Assert.AreEqual(TimeSpan.FromMinutes(15), windows[i].EndUtc - windows[i].StartUtc);
                if (i > 0) Assert.AreEqual(windows[i - 1].EndUtc, windows[i].StartUtc);
            }
            Assert.AreEqual(CopilotAuditBackfillErrorCodes.QueryTruncated, job.LastErrorCode);
        }

        [TestMethod]
        public async Task Importer_ImportsPagedRecordsInBatches()
        {
            var state = await NewStateWithJobAsync();
            var records = Enumerable.Range(1, 12001)
                .Select(i => SyntheticRecord($"00000000-0000-0000-0000-{i:000000000000}"))
                .ToList();
            var source = new FakeAuditSearchSource
            {
                Query = new CopilotAuditSearchQuery { Status = "succeeded" },
                Pages = new Queue<CopilotAuditSearchRecordPage>(new[] { new CopilotAuditSearchRecordPage { Records = records } })
            };
            var persistence = new CountingPersistence();
            var importer = NewImporter(state, source, persistence);

            var job = await importer.AdvanceLatestAsync();

            Assert.AreEqual(CopilotAuditBackfillStates.Completed, job.State);
            Assert.AreEqual(12001, job.RecordsSeen);
            Assert.AreEqual(12001, job.RecordsImported);
            Assert.AreEqual(3, persistence.CommitCount);
            CollectionAssert.AreEqual(new[] { 5000, 5000, 2001 }, persistence.BatchSizes);
        }

        [TestMethod]
        public async Task Importer_CommitsMappedCopilotInteractionsThroughNormalPersistencePath()
        {
            var state = await NewStateWithJobAsync();
            var source = new FakeAuditSearchSource
            {
                Query = new CopilotAuditSearchQuery { Status = "succeeded" },
                Pages = new Queue<CopilotAuditSearchRecordPage>(new[]
                {
                    new CopilotAuditSearchRecordPage
                    {
                        Records = new List<CopilotAuditSearchRecord>
                        {
                            SyntheticRecord(
                                "00000000-0000-0000-0000-000000000014",
                                "\"AppHost\":\"Word\",\"Contexts\":[{\"Id\":\"https://contoso.sharepoint.com/sites/example/Shared Documents/Plan.docx\",\"Type\":\"File\"}],\"AccessedResources\":[{\"Id\":\"resource-1\",\"Name\":\"Plan.docx\",\"Type\":\"File\"}],\"Messages\":[{\"Id\":\"message-1\",\"isPrompt\":true,\"JailbreakDetected\":false}]",
                                "\"AgentName\":\"Copilot Cowork\",\"AppIdentity\":\"Copilot.M365Copilot.CoworkChat\",")
                        }
                    }
                })
            };
            var persistence = new CountingPersistence();
            var importer = NewImporter(state, source, persistence);

            var job = await importer.AdvanceLatestAsync();

            Assert.AreEqual(CopilotAuditBackfillStates.Completed, job.State);
            Assert.AreEqual(1, persistence.CommitCount);
            var content = persistence.LastActivities.Single() as CopilotAuditLogContent;
            Assert.IsNotNull(content);
            Assert.AreEqual("CopilotInteraction", content.Operation);
            Assert.AreEqual("Copilot.M365Copilot.CoworkChat", content.AgentId);
            Assert.AreEqual("Word", content.CopilotEventData.AppHost);
            Assert.AreEqual(1, content.CopilotEventData.Contexts.Count);
            Assert.AreEqual(1, content.CopilotEventData.AccessedResources.Count);
            Assert.AreEqual(1, content.ParsedAuditEvent.Messages.Count);
        }


        [TestMethod]
        public void Query_FromJson_UsesDocumentedLimitExceededFlag()
        {
            var q = CopilotAuditSearchQuery.FromJson("{\"id\":\"q\",\"status\":\"succeeded\",\"isRecordCountLimitExceeded\":true,\"approximateReturnedRecordCount\":10,\"recordCountLimit\":1000000}");
            Assert.IsTrue(q.IsTruncated);

            q = CopilotAuditSearchQuery.FromJson("{\"id\":\"q\",\"status\":\"succeeded\",\"isRecordCountLimitExceeded\":false,\"approximateReturnedRecordCount\":2000000,\"recordCountLimit\":1000000}");
            Assert.IsFalse(q.IsTruncated, "The documented Boolean is authoritative when present.");
        }

        [TestMethod]
        public void Query_FromJson_FallsBackToApproximateCountOnlyWhenFlagIsAbsent()
        {
            var q = CopilotAuditSearchQuery.FromJson("{\"id\":\"q\",\"status\":\"succeeded\",\"approximateReturnedRecordCount\":1000000,\"recordCountLimit\":1000000}");
            Assert.IsTrue(q.IsTruncated);

            q = CopilotAuditSearchQuery.FromJson("{\"id\":\"q\",\"status\":\"succeeded\",\"approximateReturnedRecordCount\":999999,\"recordCountLimit\":1000000}");
            Assert.IsFalse(q.IsTruncated);
        }

        [TestMethod]
        public async Task GraphSource_SubmitQuery_Translates429ToTypedThrottleWithRetryAfter()
        {
            var client = new ManualGraphCallClient(new StaticResponseHandler(_ =>
            {
                var response = new HttpResponseMessage((HttpStatusCode)429) { Content = new StringContent("{}") };
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(123));
                return response;
            }), NullLogger.Instance);
            var source = new GraphCopilotAuditSearchSource(client, null, NullLogger.Instance);

            var ex = await Assert.ThrowsExceptionAsync<CopilotAuditSearchThrottledException>(() =>
                source.SubmitQueryAsync(new CopilotAuditBackfillSlice
                {
                    StartUtc = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc),
                    EndUtc = new DateTime(2026, 10, 2, 0, 0, 0, DateTimeKind.Utc),
                }));

            Assert.AreEqual(123, ex.RetryAfterSeconds);
        }


        [TestMethod]
        [TestCategory("SqlIntegration")]
        public async Task Importer_WithRealSqlPersistence_SkipsOnlyEventsThatAlreadyHaveCopilotMetadata()
        {
            if (Environment.GetEnvironmentVariable("BACKFILL_SYNTHETIC_SQL_SCALE") == "1")
            {
                CreateFreshSyntheticSqlDatabase();
                Assert.ThrowsException<Microsoft.Data.SqlClient.SqlException>(CreateFreshSyntheticSqlDatabase,
                    "Even a dedicated synthetic catalog must never be reused by the evidence runner.");
            }
            var completeId = new Guid("00000000-0000-0000-0000-000000000041");
            var metadataMissingId = new Guid("00000000-0000-0000-0000-000000000042");
            var newId = new Guid("00000000-0000-0000-0000-000000000043");
            var recentMetadataMissingId = new Guid("00000000-0000-0000-0000-000000000044");
            var recentTime = DateTime.UtcNow.AddHours(-2);
            recentTime = recentTime.AddTicks(-(recentTime.Ticks % TimeSpan.TicksPerSecond));
            var existingOperation = "Already imported CopilotInteraction " + Guid.NewGuid().ToString("N");
            var config = new TestsAppConfig
            {
                ImportJobSettings = new ImportTaskSettings { Copilot = true },
                ResolveCopilotResourceMetadata = false,
                DaysBeforeNowToDownload = 7,
            };

            using (var db = TestDb())
            {
                CleanupEvents(db, completeId, metadataMissingId, newId, recentMetadataMissingId);
                db.Database.ExecuteSqlCommand(@"
DECLARE @operationId int = (SELECT id FROM dbo.event_operations WHERE operation_name = @p2);
IF @operationId IS NULL
BEGIN
    INSERT INTO dbo.event_operations (operation_name) VALUES (@p2);
    SET @operationId = SCOPE_IDENTITY();
END
DECLARE @userId int = (SELECT id FROM dbo.users WHERE user_name = @p3);
IF @userId IS NULL
BEGIN
    INSERT INTO dbo.users (user_name, mail, azure_ad_id, postalcode) VALUES (@p3, '', @p4, '');
    SET @userId = SCOPE_IDENTITY();
END
INSERT INTO dbo.audit_events (id, time_stamp, operation_id, user_id)
VALUES (@p0, @p1, @operationId, @userId);
INSERT INTO dbo.audit_events (id, time_stamp, operation_id, user_id)
VALUES (@p5, @p1, @operationId, @userId);
INSERT INTO dbo.audit_events (id, time_stamp, operation_id, user_id)
VALUES (@p6, @p7, @operationId, @userId);
INSERT INTO dbo.copilot_chats (event_id, app_host, user_id, time_stamp)
VALUES (@p0, N'Word', @userId, @p1);",
                    completeId,
                    new DateTime(2026, 9, 1, 10, 0, 0, DateTimeKind.Utc),
                    existingOperation,
                    "jane.doe@contoso.com",
                    "00000000-0000-0000-0000-000000000041",
                    metadataMissingId,
                    recentMetadataMissingId,
                    recentTime);
            }

            var recentRecord = SyntheticRecord(recentMetadataMissingId.ToString());
            recentRecord.CreatedDateTime = recentTime;
            recentRecord.AuditData["CreationTime"] = recentTime.ToString("s") + "Z";
            var state = await NewStateWithJobAsync();
            var source = new FakeAuditSearchSource
            {
                Query = new CopilotAuditSearchQuery { Status = "succeeded" },
                Pages = new Queue<CopilotAuditSearchRecordPage>(new[]
                {
                    new CopilotAuditSearchRecordPage
                    {
                        Records = new List<CopilotAuditSearchRecord>
                        {
                            SyntheticRecord(completeId.ToString()),
                            SyntheticRecord(metadataMissingId.ToString()),
                            SyntheticRecord(newId.ToString()),
                            recentRecord,
                        }
                    }
                })
            };
            var logger = new FakeLoaderClasses.RecordingLogger();
            var persistence = FakeLoaderClasses.OfflineSqlActivityPersistence.Create(logger, config);
            var diagnosticPersistence = new MeasuredScalePersistence(async records =>
            {
                try { return await persistence.CommitAll(records); }
                catch (Exception ex)
                {
                    TestContext.WriteLine(ex.ToString());
                    throw;
                }
            });
            var importer = new CopilotAuditBackfillImporter(state, source, diagnosticPersistence, config, logger,
                () => new DateTime(2026, 10, 2, 12, 0, 0, DateTimeKind.Utc), _ => Task.CompletedTask,
                new SqlCopilotAuditBackfillExistingEventFilter(TestDb));

            var job = await importer.AdvanceLatestAsync();
            if (job.State != CopilotAuditBackfillStates.Completed)
                foreach (var entry in logger.Entries.Where(e => e.Exception != null))
                    TestContext.WriteLine(entry.Exception.ToString());

            using (var db = TestDb())
            {
                var complete = db.AuditEventsCommon.Single(e => e.Id == completeId);
                var recovered = db.CopilotChats.SingleOrDefault(c => c.EventID == metadataMissingId);
                var inserted = db.CopilotChats.SingleOrDefault(c => c.EventID == newId);
                var recentRecovered = db.CopilotChats.SingleOrDefault(c => c.EventID == recentMetadataMissingId);
                Assert.IsNotNull(recovered, "An audit_events row without Copilot metadata must be re-staged for metadata recovery.");
                Assert.IsNotNull(inserted, "The genuinely new backfill record should be committed through the real SQL path.");
                Assert.IsNotNull(recentRecovered, "A recent partial live save in the normal dedup-cache window must also recover its missing Copilot metadata.");
                Assert.AreEqual(new DateTime(2026, 9, 1, 10, 0, 0, DateTimeKind.Utc), complete.TimeStamp, "The complete existing old audit event must be left untouched.");
                Assert.AreEqual(CopilotAuditBackfillStates.Completed, job.State);
                Assert.AreEqual(4, job.RecordsSeen);
                Assert.AreEqual(3, job.RecordsImported);
                Assert.AreEqual(1, job.RecordsAlreadyPresent);
                CleanupEvents(db, completeId, metadataMissingId, newId, recentMetadataMissingId);
            }
        }

        /// <summary>
        /// R1-3: what makes a backfilled interaction complete is the payload's own child rows, not just its chat row. Each kind
        /// the merges write for it is expected; a kind they would not write (a model with no name) is not.
        /// </summary>
        [TestMethod]
        public void Completeness_ExpectsEveryKindOfChildRowThePayloadMakesTheMergesWrite()
        {
            var full = new CopilotAuditLogContent
            {
                CopilotEventData = new CopilotEventData
                {
                    AccessedResources = new List<AccessedResource>
                    {
                        new AccessedResource
                        {
                            Name = "Καλημέρα κόσμε.docx",
                            Type = "File",
                            PolicyDetails = new List<AccessedResourcePolicyDetail> { new AccessedResourcePolicyDetail { PolicyId = "policy-1", PolicyName = "Contoso Finance" } },
                        },
                    },
                    Contexts = new List<Context> { new Context { Id = "https://contoso.sharepoint.com/sites/example/Shared Documents/Καλημέρα κόσμε.docx", Type = "docx" } },
                    AISystemPlugin = new List<AISystemPlugin> { new AISystemPlugin { Id = "BingWebSearch" } },
                },
                ParsedAuditEvent = new WebJob.Office365ActivityImporter.Engine.ActivityAPI.Copilot.CostEstimate.CopilotAuditEvent
                {
                    Messages = new List<WebJob.Office365ActivityImporter.Engine.ActivityAPI.Copilot.CostEstimate.Message>
                    {
                        new WebJob.Office365ActivityImporter.Engine.ActivityAPI.Copilot.CostEstimate.Message { Id = "prompt-1", IsPrompt = true },
                    },
                    ModelTransparencyDetails = new List<WebJob.Office365ActivityImporter.Engine.ActivityAPI.Copilot.CostEstimate.ModelTransparencyDetail>
                    {
                        new WebJob.Office365ActivityImporter.Engine.ActivityAPI.Copilot.CostEstimate.ModelTransparencyDetail { ModelName = "DEEP_LEO" },
                    },
                },
            };
            Assert.AreEqual(CopilotChildRows.AccessedResources | CopilotChildRows.Messages | CopilotChildRows.AiModels
                | CopilotChildRows.Contexts | CopilotChildRows.AiSystemPlugins | CopilotChildRows.DlpMatches,
                CopilotBackfillCompleteness.Expected(full));

            var bare = new CopilotAuditLogContent
            {
                CopilotEventData = new CopilotEventData(),
                ParsedAuditEvent = new WebJob.Office365ActivityImporter.Engine.ActivityAPI.Copilot.CostEstimate.CopilotAuditEvent
                {
                    ModelTransparencyDetails = new List<WebJob.Office365ActivityImporter.Engine.ActivityAPI.Copilot.CostEstimate.ModelTransparencyDetail>
                    {
                        new WebJob.Office365ActivityImporter.Engine.ActivityAPI.Copilot.CostEstimate.ModelTransparencyDetail { ModelName = null },
                    },
                },
            };
            Assert.AreEqual(CopilotChildRows.None, CopilotBackfillCompleteness.Expected(bare),
                "A model with no name writes no row, so nothing is expected: the chat row alone is complete.");
        }

        [TestMethod]
        public async Task Importer_DropsRecordsAlreadyPresentBeforeCommitAndCountsThem()
        {
            var state = await NewStateWithJobAsync();
            var existingId = new Guid("00000000-0000-0000-0000-000000000021");
            var filter = new FakeExistingEventFilter();
            filter.Existing.Add(existingId);
            var source = new FakeAuditSearchSource
            {
                Query = new CopilotAuditSearchQuery { Status = "succeeded" },
                Pages = new Queue<CopilotAuditSearchRecordPage>(new[]
                {
                    new CopilotAuditSearchRecordPage
                    {
                        Records = new List<CopilotAuditSearchRecord>
                        {
                            SyntheticRecord(existingId.ToString()),
                            SyntheticRecord("00000000-0000-0000-0000-000000000022"),
                        }
                    }
                })
            };
            var persistence = new CountingPersistence();
            var importer = new CopilotAuditBackfillImporter(state, source, persistence,
                new AppConfig { ImportJobSettings = new ImportTaskSettings { Copilot = true } }, NullLogger.Instance,
                () => new DateTime(2026, 10, 2, 12, 0, 0, DateTimeKind.Utc), _ => Task.CompletedTask,
                filter);

            var job = await importer.AdvanceLatestAsync();

            Assert.AreEqual(CopilotAuditBackfillStates.Completed, job.State);
            Assert.AreEqual(2, job.RecordsSeen);
            Assert.AreEqual(1, job.RecordsImported);
            Assert.AreEqual(1, job.RecordsAlreadyPresent);
            Assert.AreEqual(1, persistence.CommitCount);
            Assert.AreEqual(new Guid("00000000-0000-0000-0000-000000000022"), persistence.LastActivities.Single().Id);
        }

        [TestMethod]
        public async Task Importer_ThrottledSubmissionPausesWithoutBurningAttempts()
        {
            var state = await NewStateWithJobAsync(days: 3);
            var source = new FakeAuditSearchSource { SubmitFailure = new CopilotAuditSearchThrottledException(3600, null) };
            var importer = NewImporter(state, source, new CountingPersistence());

            var job = await importer.AdvanceLatestAsync();

            Assert.AreEqual(CopilotAuditBackfillStates.Running, job.State);
            Assert.AreEqual(1, source.SubmitCount);
            Assert.AreEqual(0, job.PendingSlices[0].AttemptCount);
            Assert.AreEqual(CopilotAuditBackfillErrorCodes.QueryThrottled, job.LastErrorCode);
            Assert.IsTrue(job.SubmissionsPausedUntilUtc > new DateTime(2026, 10, 2, 12, 0, 0, DateTimeKind.Utc));
        }

        [TestMethod]
        public async Task Importer_BadRequestSubmissionFailsJobAsQueryRejected()
        {
            var state = await NewStateWithJobAsync();
            var source = new FakeAuditSearchSource { SubmitFailure = new GraphHttpException(HttpStatusCode.BadRequest, "https://graph.example", "{}", new Exception("bad"), "POST", null) };
            var importer = NewImporter(state, source, new CountingPersistence());

            var job = await importer.AdvanceLatestAsync();

            Assert.AreEqual(CopilotAuditBackfillStates.Failed, job.State);
            Assert.AreEqual(CopilotAuditBackfillErrorCodes.QueryRejected, job.LastErrorCode);
            Assert.AreEqual(1, source.SubmitCount);
        }

        [TestMethod]
        public async Task Importer_SubmitOutagePausesAndDoesNotCompleteWithPendingSlices()
        {
            var now = new DateTime(2026, 10, 2, 12, 0, 0, DateTimeKind.Utc);
            var state = await NewStateWithJobAsync(days: 3);
            var source = new FakeAuditSearchSource { SubmitFailure = new HttpRequestException("503") };
            var importer = new CopilotAuditBackfillImporter(state, source, new CountingPersistence(),
                new AppConfig { ImportJobSettings = new ImportTaskSettings { Copilot = true } }, NullLogger.Instance,
                () => now, _ => Task.CompletedTask, new FakeExistingEventFilter());

            var job = await importer.AdvanceLatestAsync();

            Assert.AreEqual(CopilotAuditBackfillStates.Running, job.State);
            Assert.AreEqual(1, source.SubmitCount);
            Assert.AreEqual(3, job.PendingSlices.Count);
            Assert.AreEqual(1, job.PendingSlices.Last().AttemptCount);
            Assert.AreEqual(now.AddMinutes(5), job.SubmissionsPausedUntilUtc);
        }

        [TestMethod]
        public async Task Importer_LedgerWriteFailureAfterSuccessfulSubmitLeavesSliceInFlight()
        {
            var now = new DateTime(2026, 10, 2, 12, 0, 0, DateTimeKind.Utc);
            var store = new ThrowingLedgerStore();
            var state = new CopilotAuditBackfillStateStore(store, true, () => now);
            await state.CreateAsync(now.AddDays(-1), now, "admin@contoso.com");
            store.ThrowLedgerWrites = true;
            var source = new FakeAuditSearchSource();
            var importer = new CopilotAuditBackfillImporter(state, source, new CountingPersistence(),
                new AppConfig { ImportJobSettings = new ImportTaskSettings { Copilot = true } }, NullLogger.Instance,
                () => now, _ => Task.CompletedTask, new FakeExistingEventFilter());

            var job = await importer.AdvanceLatestAsync();

            Assert.AreEqual(CopilotAuditBackfillStates.Running, job.State);
            Assert.AreEqual(1, source.SubmitCount);
            Assert.AreEqual(1, job.InFlightSlices.Count);
            Assert.AreEqual("query-1", job.InFlightSlices[0].QueryId);
            Assert.AreEqual(1, job.InFlightSlices[0].AttemptCount);
            Assert.AreEqual(1, job.PendingSlices.Count);
            Assert.AreEqual(0, job.PendingSlices[0].AttemptCount);
        }

        [TestMethod]
        public async Task Importer_SubmissionBudgetPausesAtOneHundredPerRollingDay()
        {
            var now = new DateTime(2026, 10, 2, 12, 0, 0, DateTimeKind.Utc);
            var state = new CopilotAuditBackfillStateStore(new InMemoryKeyValueStore(), false, () => now);
            var job = await state.CreateAsync(now.AddDays(-2), now, "admin@contoso.com");
            await state.SaveSubmissionLedgerAsync(new CopilotAuditBackfillSubmissionLedger
            {
                SubmissionTimestampsUtc = Enumerable.Range(0, CopilotAuditBackfillImporter.DailySubmissionBudget)
                    .Select(i => now.AddHours(-23).AddMinutes(i))
                    .ToList(),
            });
            var source = new FakeAuditSearchSource();
            var importer = new CopilotAuditBackfillImporter(state, source, new CountingPersistence(),
                new AppConfig { ImportJobSettings = new ImportTaskSettings { Copilot = true } }, NullLogger.Instance,
                () => now, _ => Task.CompletedTask, new FakeExistingEventFilter());

            job = await importer.AdvanceLatestAsync();

            Assert.AreEqual(0, source.SubmitCount);
            Assert.IsTrue(job.SubmissionsPausedUntilUtc > now);
        }

        [TestMethod]
        public async Task Importer_SubmissionLedgerSurvivesCancelAndNewJob()
        {
            var now = new DateTime(2026, 10, 2, 12, 0, 0, DateTimeKind.Utc);
            var state = new CopilotAuditBackfillStateStore(new InMemoryKeyValueStore(), true, () => now);
            var first = await state.CreateAsync(now.AddDays(-1), now, "admin@contoso.com");
            await state.SaveSubmissionLedgerAsync(new CopilotAuditBackfillSubmissionLedger
            {
                SubmissionTimestampsUtc = Enumerable.Range(0, CopilotAuditBackfillImporter.DailySubmissionBudget)
                    .Select(i => now.AddHours(-23).AddMinutes(i))
                    .ToList(),
                SubmissionsPausedUntilUtc = now.AddHours(1),
            });
            await state.RequestCancelAsync(first.Id);
            await state.CreateAsync(now.AddDays(-2), now, "admin@contoso.com");
            var source = new FakeAuditSearchSource();
            var importer = new CopilotAuditBackfillImporter(state, source, new CountingPersistence(),
                new AppConfig { ImportJobSettings = new ImportTaskSettings { Copilot = true } }, NullLogger.Instance,
                () => now, _ => Task.CompletedTask, new FakeExistingEventFilter());

            var job = await importer.AdvanceLatestAsync();

            Assert.AreEqual(CopilotAuditBackfillStates.Running, job.State);
            Assert.AreEqual(0, source.SubmitCount);
            Assert.AreEqual(now.AddHours(1), job.SubmissionsPausedUntilUtc);
        }


        [TestMethod]
        public async Task Importer_RetriesUnknownFutureQueryStatusAfterBoundedAge()
        {
            var now = new DateTime(2026, 10, 2, 12, 0, 0, DateTimeKind.Utc);
            var state = new CopilotAuditBackfillStateStore(new InMemoryKeyValueStore(), false, () => now);
            var job = await state.CreateAsync(now.AddDays(-1), now, "admin@contoso.com");
            job.State = CopilotAuditBackfillStates.Running;
            var slice = job.PendingSlices[0];
            job.PendingSlices.Clear();
            slice.QueryId = "query-1";
            slice.SubmittedUtc = now.Subtract(CopilotAuditBackfillImporter.MaxUnknownStatusAge).AddMinutes(-1);
            job.InFlightSlices.Add(slice);
            await state.SaveAsync(job);
            var source = new FakeAuditSearchSource { Query = new CopilotAuditSearchQuery { Status = "unknownFutureValue" } };
            var importer = new CopilotAuditBackfillImporter(state, source, new CountingPersistence(),
                new AppConfig { ImportJobSettings = new ImportTaskSettings { Copilot = true } }, NullLogger.Instance,
                () => now, _ => Task.CompletedTask, new FakeExistingEventFilter());

            job = await importer.AdvanceLatestAsync();

            Assert.AreEqual(0, job.InFlightSlices.Count);
            Assert.IsTrue(job.PendingSlices.Count == 1 || job.Gaps.Count == 1, "The unknown status must be retried or gapped, not left in flight forever.");
            Assert.AreEqual(CopilotAuditBackfillErrorCodes.QueryFailed, job.LastErrorCode);
        }

        [TestMethod]
        public async Task Importer_AgedOutQueryDoesNotShortenLongerSubmissionPause()
        {
            var now = new DateTime(2026, 10, 2, 12, 0, 0, DateTimeKind.Utc);
            var state = new CopilotAuditBackfillStateStore(new InMemoryKeyValueStore(), false, () => now);
            var job = await state.CreateAsync(now.AddDays(-1), now, "admin@contoso.com");
            job.State = CopilotAuditBackfillStates.Running;
            var slice = job.PendingSlices[0];
            job.PendingSlices.Clear();
            slice.QueryId = "query-1";
            slice.SubmittedUtc = now.Subtract(CopilotAuditBackfillImporter.MaxUnknownStatusAge).AddMinutes(-1);
            job.InFlightSlices.Add(slice);
            await state.SaveAsync(job);
            await state.SaveSubmissionLedgerAsync(new CopilotAuditBackfillSubmissionLedger { SubmissionsPausedUntilUtc = now.AddMinutes(15) });
            var source = new FakeAuditSearchSource { Query = new CopilotAuditSearchQuery { Status = "running" } };
            var importer = new CopilotAuditBackfillImporter(state, source, new CountingPersistence(),
                new AppConfig { ImportJobSettings = new ImportTaskSettings { Copilot = true } }, NullLogger.Instance,
                () => now, _ => Task.CompletedTask, new FakeExistingEventFilter());

            job = await importer.AdvanceLatestAsync();
            var ledger = await state.GetSubmissionLedgerAsync();

            Assert.AreEqual(now.AddMinutes(15), ledger.SubmissionsPausedUntilUtc);
        }

        [TestMethod]
        public async Task Importer_RetriesRunningQueryAfterBoundedAge()
        {
            var now = new DateTime(2026, 10, 2, 12, 0, 0, DateTimeKind.Utc);
            var state = new CopilotAuditBackfillStateStore(new InMemoryKeyValueStore(), false, () => now);
            var job = await state.CreateAsync(now.AddDays(-1), now, "admin@contoso.com");
            job.State = CopilotAuditBackfillStates.Running;
            var slice = job.PendingSlices[0];
            job.PendingSlices.Clear();
            slice.QueryId = "query-1";
            slice.SubmittedUtc = now.Subtract(CopilotAuditBackfillImporter.MaxUnknownStatusAge).AddMinutes(-1);
            job.InFlightSlices.Add(slice);
            await state.SaveAsync(job);
            var source = new FakeAuditSearchSource { Query = new CopilotAuditSearchQuery { Status = "running" } };
            var importer = new CopilotAuditBackfillImporter(state, source, new CountingPersistence(),
                new AppConfig { ImportJobSettings = new ImportTaskSettings { Copilot = true } }, NullLogger.Instance,
                () => now, _ => Task.CompletedTask, new FakeExistingEventFilter());

            job = await importer.AdvanceLatestAsync();

            Assert.AreEqual(0, job.InFlightSlices.Count);
            Assert.AreEqual(CopilotAuditBackfillErrorCodes.QueryFailed, job.LastErrorCode);
        }

        [TestMethod]
        public async Task Importer_PausesRecordPagingAtCycleBudgetAndResumesNextLink()
        {
            var state = await NewStateWithJobAsync();
            var source = new FakeAuditSearchSource
            {
                Query = new CopilotAuditSearchQuery { Status = "succeeded" },
                Pages = new Queue<CopilotAuditSearchRecordPage>(new[]
                {
                    new CopilotAuditSearchRecordPage { Records = new List<CopilotAuditSearchRecord> { SyntheticRecord("00000000-0000-0000-0000-000000000031") }, NextLink = "next-page" },
                    new CopilotAuditSearchRecordPage { Records = new List<CopilotAuditSearchRecord> { SyntheticRecord("00000000-0000-0000-0000-000000000032") } },
                })
            };
            var importer = new CopilotAuditBackfillImporter(state, source, new CountingPersistence(),
                new AppConfig { ImportJobSettings = new ImportTaskSettings { Copilot = true } }, NullLogger.Instance,
                () => new DateTime(2026, 10, 2, 12, 0, 0, DateTimeKind.Utc), _ => Task.CompletedTask,
                new FakeExistingEventFilter(), () => source.RecordPagesRead > 0 ? CopilotAuditBackfillImporter.MaxCycleBudget : TimeSpan.Zero);

            var job = await importer.AdvanceLatestAsync();

            Assert.AreEqual(CopilotAuditBackfillStates.Running, job.State);
            Assert.AreEqual("next-page", job.InFlightSlices.Single().RecordsNextLink);
            Assert.IsTrue(job.InFlightSlices.Single().ImportingRecords);
        }

        [TestMethod]
        public async Task Importer_FailsWhenSucceededQueryReturnsOnlyUnrecognisedRecords()
        {
            var state = await NewStateWithJobAsync();
            var source = new FakeAuditSearchSource
            {
                Query = new CopilotAuditSearchQuery { Status = "succeeded" },
                Pages = new Queue<CopilotAuditSearchRecordPage>(new[]
                {
                    new CopilotAuditSearchRecordPage { Records = new List<CopilotAuditSearchRecord> { new CopilotAuditSearchRecord { Id = "x", AuditData = JObject.Parse("{\"Workload\":\"SharePoint\",\"RecordType\":4}") } } }
                })
            };
            var importer = NewImporter(state, source, new CountingPersistence());

            var job = await importer.AdvanceLatestAsync();

            Assert.AreEqual(CopilotAuditBackfillStates.Failed, job.State);
            Assert.AreEqual(CopilotAuditBackfillErrorCodes.UnrecognisedAuditData, job.LastErrorCode);
            Assert.AreEqual(1, job.MappingFailureCounts["notCopilotInteraction"]);
        }

        [TestMethod]
        public async Task SafeRunner_SwallowsBackfillFailureSoLiveActivityImportIsNotMislabelled()
        {
            var called = false;

            await CopilotAuditBackfillSafeRunner.AdvanceSafely(() =>
            {
                called = true;
                throw new CopilotAuditBackfillStateUnavailableException("state unavailable", new InvalidOperationException());
            }, AnalyticsLogger.ConsoleOnlyTracer());

            Assert.IsTrue(called);
        }

        [TestMethod]
        public void HealthSemantics_OptionalBackfillDoesNotTurnRunningOrFailedJobsUnhealthy()
        {
            var now = new DateTime(2026, 10, 4, 12, 0, 0, DateTimeKind.Utc);
            Assert.AreEqual(HealthStatus.Healthy, CopilotAuditBackfillImporter.ResolveHealth(new CopilotAuditBackfillJob { State = CopilotAuditBackfillStates.Running }).Status);
            Assert.AreEqual(HealthStatus.Healthy, CopilotAuditBackfillImporter.ResolveHealth(new CopilotAuditBackfillJob { State = CopilotAuditBackfillStates.Completed }).Status);
            Assert.AreEqual(HealthStatus.Healthy, CopilotAuditBackfillImporter.ResolveHealth(new CopilotAuditBackfillJob { State = CopilotAuditBackfillStates.Cancelled }).Status);
            Assert.AreEqual(HealthStatus.Degraded, CopilotAuditBackfillImporter.ResolveHealth(new CopilotAuditBackfillJob { State = CopilotAuditBackfillStates.CompletedWithGaps, CompletedUtc = now.AddDays(-1) }, now).Status);
            Assert.AreEqual(HealthStatus.Degraded, CopilotAuditBackfillImporter.ResolveHealth(new CopilotAuditBackfillJob { State = CopilotAuditBackfillStates.Failed, LastErrorCode = CopilotAuditBackfillErrorCodes.MissingPermission, CompletedUtc = now.AddDays(-1) }, now).Status);
            var aged = CopilotAuditBackfillImporter.ResolveHealth(new CopilotAuditBackfillJob { State = CopilotAuditBackfillStates.Failed, LastErrorCode = CopilotAuditBackfillErrorCodes.MissingPermission, CompletedUtc = now.AddDays(-8) }, now);
            Assert.AreEqual(HealthStatus.Healthy, aged.Status);
            Assert.AreEqual("copilotAuditBackfill.lastJobOld", aged.ReasonKey);
        }

        [TestMethod]
        public void Mapper_UsesDocumentedAuditDataObjectAndRejectsOtherWorkloads()
        {
            var mapped = CopilotAuditSearchRecordMapper.Map(SyntheticRecord("00000000-0000-0000-0000-000000000003"), NullLogger.Instance);
            Assert.IsNotNull(mapped.Content);
            Assert.IsTrue(mapped.IdMatched);
            Assert.AreEqual(new Guid("00000000-0000-0000-0000-000000000003"), mapped.Content.Id);

            var rejected = CopilotAuditSearchRecordMapper.Map(new CopilotAuditSearchRecord { Id = "x", AuditData = JObject.Parse("{\"Workload\":\"SharePoint\",\"RecordType\":4}") }, NullLogger.Instance);
            Assert.IsNull(rejected.Content);
            Assert.AreEqual("notCopilotInteraction", rejected.ErrorCode);
        }


        [TestMethod]
        public void Mapper_AcceptsDynamicPropertiesAuditDataShapeAndStripsODataMetadata()
        {
            var id = "00000000-0000-0000-0000-000000000051";
            var inner = SyntheticRecord(id).AuditData as JObject;
            inner["@odata.type"] = "#microsoft.graph.security.copilotInteractionAuditRecord";
            var record = SyntheticRecord(id);
            record.AuditData = new JObject
            {
                ["@odata.type"] = "#microsoft.graph.security.auditData",
                ["dynamicProperties"] = inner,
            };

            var mapped = CopilotAuditSearchRecordMapper.Map(record, NullLogger.Instance);

            Assert.IsNotNull(mapped.Content);
            Assert.AreEqual(new Guid(id), mapped.Content.Id);
            Assert.IsFalse(mapped.Content.OriginalImportFileContents.Contains("@odata"));
        }

        [TestMethod]
        public void Mapper_CompletesMissingWorkloadFromGraphRecordWhenPayloadHasCopilotFields()
        {
            var id = "00000000-0000-0000-0000-000000000052";
            var payload = (JObject)SyntheticRecord(id).AuditData.DeepClone();
            payload.Remove("Workload");
            payload.Remove("RecordType");
            payload.Remove("Operation");
            var record = new CopilotAuditSearchRecord
            {
                Id = id,
                CreatedDateTime = new DateTime(2026, 10, 1, 10, 0, 0, DateTimeKind.Utc),
                AuditLogRecordType = "CopilotInteraction",
                Operation = "CopilotInteraction",
                Service = "Copilot",
                UserPrincipalName = "jane.doe@contoso.com",
                AuditData = payload,
            };

            var mapped = CopilotAuditSearchRecordMapper.Map(record, NullLogger.Instance);

            Assert.IsNotNull(mapped.Content);
            Assert.AreEqual("Copilot", mapped.Content.Workload);
            Assert.AreEqual("CopilotInteraction", mapped.Content.Operation);
        }

        [TestMethod]
        public void Mapper_GraphCopilotRecordWithUnrecognisablePayloadUsesStableShapeError()
        {
            var mapped = CopilotAuditSearchRecordMapper.Map(new CopilotAuditSearchRecord
            {
                Id = "00000000-0000-0000-0000-000000000053",
                AuditLogRecordType = "CopilotInteraction",
                Operation = "CopilotInteraction",
                Service = "Copilot",
                UserPrincipalName = "jane.doe@contoso.com",
                AuditData = JObject.Parse("{\"dynamicProperties\":{\"Id\":\"00000000-0000-0000-0000-000000000053\"}}"),
            }, NullLogger.Instance);

            Assert.IsNull(mapped.Content);
            Assert.AreEqual(CopilotAuditBackfillErrorCodes.UnrecognisedAuditData, mapped.ErrorCode);
        }

        [TestMethod]
        public void Mapper_MalformedRecordTypeIsARecordMappingFailureNotASliceException()
        {
            var payload = (JObject)SyntheticRecord("00000000-0000-0000-0000-000000000054").AuditData.DeepClone();
            payload["RecordType"] = "not-an-int";

            var mapped = CopilotAuditSearchRecordMapper.Map(new CopilotAuditSearchRecord
            {
                Id = "00000000-0000-0000-0000-000000000054",
                AuditLogRecordType = "CopilotInteraction",
                Operation = "CopilotInteraction",
                Service = "Copilot",
                UserPrincipalName = "jane.doe@contoso.com",
                AuditData = payload,
            }, NullLogger.Instance);

            Assert.IsNull(mapped.Content);
            Assert.AreEqual("invalidAuditData", mapped.ErrorCode);
        }

        /// <summary>
        /// Issue #659: the backfill sends each payload through the same AuditLogContentDispatcher ->
        /// CopilotAuditLogContent.FromJson as the live import, so an interaction whose
        /// AccessedResources[].PolicyDetails arrives as a JSON string was mapped to "invalidAuditData" and
        /// could not be recovered this way either. It must now map.
        /// </summary>
        [TestMethod]
        public void Mapper_StringEncodedPolicyDetailsMapsInsteadOfInvalidAuditData()
        {
            var id = "00000000-0000-0000-0000-000000000055";
            var record = SyntheticRecord(id);
            record.AuditData["CopilotEventData"]["AccessedResources"] = new JArray(new JObject
            {
                ["Name"] = "Καλημέρα κόσμε.docx",
                ["Type"] = "docx",
                ["Status"] = "failure",
                ["PolicyDetails"] = "[{\"PolicyType\":\"Purview\",\"PolicyOutcomes\":[\"None\"],\"AuditLog\":\"{\\u0022PolicyDetails\\u0022:[],\\u0022AssociatedAdminUnits\\u0022:[]}\"}]",
            });

            var mapped = CopilotAuditSearchRecordMapper.Map(record, NullLogger.Instance);

            Assert.IsNull(mapped.ErrorCode, "A new-shape PolicyDetails must not make the record unmappable.");
            var content = mapped.Content as CopilotAuditLogContent;
            Assert.IsNotNull(content);
            Assert.AreEqual(new Guid(id), content.Id);

            var resource = content.CopilotEventData.AccessedResources.Single();
            Assert.AreEqual("Καλημέρα κόσμε.docx", resource.Name);
            Assert.AreEqual("Purview", resource.PolicyDetails.Single().PolicyType);
            Assert.AreEqual(0, resource.PolicyDetails.Single().AuditLog.PolicyDetails.Count);
            Assert.AreEqual(0, WebJob.Office365ActivityImporter.Engine.ActivityAPI.Dlp.CopilotDlpRules.ExtractMatches(content).Count,
                "A policy evaluation with no effect is not a DLP match, even on a failed resource.");
        }

        [TestMethod]
        public void Mapper_AcceptsDefensiveStringAuditDataForm()
        {
            var id = "00000000-0000-0000-0000-000000000004";
            var record = SyntheticRecord(id);
            record.AuditData = record.AuditData.ToString(Newtonsoft.Json.Formatting.None);

            var mapped = CopilotAuditSearchRecordMapper.Map(record, NullLogger.Instance);

            Assert.IsNotNull(mapped.Content);
            Assert.AreEqual(new Guid(id), mapped.Content.Id);
        }


        private static void CleanupEvents(AnalyticsEntitiesContext db, params Guid[] ids)
        {
            foreach (var id in ids)
            {
                db.Database.ExecuteSqlCommand("DELETE FROM dbo.copilot_chats WHERE event_id = @p0", id);
                db.Database.ExecuteSqlCommand("DELETE FROM dbo.event_meta_general WHERE event_id = @p0", id);
                db.Database.ExecuteSqlCommand("DELETE FROM dbo.audit_events WHERE id = @p0", id);
            }
        }

        // net10: EF looks "name=SPOInsightsEntities" up in ConfigurationManager, which has no App.config behind it
        // on this branch, so the connection string is read from AnalyticsConfig and handed over instead - as
        // AnalyticsEntitiesContext's own constructor does. Still without auto-update, as on main.
        private static AnalyticsEntitiesContext TestDb()
            => new AnalyticsEntitiesContext(
                AnalyticsConfig.ConnectionStrings[AnalyticsEntitiesContext.ConnectionStringName].ConnectionString, false, false);

        private static async Task<CopilotAuditBackfillStateStore> NewStateWithJobAsync(int days = 1)
        {
            var state = new CopilotAuditBackfillStateStore(new InMemoryKeyValueStore(), false, () => new DateTime(2026, 10, 2, 12, 0, 0, DateTimeKind.Utc));
            await state.CreateAsync(new DateTime(2026, 10, 2, 0, 0, 0, DateTimeKind.Utc).AddDays(-days), new DateTime(2026, 10, 2, 0, 0, 0, DateTimeKind.Utc), "admin@contoso.com");
            return state;
        }

        private static CopilotAuditBackfillImporter NewImporter(CopilotAuditBackfillStateStore state, FakeAuditSearchSource source, CountingPersistence persistence)
            => new CopilotAuditBackfillImporter(state, source, persistence,
                new AppConfig { ImportJobSettings = new ImportTaskSettings { Copilot = true } }, NullLogger.Instance,
                () => new DateTime(2026, 10, 2, 12, 0, 0, DateTimeKind.Utc),
                _ => Task.CompletedTask, existingEvents: new FakeExistingEventFilter());

        private static CopilotAuditSearchRecord SyntheticRecord(string id, string copilotEventDataProperties = "\"ThreadId\":\"thread-1\",\"AccessedResources\":[],\"Contexts\":[],\"Messages\":[]", string topLevelProperties = "")
            => new CopilotAuditSearchRecord
            {
                Id = id,
                CreatedDateTime = new DateTime(2026, 10, 1, 10, 0, 0, DateTimeKind.Utc),
                AuditLogRecordType = "microsoft.graph.security.auditLogRecordType",
                Operation = "CopilotInteraction",
                Service = "Copilot",
                UserPrincipalName = "jane.doe@contoso.com",
                AuditData = JObject.Parse("{\"@odata.type\":\"#microsoft.graph.security.auditData\",\"Id\":\"" + id + "\",\"RecordType\":261,\"CreationTime\":\"2026-10-01T10:00:00Z\",\"Operation\":\"CopilotInteraction\",\"Workload\":\"Copilot\",\"UserId\":\"jane.doe@contoso.com\",\"OrganizationId\":\"00000000-0000-0000-0000-000000000000\"," + topLevelProperties + "\"CopilotEventData\":{" + copilotEventDataProperties + "}}")
            };

        private sealed class FakeAuditSearchSource : ICopilotAuditSearchSource
        {
            public AppTokenPermissionAccess Access = AppTokenPermissionAccess.Granted;
            public CopilotAuditSearchQuery Query = new CopilotAuditSearchQuery { Status = "succeeded" };
            public Queue<CopilotAuditSearchQuery> Queries = new Queue<CopilotAuditSearchQuery>();
            public Queue<CopilotAuditSearchRecordPage> Pages = new Queue<CopilotAuditSearchRecordPage>();
            public Exception SubmitFailure;
            public int SubmitCount;
            public int PollCount;
            public int RecordPagesRead;
            public int SubmitCountBeforeFirstPoll;

            public Task<AppTokenPermissionAccess> GetPermissionAccessAsync() => Task.FromResult(Access);

            public Task<CopilotAuditSearchQuery> SubmitQueryAsync(CopilotAuditBackfillSlice slice)
            {
                SubmitCount++;
                if (PollCount == 0) SubmitCountBeforeFirstPoll = SubmitCount;
                if (SubmitFailure != null) throw SubmitFailure;
                return Task.FromResult(new CopilotAuditSearchQuery { Id = "query-" + SubmitCount, Status = "running" });
            }

            public Task<CopilotAuditSearchQuery> GetQueryAsync(string queryId)
            {
                PollCount++;
                var query = Queries.Count > 0 ? Queries.Dequeue() : Query;
                return Task.FromResult(new CopilotAuditSearchQuery
                {
                    Id = queryId,
                    Status = query.Status,
                    Error = query.Error,
                    IsTruncated = query.IsTruncated,
                    ApproximateReturnedRecordCount = query.ApproximateReturnedRecordCount,
                    RecordCountLimit = query.RecordCountLimit,
                });
            }

            public Task<CopilotAuditSearchRecordPage> GetRecordsAsync(string queryId, string nextLink = null)
            {
                RecordPagesRead++;
                return Task.FromResult(Pages.Count > 0 ? Pages.Dequeue() : new CopilotAuditSearchRecordPage());
            }
        }

        private sealed class FakeExistingEventFilter : ICopilotAuditBackfillExistingEventFilter
        {
            public HashSet<Guid> Existing = new HashSet<Guid>();
            public Task<HashSet<Guid>> GetCompletelySavedIdsAsync(IEnumerable<AbstractAuditLogContent> interactions)
                => Task.FromResult(new HashSet<Guid>((interactions ?? Enumerable.Empty<AbstractAuditLogContent>()).Select(a => a.Id).Where(id => Existing.Contains(id))));
        }

        private sealed class ThrowingLedgerStore : IKeyValueStore
        {
            private readonly InMemoryKeyValueStore _inner = new InMemoryKeyValueStore();
            public bool ThrowLedgerWrites;
            public string Description => _inner.Description;
            public Task<string> GetStringAsync(string key, System.Threading.CancellationToken cancellationToken = default)
                => _inner.GetStringAsync(key, cancellationToken);
            public Task SetStringAsync(string key, string value, TimeSpan? timeToLive = null, System.Threading.CancellationToken cancellationToken = default)
            {
                if (ThrowLedgerWrites && key == "SubmissionLedger") throw new InvalidOperationException("ledger unavailable");
                return _inner.SetStringAsync(key, value, timeToLive, cancellationToken);
            }
            public Task<bool> DeleteAsync(string key, System.Threading.CancellationToken cancellationToken = default)
                => _inner.DeleteAsync(key, cancellationToken);
            public Task<bool> ExistsAsync(string key, System.Threading.CancellationToken cancellationToken = default)
                => _inner.ExistsAsync(key, cancellationToken);
        }

        private sealed class StaticResponseHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _response;

            public StaticResponseHandler(Func<HttpRequestMessage, HttpResponseMessage> response)
            {
                _response = response;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(_response(request));
        }

        private sealed class CountingPersistence : IActivityReportPersistenceManager
        {
            public int CommitCount;
            public int LastCount;
            public List<int> BatchSizes = new List<int>();
            public ActivityReportSet LastActivities;

            public Task<ImportStat> CommitAll(ActivityReportSet activities)
            {
                CommitCount++;
                LastCount = activities.Count;
                BatchSizes.Add(activities.Count);
                LastActivities = activities;
                return Task.FromResult(new ImportStat { Imported = activities.Count, Total = activities.Count });
            }
        }
    }
}

using Common.Entities;
using Common.Entities.Config;
using Common.Entities.State;
using Common.Entities.Entities.AgentCosts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DataUtils;
using WebJob.Office365ActivityImporter.Engine;
using WebJob.Office365ActivityImporter.Engine.AgentCosts;

namespace Tests.UnitTests
{
    /// <summary>
    /// Tests for the agent-cost imports: billed Copilot Studio credits from Microsoft's Copilot Credit usage reports and
    /// the licensing API's capacity, and daily Azure spend from Microsoft Cost Management. The usage-report import is in
    /// <c>AgentCostImportTests.CopilotStudioReports.cs</c>.
    ///
    /// These are pure/in-memory - no SQL - because the risky parts of this feature are the parsing
    /// of only-partly-documented response shapes and the arithmetic that turns them into storable rows.
    /// </summary>
    [TestClass]
    public partial class AgentCostImportTests
    {
        private static ILogger Logger => NullLogger.Instance;

        // A deliberately non-Latin agent name. Agent display names come from a customer tenant and are
        // Unicode; the columns that store them are nvarchar, and nothing in the pipeline may assume ASCII.
        private const string GreekAgentName = "Καλημέρα κόσμε";

        #region Harness classification

        [TestMethod]
        public void HarnessClassifier_ProcessAgent_IsTheGitHubCopilotHarness()
        {
            Assert.AreEqual(CopilotStudioHarness.GitHubCopilot,
                CopilotStudioHarnessClassifier.Classify("Process Agent"));

            Assert.AreEqual(CopilotStudioHarness.GitHubCopilot,
                CopilotStudioHarnessClassifier.Classify("  process agent  "),
                "Matching must ignore case and surrounding whitespace - the API's casing is not ours to rely on.");
        }

        [TestMethod]
        public void HarnessClassifier_KnownBillingFeatures_AreStandardOrCopilotChat()
        {
            foreach (var feature in new[] { "Generative answer", "Tenant graph grounding", "Agent action", "Classic answer" })
            {
                Assert.AreEqual(CopilotStudioHarness.StandardOrCopilotChat,
                    CopilotStudioHarnessClassifier.Classify(feature),
                    $"'{feature}' is emitted by both the Standard and Copilot Chat harnesses, so it can only narrow to the pair.");
            }
        }

        [TestMethod]
        public void HarnessClassifier_UnrecognisedFeature_StaysUnknownRatherThanBeingGuessed()
        {
            // The whole point of the Unknown bucket: if Microsoft adds or renames a feature, the spend must
            // show up as visibly unclassified rather than be absorbed into a harness it may not belong to.
            Assert.AreEqual(CopilotStudioHarness.Unknown,
                CopilotStudioHarnessClassifier.Classify("Some Future Feature Microsoft Has Not Invented Yet"));

            Assert.AreEqual(CopilotStudioHarness.Unknown,
                CopilotStudioHarnessClassifier.Classify("Generative answers"),
                "Matching is exact, not a prefix/substring: a near-miss must not be absorbed into an existing bucket.");
        }

        [TestMethod]
        public void HarnessClassifier_NoFeature_IsNotAssessed()
        {
            Assert.AreEqual(CopilotStudioHarness.NotAssessed, CopilotStudioHarnessClassifier.Classify(null));
            Assert.AreEqual(CopilotStudioHarness.NotAssessed, CopilotStudioHarnessClassifier.Classify(string.Empty));
            Assert.AreEqual(CopilotStudioHarness.NotAssessed, CopilotStudioHarnessClassifier.Classify("   "));
        }

        #endregion

        #region Row hashing

        [TestMethod]
        public void RowHasher_NullAndEmptyComponents_DoNotCollide()
        {
            // These are different facts - "Microsoft reported no LLM model" vs "Microsoft reported an empty
            // one" - and they must not share an upsert key, or one would silently overwrite the other.
            var withNull = AgentCostRowHasher.Hash("2026-09-01", "agent", null);
            var withEmpty = AgentCostRowHasher.Hash("2026-09-01", "agent", string.Empty);

            Assert.AreNotEqual(withNull, withEmpty);
        }

        [TestMethod]
        public void RowHasher_ComponentBoundaries_AreRespected()
        {
            // Without a separator that cannot occur in the data, ("ab","c") and ("a","bc") would concatenate
            // to the same string and collide.
            Assert.AreNotEqual(AgentCostRowHasher.Hash("ab", "c"), AgentCostRowHasher.Hash("a", "bc"));
        }

        [TestMethod]
        public void RowHasher_IsStableAndFixedWidth()
        {
            var first = AgentCostRowHasher.Hash("2026-09-01", GreekAgentName, "Generative answer");
            var second = AgentCostRowHasher.Hash("2026-09-01", GreekAgentName, "Generative answer");

            Assert.AreEqual(first, second, "The same dimensions must always produce the same key, or a re-import duplicates.");
            Assert.AreEqual(64, first.Length, "The hash must fit the nvarchar(64) column it is stored in.");
        }

        #endregion

        #region Copilot Studio consumption parsing

        [TestMethod]
        public void CreditParser_Capacity_IsParsed()
        {
            var json = JObject.Parse(@"{
                ""entitlementId"": ""MCSMessages"",
                ""entitlement"": {
                    ""unit"": ""Count"",
                    ""capacity"": {
                        ""entitled"": { ""value"": 25000 },
                        ""consumed"": { ""value"": 4321.5, ""consumptionType"": ""MonthToDate"", ""lastUpdatedOn"": ""2026-09-08T00:00:00Z"" },
                        ""allocated"": { ""value"": 1000 },
                        ""availableQuantity"": 20678.5,
                        ""status"": ""WithinCapacity""
                    },
                    ""payGo"": { ""consumed"": { ""value"": 12 } }
                }
            }");

            var capacity = CopilotStudioCreditParser.ParseCapacity(json);

            Assert.IsNotNull(capacity);
            Assert.AreEqual(25000m, capacity.Entitled);
            Assert.AreEqual(4321.5m, capacity.Consumed);
            Assert.AreEqual("MonthToDate", capacity.ConsumptionType);
            Assert.AreEqual(20678.5m, capacity.Available);
            Assert.AreEqual(12m, capacity.PayAsYouGoConsumed);
            Assert.AreEqual("WithinCapacity", capacity.Status);
        }

        [TestMethod]
        public void CreditParser_NoEntitlement_ReturnsNullSoZeroIsNotInvented()
        {
            // "No entitlement information" and "an entitlement of zero" are different answers.
            Assert.IsNull(CopilotStudioCreditParser.ParseCapacity(JObject.Parse(@"{ ""entitlementId"": ""MCSMessages"" }")));
        }

        #endregion

        #region Mapping and aggregation

        #endregion

        #region Azure cost parsing

        [TestMethod]
        public void AzureParser_ReadsByColumnNameNotPosition()
        {
            // Cost Management does not guarantee column order, and it varies with the grouping requested.
            // Reading positionally would silently swap cost and quantity the first time Azure reorders them.
            var json = JObject.Parse(@"{
                ""properties"": {
                    ""columns"": [
                        { ""name"": ""MeterName"", ""type"": ""String"" },
                        { ""name"": ""UsageDate"", ""type"": ""Number"" },
                        { ""name"": ""PreTaxCost"", ""type"": ""Number"" },
                        { ""name"": ""Currency"", ""type"": ""String"" }
                    ],
                    ""rows"": [
                        [ ""Copilot Studio"", 20260901, 1.2345, ""GBP"" ]
                    ]
                }
            }");

            var rows = AzureCostQueryParser.ParsePage(json);

            Assert.AreEqual(1, rows.Count);
            Assert.AreEqual("Copilot Studio", rows[0].MeterName);
            Assert.AreEqual(1.2345m, rows[0].Cost);
            Assert.AreEqual("GBP", rows[0].Currency);
            Assert.AreEqual(new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc), rows[0].UsageDate);
        }

        [TestMethod]
        public void AzureParser_DailyGranularity_ReturnsTheDateAsAYyyyMmDdNumber()
        {
            // This is the quirk that catches people out: with Daily granularity the usage date arrives as the
            // NUMBER 20260901, not a date string.
            var json = JObject.Parse(@"{ ""properties"": {
                ""columns"": [ { ""name"": ""UsageDate"" }, { ""name"": ""PreTaxCost"" } ],
                ""rows"": [ [ 20260215, 3 ] ] } }");

            Assert.AreEqual(new DateTime(2026, 2, 15), AzureCostQueryParser.ParsePage(json).Single().UsageDate.Date);
        }

        [TestMethod]
        public void AzureParser_IsoDateString_IsAlsoAccepted()
        {
            var json = JObject.Parse(@"{ ""properties"": {
                ""columns"": [ { ""name"": ""UsageDate"" }, { ""name"": ""PreTaxCost"" } ],
                ""rows"": [ [ ""2026-02-15T00:00:00"", 3 ] ] } }");

            Assert.AreEqual(new DateTime(2026, 2, 15), AzureCostQueryParser.ParsePage(json).Single().UsageDate.Date);
        }

        [TestMethod]
        public void AzureParser_RowWithNoUsableDate_IsDroppedNotDatedByGuess()
        {
            // Without a date the row cannot be placed on a timeline or de-duplicated. Storing it against a
            // guessed date would put real money on the wrong day.
            var json = JObject.Parse(@"{ ""properties"": {
                ""columns"": [ { ""name"": ""UsageDate"" }, { ""name"": ""PreTaxCost"" } ],
                ""rows"": [ [ null, 3 ], [ 20260215, 4 ] ] } }");

            var rows = AzureCostQueryParser.ParsePage(json);
            Assert.AreEqual(1, rows.Count);
            Assert.AreEqual(4m, rows[0].Cost);
        }

        [TestMethod]
        public void AzureParser_CostColumnAliases_AreAccepted()
        {
            // The cost column is named differently by agreement type.
            var json = JObject.Parse(@"{ ""properties"": {
                ""columns"": [ { ""name"": ""UsageDate"" }, { ""name"": ""Cost"" } ],
                ""rows"": [ [ 20260215, 9.5 ] ] } }");

            Assert.AreEqual(9.5m, AzureCostQueryParser.ParsePage(json).Single().Cost);
        }

        [TestMethod]
        public void AzureParser_NextLink_IsFoundOnEitherEnvelope()
        {
            Assert.AreEqual("https://contoso.example/next",
                AzureCostQueryParser.GetNextLink(JObject.Parse(@"{ ""properties"": { ""nextLink"": ""https://contoso.example/next"" } }")));

            Assert.IsNull(AzureCostQueryParser.GetNextLink(JObject.Parse(@"{ ""properties"": { ""nextLink"": null } }")));
        }

        [TestMethod]
        public void AzureParser_EmptyResult_IsNotAnError()
        {
            // A filter that matched nothing is a legitimate answer.
            var json = JObject.Parse(@"{ ""properties"": { ""columns"": [ { ""name"": ""UsageDate"" } ], ""rows"": [] } }");
            Assert.AreEqual(0, AzureCostQueryParser.ParsePage(json).Count);
        }

        [DataTestMethod]
        [DataRow(@"{}")]
        [DataRow(@"{ ""properties"": {} }")]
        [DataRow(@"{ ""properties"": { ""columns"": [ { ""name"": ""UsageDate"" } ] } }")]
        [DataRow(@"{ ""properties"": { ""rows"": [] } }")]
        [DataRow(@"{ ""properties"": { ""columns"": [ { ""name"": ""UsageDate"" } ], ""rows"": null } }")]
        [DataRow(@"{ ""properties"": { ""columns"": {}, ""rows"": [] } }")]
        [DataRow(@"{ ""properties"": { ""columns"": [ { ""name"": ""PreTaxCost"" } ], ""rows"": [ [ 5 ] ] } }")]
        public void AzureParser_AResultWithoutItsColumnsOrRows_IsAnIncompleteRead_NotNoSpend(string json)
        {
            // Only an explicit, empty 'rows' array means no spend. Read as "no rows", any of these would let the replace that
            // follows delete the scope's stored window.
            Assert.ThrowsException<AgentCostIncompleteReadException>(() => AzureCostQueryParser.ParsePage(JObject.Parse(json)));
        }

        #endregion

        #region Azure cost mapping

        [TestMethod]
        public void AzureImporter_CostsOnTheSameIdentity_AreSummed()
        {
            var importer = NewAzureImporter(new AzureCostImportSettings { Scopes = new[] { "/subscriptions/x" } });

            var mapped = importer.MapAndAggregate(
                new[]
                {
                    new AzureCostRow { UsageDate = new DateTime(2026, 9, 1), MeterName = "m", Currency = "GBP", Cost = 1.5m, Quantity = 2m },
                    new AzureCostRow { UsageDate = new DateTime(2026, 9, 1), MeterName = "m", Currency = "GBP", Cost = 2.25m, Quantity = 3m },
                },
                "/subscriptions/x", new DateTime(2026, 9, 9), DateTime.UtcNow);

            Assert.AreEqual(1, mapped.Count);
            Assert.AreEqual(3.75m, mapped[0].Cost);
            Assert.AreEqual(5m, mapped[0].Quantity);
        }

        [TestMethod]
        public void AzureImporter_DifferentCurrencies_AreDifferentRows()
        {
            var importer = NewAzureImporter(new AzureCostImportSettings { Scopes = new[] { "/subscriptions/x" } });

            var mapped = importer.MapAndAggregate(
                new[]
                {
                    new AzureCostRow { UsageDate = new DateTime(2026, 9, 1), MeterName = "m", Currency = "GBP", Cost = 1m },
                    new AzureCostRow { UsageDate = new DateTime(2026, 9, 1), MeterName = "m", Currency = "USD", Cost = 1m },
                },
                "/subscriptions/x", new DateTime(2026, 9, 9), DateTime.UtcNow);

            Assert.AreEqual(2, mapped.Count,
                "Amounts in different currencies are different quantities and must never be combined.");
        }

        [TestMethod]
        public void AzureImporter_OpenBillingPeriod_IsFlaggedAsAnEstimate()
        {
            // Azure keeps amending an open period, and only finalises it a few days after it ends.
            Assert.IsTrue(AzureCostImporter.IsStillProvisional(new DateTime(2026, 9, 1), new DateTime(2026, 9, 9)),
                "A day in the current month is still being re-estimated.");

            Assert.IsTrue(AzureCostImporter.IsStillProvisional(new DateTime(2026, 8, 31), new DateTime(2026, 9, 3)),
                "Charges can still change for a few days after the period ends.");

            Assert.IsFalse(AzureCostImporter.IsStillProvisional(new DateTime(2026, 8, 31), new DateTime(2026, 9, 9)),
                "Once the finalisation window has passed the figure is invoiced.");
        }

        [TestMethod]
        public async Task AzureImporter_WithNoScopeConfigured_DeclinesLoudlyInsteadOfSilentlyDoingNothing()
        {
            var store = new RecordingAgentCostStore();
            var importer = new AzureCostImporter(Logger, new ThrowingAzureCostSource(), store, new AzureCostImportSettings());

            var outcome = await importer.ImportAsync();
            var log = outcome.Log;

            Assert.IsFalse(string.IsNullOrEmpty(log.Error),
                "The toggle can be on while the scope setting is missing; that must be recorded, not read as 'no spend'.");
            StringAssert.Contains(log.Error, "AzureCostScopes",
                "The message must name the setting the admin has to fill in.");
            Assert.AreEqual(1, store.Logs.Count, "The outcome must reach agent_cost_import_log.");
            Assert.IsTrue(outcome.IsAuthorisationFailure,
                "A missing setting cannot fix itself, so the cadence gate must back off rather than re-ask every cycle.");
        }

        [TestMethod]
        public async Task AzureSource_TransientGatewayFailure_IsRetriedWithTheSameQuery()
        {
            // The query POST is a read. Before it was flagged replayable, one 503 from Cost Management failed the
            // scope for the whole cycle, where a GET would have been retried.
            const string scope = "/subscriptions/00000000-0000-0000-0000-000000000000";
            var clock = new AutoThrottleHttpClientTests.FakeRetryClock(new DateTimeOffset(2026, 9, 16, 0, 0, 0, TimeSpan.Zero));
            var handler = new RecordingPostHandler(
                new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent(string.Empty) },
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(@"{ ""properties"": { ""columns"": [ { ""name"": ""UsageDate"" }, { ""name"": ""PreTaxCost"" } ],
                        ""rows"": [ [ 20260916, 5 ] ] } }", Encoding.UTF8, "application/json"),
                });

            using (var client = new DataUtils.Http.AutoThrottleHttpClient(handler, Logger, clock) { MaxTotalRetryBudgetSeconds = 600 })
            {
                var source = new AzureCostManagementSource(client, new AzureCostImportSettings { Scopes = new[] { scope } }, Logger);

                var rows = await source.GetDailyCostsAsync(scope, new DateTime(2026, 9, 16), new DateTime(2026, 9, 16));

                Assert.AreEqual(1, rows.Count, "The retried page must be read.");
                Assert.AreEqual(5m, rows[0].Cost);
            }

            Assert.AreEqual(2, handler.Bodies.Count, "The 503 must be retried exactly once.");
            Assert.AreEqual(handler.Bodies[0], handler.Bodies[1], "The retry must re-post the identical query.");
        }

        [DataTestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task AgentCostSources_StalledRetryFailsRatherThanReportingNoData(bool azureCostQuery)
        {
            const string scope = "/subscriptions/00000000-0000-0000-0000-000000000000";
            var day = new DateTime(2026, 9, 16);
            var clock = new AutoThrottleHttpClientTests.FakeRetryClock(new DateTimeOffset(day, TimeSpan.Zero));
            var handler = new AutoThrottleHttpClientTests.PausedRetryHandler(clock, "9");

            using (var client = new DataUtils.Http.AutoThrottleHttpClient(handler, Logger, clock) { MaxTotalRetryBudgetSeconds = 10 })
            {
                Task call = azureCostQuery
                    ? (Task)new AzureCostManagementSource(client, new AzureCostImportSettings { Scopes = new[] { scope } }, Logger)
                        .GetDailyCostsAsync(scope, day, day)
                    : new PowerPlatformLicensingCreditSource(client, Logger).GetCapacityAsync();

                Assert.AreEqual(TimeSpan.FromSeconds(9), clock.Elapsed);
                clock.Advance(TimeSpan.FromSeconds(1));
                Assert.IsTrue(handler.RetryToken.IsCancellationRequested, "The cost source must pass the retry token to its send.");

                var failure = await Assert.ThrowsAsync<HttpRequestException>(() => call);
                Assert.IsInstanceOfType(failure.InnerException, typeof(TimeoutException));
                Assert.AreEqual(2, handler.Requests.Count);
                Assert.IsTrue(handler.Requests.All(request => request.Method == (azureCostQuery ? HttpMethod.Post : HttpMethod.Get)));
            }
        }

        [DataTestMethod]
        [DataRow(1)]
        [DataRow(2)]
        public async Task AzureSource_ABlankOrRowlessSuccess_IsAnIncompleteRead_OnAnyPage(int failingPage)
        {
            const string scope = "/subscriptions/00000000-0000-0000-0000-000000000000";
            var day = new DateTime(2026, 9, 16);
            foreach (var body in new[] { string.Empty, "  ", @"{ ""properties"": { ""columns"": [ { ""name"": ""UsageDate"" } ] } }", @"{ ""id"": ""query"" }" })
            {
                var responses = new List<HttpResponseMessage>();
                if (failingPage == 2)
                {
                    responses.Add(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(@"{ ""properties"": { ""nextLink"": ""https://management.azure.com/next-page"",
                            ""columns"": [ { ""name"": ""UsageDate"" }, { ""name"": ""PreTaxCost"" } ], ""rows"": [ [ 20260916, 5 ] ] } }"),
                    });
                }
                responses.Add(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });

                using (var client = new DataUtils.Http.AutoThrottleHttpClient(new RecordingPostHandler(responses.ToArray()), Logger))
                {
                    var source = new AzureCostManagementSource(client, new AzureCostImportSettings { Scopes = new[] { scope } }, Logger);

                    await Assert.ThrowsExceptionAsync<AgentCostIncompleteReadException>(() => source.GetDailyCostsAsync(scope, day, day),
                        $"Page {failingPage} answered 200 with '{body}': its rows are unknown, so it is not 'no spend'.");
                }
            }
        }

        [TestMethod]
        public async Task AzureSource_TheDocumentedEmptyAnswers_AreNoSpend()
        {
            // The query API documents 204 No Content beside 200 with a QueryResult, and a result whose rows array is empty
            // matched nothing. Both are real answers: no spend in the window.
            const string scope = "/subscriptions/00000000-0000-0000-0000-000000000000";
            var day = new DateTime(2026, 9, 16);
            foreach (var empty in new Func<HttpResponseMessage>[]
            {
                () => new HttpResponseMessage(HttpStatusCode.NoContent) { Content = new StringContent(string.Empty) },
                () => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(@"{ ""properties"": { ""columns"": [ { ""name"": ""UsageDate"" }, { ""name"": ""PreTaxCost"" } ], ""rows"": [] } }"),
                },
            })
            {
                using (var client = new DataUtils.Http.AutoThrottleHttpClient(new RecordingPostHandler(empty()), Logger))
                {
                    var source = new AzureCostManagementSource(client, new AzureCostImportSettings { Scopes = new[] { scope } }, Logger);

                    Assert.AreEqual(0, (await source.GetDailyCostsAsync(scope, day, day)).Count);
                }
            }
        }

        [TestMethod]
        public void AzureQuery_NeverAsksForMoreThanTwoGroupings()
        {
            // Cost Management's QueryDataset schema declares grouping with maxItems: 2 in every API version.
            // A request carrying more is rejected with HTTP 400 - so exceeding it would not degrade the
            // import, it would stop it working entirely, on every run, for every customer.
            var settings = new AzureCostImportSettings
            {
                Scopes = new[] { "/subscriptions/00000000-0000-0000-0000-000000000000" },
                GroupBy = new[] { "ResourceId", "Meter", "ServiceName", "MeterCategory" },
            };

            var source = new AzureCostManagementSource(
                new DataUtils.Http.AutoThrottleHttpClient(false, Logger), settings, Logger);

            var body = JObject.Parse(source.BuildRequestBody(new DateTime(2026, 9, 1), new DateTime(2026, 9, 7)));
            var grouping = (JArray)body["dataset"]["grouping"];

            Assert.IsTrue(grouping.Count <= AzureCostImportSettings.MaxGroupByDimensions,
                $"Cost Management accepts at most {AzureCostImportSettings.MaxGroupByDimensions} groupings, but the "
                + $"request asked for {grouping.Count}.");

            var aggregation = (JObject)body["dataset"]["aggregation"];
            Assert.IsTrue(aggregation.Count <= 2, "The same maxItems: 2 limit applies to aggregation.");
        }

        [DataTestMethod]
        [DataRow("fi-FI")] // ':' time separator is '.'
        [DataRow("th-TH")] // Buddhist calendar: 2026 renders as 2569
        [DataRow("fa-IR")] // Persian calendar
        [DataRow("ar-SA")] // Hijri calendar
        [DataRow("oc-FR")] // 'h' time separator
        public void AzureQuery_TimePeriod_IsTheSameIsoTimestampOnEveryHostCulture(string cultureName)
        {
            // A custom date format takes its ':' separator and its calendar from the CURRENT culture, so on these
            // hosts the request asked Cost Management for "2026-09-01T00.00.00Z", or for the year 2569.
            var source = new AzureCostManagementSource(
                new DataUtils.Http.AutoThrottleHttpClient(false, Logger),
                new AzureCostImportSettings { Scopes = new[] { "/subscriptions/00000000-0000-0000-0000-000000000000" } },
                Logger);

            var previous = Thread.CurrentThread.CurrentCulture;
            try
            {
                Thread.CurrentThread.CurrentCulture = new CultureInfo(cultureName);
                var raw = source.BuildRequestBody(new DateTime(2026, 9, 1), new DateTime(2026, 9, 7));

                // Parsed WITHOUT date handling: Json.NET would otherwise turn the ISO strings into DateTime tokens
                // and re-render them, so the assertion would compare Json.NET's formatting rather than the text
                // this product actually sends.
                var body = Newtonsoft.Json.JsonConvert.DeserializeObject<JObject>(raw,
                    new Newtonsoft.Json.JsonSerializerSettings { DateParseHandling = Newtonsoft.Json.DateParseHandling.None });

                Assert.AreEqual("2026-09-01T00:00:00Z", (string)body["timePeriod"]["from"]);
                Assert.AreEqual("2026-09-07T23:59:59Z", (string)body["timePeriod"]["to"]);
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = previous;
            }
        }

        [DataTestMethod]
        [DataRow("th-TH")]
        [DataRow("fa-IR")]
        public void LicensingQueryDate_IsGregorianOnEveryHostCulture(string cultureName)
        {
            var previous = Thread.CurrentThread.CurrentCulture;
            try
            {
                Thread.CurrentThread.CurrentCulture = new CultureInfo(cultureName);

                Assert.AreEqual("2026-09-01", PowerPlatformLicensingCreditSource.QueryDate(new DateTime(2026, 9, 1)),
                    "An interpolated {date:yyyy-MM-dd} would ask the licensing API for a Buddhist or Persian year.");
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = previous;
            }
        }

        [TestMethod]
        public void RowIdentity_DoesNotChangeWithTheHostCulture_ForAllThreeImports()
        {
            // The usage date is part of every agent-cost upsert key. Formatted in the host culture, the same row
            // would hash differently on a th-TH host than on an en-US one, so a culture change would re-insert
            // rows instead of updating them. Both cultures are set explicitly: computing the baseline under the
            // ambient culture would let the test pass on a th-TH build machine even with the fix reverted.
            var importer = NewAzureImporter(new AzureCostImportSettings { Scopes = new[] { "/subscriptions/x" } });
            var azureRow = NewTaggedRow("Cowork", 10m);
            const string scope = "/subscriptions/00000000-0000-0000-0000-000000000000";
            var day = new DateTime(2026, 9, 16);
            var creditRow = new CopilotStudioReportRow { ResourceId = "a", EnvironmentId = "env-1", Feature = "Generative answer", BilledCredits = 1m, ConsumptionDate = day };

            Func<string[]> hashes = () =>
            {
                var slices = new CopilotStudioCreditImporter.SliceAggregator(day, day);
                slices.Add(creditRow);
                return new[]
                {
                    importer.MapAndAggregate(new[] { azureRow }, scope, day, DateTime.UtcNow).Single().RowHash,
                    slices.ToRows(null, DateTime.UtcNow).Single().DimensionHash,
                };
            };

            var previous = Thread.CurrentThread.CurrentCulture;
            try
            {
                Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
                var invariant = hashes();

                Thread.CurrentThread.CurrentCulture = new CultureInfo("th-TH");
                var thai = hashes();

                Assert.AreEqual(invariant[0], thai[0], "The Azure cost row identity must be calendar-independent.");
                Assert.AreEqual(invariant[1], thai[1], "The per-agent credit row identity must be calendar-independent.");
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = previous;
            }
        }

        [TestMethod]
        public void AzureQuery_DefaultGrouping_KeepsTheDimensionsOtherFieldsCanBeRecoveredFrom()
        {
            // ResourceId is preferred over ServiceName because the subscription and resource group can be
            // parsed back out of it, so two groupings still yield four dimensions.
            CollectionAssert.Contains(AzureCostImportSettings.DefaultGroupBy.ToList(), "ResourceId");

            const string resourceId =
                "/subscriptions/00000000-0000-0000-0000-000000000001/resourceGroups/contoso-rg/providers/Microsoft.Foo/bar/baz";

            Assert.AreEqual("00000000-0000-0000-0000-000000000001",
                AzureCostImporter.SubscriptionIdFromResourceId(resourceId));
            Assert.AreEqual("contoso-rg", AzureCostImporter.ResourceGroupFromResourceId(resourceId));

            // Azure is not case-consistent about this segment.
            Assert.AreEqual("contoso-rg",
                AzureCostImporter.ResourceGroupFromResourceId(resourceId.Replace("resourceGroups", "resourcegroups")));

            Assert.IsNull(AzureCostImporter.SubscriptionIdFromResourceId(null));
            Assert.IsNull(AzureCostImporter.ResourceGroupFromResourceId("not-a-resource-id"));
        }

        [TestMethod]
        public void AzureQuery_TagGrouping_IsSentAsATagKeyClauseNotADimension()
        {
            // "TagKey:<name>" is the only way the query API returns tags at all. Sent as a Dimension it would
            // be rejected as an unknown dimension, and the tag columns would never come back.
            var settings = new AzureCostImportSettings
            {
                Scopes = new[] { "/subscriptions/00000000-0000-0000-0000-000000000000" },
                GroupBy = new[] { "ResourceId", "TagKey:serviceName" },
            };

            var source = new AzureCostManagementSource(
                new DataUtils.Http.AutoThrottleHttpClient(false, Logger), settings, Logger);

            var body = JObject.Parse(source.BuildRequestBody(new DateTime(2026, 9, 1), new DateTime(2026, 9, 7)));
            var grouping = (JArray)body["dataset"]["grouping"];

            Assert.AreEqual(2, grouping.Count, "A tag grouping is one clause, not two - it returns two COLUMNS.");
            Assert.AreEqual("Dimension", (string)grouping[0]["type"]);
            Assert.AreEqual("ResourceId", (string)grouping[0]["name"]);
            Assert.AreEqual("TagKey", (string)grouping[1]["type"],
                "A TagKey: entry must become a TagKey clause; as a Dimension the API rejects it.");
            Assert.AreEqual("serviceName", (string)grouping[1]["name"],
                "The prefix must be stripped, leaving the bare tag name.");

            // A plain dimension must be untouched by the prefix handling.
            Assert.AreEqual("Dimension", (string)AzureCostManagementSource.GroupByClause("Meter")["type"]);

            // "TagKey:" with nothing after it is a misconfiguration; treating it as a tag would ask Azure to
            // group by a nameless tag. Falling back to a dimension surfaces it as a clear API error instead.
            Assert.AreEqual("Dimension", (string)AzureCostManagementSource.GroupByClause("TagKey:")["type"]);
        }

        [TestMethod]
        public void AzureParser_TagColumns_AreReadFromTagKeyAndTagValue()
        {
            // Grouping by a tag returns the fixed columns TagKey and TagValue - NOT a column named after the
            // tag. Reading a column named after the tag instead would collide with the identically-named
            // dimension (the column index is case-insensitive, so "serviceName" and "ServiceName" are one key).
            var json = JObject.Parse(@"{ ""properties"": {
                ""columns"": [ { ""name"": ""UsageDate"" }, { ""name"": ""TagKey"" }, { ""name"": ""TagValue"" },
                               { ""name"": ""ServiceName"" }, { ""name"": ""PreTaxCost"" } ],
                ""rows"": [ [ 20260916, ""serviceName"", ""Cowork"", ""Microsoft Copilot Studio"", 100 ] ] } }");

            var row = AzureCostQueryParser.ParsePage(json).Single();

            Assert.AreEqual("serviceName", row.TagKey);
            Assert.AreEqual("Cowork", row.TagValue);
            Assert.AreEqual("Microsoft Copilot Studio", row.ServiceName,
                "The tag must not be read into the service name, nor the service name into the tag.");
        }

        [TestMethod]
        public void AzureParser_UntaggedRowInATagGroupedQuery_LeavesTheTagValueNull()
        {
            // Cost Management returns everything untagged as a row with an empty tag value. That is a real
            // answer ("this spend is not Cowork"), so the row must survive rather than be dropped.
            var json = JObject.Parse(@"{ ""properties"": {
                ""columns"": [ { ""name"": ""UsageDate"" }, { ""name"": ""TagKey"" }, { ""name"": ""TagValue"" },
                               { ""name"": ""PreTaxCost"" } ],
                ""rows"": [ [ 20260916, """", """", 7 ] ] } }");

            var row = AzureCostQueryParser.ParsePage(json).Single();

            Assert.IsNull(row.TagValue);
            Assert.AreEqual(7m, row.Cost, "An untagged row still carries real spend and must not be discarded.");
        }

        [TestMethod]
        public void AzureImporter_RowsDifferingOnlyByTag_AreKeptApartNotSummed()
        {
            // This is the whole point of the feature. Microsoft bills Cowork, Work IQ API and Copilot Studio
            // through ONE meter on ONE resource, so with a tag grouping the ONLY difference between these two
            // rows is the tag. If the upsert key ignored it they would collapse into a single 30-credit row
            // and the split the tag grouping was configured to get would be destroyed.
            var rows = new[]
            {
                NewTaggedRow("Cowork", 10m),
                NewTaggedRow("WorkIQAPI", 20m),
            };

            var importer = NewAzureImporter(new AzureCostImportSettings { Scopes = new[] { "/subscriptions/x" } });

            var mapped = importer.MapAndAggregate(
                rows, "/subscriptions/00000000-0000-0000-0000-000000000000",
                new DateTime(2026, 9, 16), DateTime.UtcNow);

            Assert.AreEqual(2, mapped.Count, "Two tag values must produce two rows, not one summed row.");
            Assert.AreEqual(2, mapped.Select(r => r.RowHash).Distinct().Count(),
                "The upsert key must include the tag, or the second row silently replaces the first.");

            var cowork = mapped.Single(r => r.TagValue == "Cowork");
            Assert.AreEqual(10m, cowork.Cost);
            Assert.AreEqual("serviceName", cowork.TagKey);
            Assert.AreEqual(20m, mapped.Single(r => r.TagValue == "WorkIQAPI").Cost);
        }

        private static AzureCostRow NewTaggedRow(string tagValue, decimal cost)
        {
            return new AzureCostRow
            {
                UsageDate = new DateTime(2026, 9, 16),
                ResourceId = "/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/rg"
                    + "/providers/Microsoft.PowerPlatform/accounts/Contoso All Users Policy",
                ServiceName = "Microsoft Copilot Studio",
                MeterName = "Pay As You Go Copilot Credit",
                Currency = "USD",
                Cost = cost,
                TagKey = "serviceName",
                TagValue = tagValue,
            };
        }

        [TestMethod]
        public void AzureImporter_RefreshWindow_CoversEverythingStillProvisional()
        {
            // The trailing-days setting and the "still provisional" rule are different spans. If the window
            // were only the former, a charge dated the 1st would stop being re-read on the 5th while still
            // being labelled an estimate until the 5th of the NEXT month - frozen at its first value for ever.
            var today = new DateTime(2026, 9, 20);
            var earliest = AzureCostImporter.EarliestStillProvisionalDate(today);

            Assert.IsTrue(AzureCostImporter.IsStillProvisional(earliest, today),
                "The earliest refreshed date must itself still be provisional.");
            Assert.IsFalse(AzureCostImporter.IsStillProvisional(earliest.AddDays(-1), today),
                "And the day before it must not be - otherwise the window is too narrow.");

            // Inside the finalisation lag the previous month is still open, so it must still be refreshed.
            var earlyInMonth = new DateTime(2026, 9, 3);
            Assert.AreEqual(new DateTime(2026, 8, 1), AzureCostImporter.EarliestStillProvisionalDate(earlyInMonth));
        }

        [TestMethod]
        public void CreditParser_CapacityWithPayGoEntitledButNoConsumed_LeavesConsumedNull()
        {
            // The live-tenant shape: payGo carries "entitled" and no "consumed". Reporting entitled as
            // consumed would be a straightforward lie on a spend page, so it must stay null.
            var json = JObject.Parse(@"{
                ""entitlement"": {
                    ""capacity"": {
                        ""entitled"": { ""value"": 25000.0 },
                        ""consumed"": { ""value"": 0.0, ""consumptionType"": ""NotSpecified"", ""writeOff"": 0.0 },
                        ""allocated"": { ""value"": 0.0, ""autoAllocated"": 0.0 },
                        ""availableQuantity"": 25000.0,
                        ""status"": ""WithinCapacity""
                    },
                    ""payGo"": { ""entitled"": { ""value"": 0.0 } }
                },
                ""entitlementId"": ""MCSMessages""
            }");

            var capacity = CopilotStudioCreditParser.ParseCapacity(json);

            Assert.AreEqual(25000m, capacity.Entitled);
            Assert.AreEqual(0m, capacity.Consumed);
            Assert.AreEqual(25000m, capacity.Available);
            Assert.AreEqual("WithinCapacity", capacity.Status);
            Assert.IsNull(capacity.PayAsYouGoConsumed,
                "payGo.entitled must NOT be reported as payGo consumption.");
        }

        [TestMethod]
        public async Task Phase_ConstructionFailureIsReportedWithoutExceptionText()
        {
            var settings = new AppConfig { ImportJobSettings = new ImportTaskSettings { CopilotStudioCredits = true } };
            string recorded = null;
            await new AgentCostImportPhase(Logger, settings, new InMemoryImportLastRunStore(),
                () => throw new InvalidOperationException("Synthetic confidential diagnostic"),
                () => throw new AssertFailedException("Azure import is disabled."),
                creditConnectionVersion: () => Task.FromResult("synthetic-generation"),
                creditHealth: (version, failure) => { recorded = failure; return Task.CompletedTask; }).RunAsync();
            Assert.AreEqual("sourceFailure", recorded);
        }

        [TestMethod]
        public void ConnectionRequiredKey_IsTheOneTheImporterAndPortalShare()
        {
            Assert.AreEqual(AgentCostDelegatedHttpClient.ConnectionRequiredDiagnostic, AgentCostImportNames.ConnectionRequired);
        }

        [TestMethod]
        public void ImportOutcome_SeparatesRefusedFromTransient()
        {
            var refused = new AgentCostImportOutcome(new AgentCostImportLog { Error = "403" }, isAuthorisationFailure: true);
            var transient = new AgentCostImportOutcome(new AgentCostImportLog { Error = "timeout" });
            var ok = new AgentCostImportOutcome(new AgentCostImportLog());

            Assert.IsTrue(refused.IsAuthorisationFailure);
            Assert.IsFalse(refused.IsTransientFailure, "A refusal is not transient.");
            Assert.IsTrue(transient.IsTransientFailure);
            Assert.IsFalse(transient.IsAuthorisationFailure);
            Assert.IsFalse(ok.IsTransientFailure, "A success is not a failure of any kind.");
            Assert.IsTrue(ok.Succeeded);
        }

        [TestMethod]
        public async Task AzureImporter_OverlappingScopes_AreRejectedBeforeAnyBillingReadOrWrite()
        {
            var store = new RecordingAgentCostStore();
            var settings = new AzureCostImportSettings
            {
                Scopes = new[] { "/subscriptions/contoso", "/SUBSCRIPTIONS/contoso/resourceGroups/finance/" },
            };

            var outcome = await new AzureCostImporter(Logger, new ThrowingAzureCostSource(), store, settings).ImportAsync();

            Assert.IsTrue(outcome.IsConfigurationFailure, "A scope overlap needs a configuration correction, not a transient retry.");
            Assert.AreEqual("agentCosts.import.overlappingAzureScopes", outcome.Log.Error);
            Assert.AreEqual(0, store.AzureReplaceCalls.Count, "Reject the whole configuration before changing any scope.");
            Assert.AreEqual(0, store.Costs.Count);
            Assert.AreEqual(1, store.Logs.Count);
        }

        [DataTestMethod]
        [DataRow("/subscriptions/contoso", "/subscriptions/CONTOSO/", true)]
        [DataRow("/subscriptions/contoso", "/subscriptions/contoso/resourceGroups/finance", true)]
        [DataRow("/providers/Microsoft.Management/managementGroups/contoso", "/subscriptions/contoso", true)]
        [DataRow("/providers/Microsoft.Billing/billingAccounts/contoso", "/providers/Microsoft.Billing/billingAccounts/fabrikam", true)]
        [DataRow("/subscriptions/contoso/resourceGroups/finance", "/subscriptions/contoso/resourceGroups/operations", false)]
        [DataRow("/subscriptions/contoso", "/subscriptions/contoso-other", false)]
        public async Task AzureImporter_OnlyProvablyDisjointScopeSetsReachTheSource(string first, string second, bool ambiguous)
        {
            var source = new PerScopeAzureCostSource();
            var store = new RecordingAgentCostStore();
            var outcome = await new AzureCostImporter(Logger, source, store,
                new AzureCostImportSettings { Scopes = new[] { first, second } }).ImportAsync();

            Assert.AreEqual(ambiguous, outcome.IsConfigurationFailure);
            Assert.AreEqual(!ambiguous, outcome.Succeeded);
            Assert.AreEqual(ambiguous ? 0 : 2, source.Calls.Select(c => c.Item1).Distinct().Count());
            Assert.AreEqual(ambiguous ? 0 : 2, store.AzureReplaceCalls.Select(c => c.Item1).Distinct().Count());
        }

        [TestMethod]
        public async Task AzureImporter_OneScopeRefusedAndAnotherTransient_IsNotTreatedAsRefused()
        {
            // Both scopes fail, so an "errors.Count == Scopes.Count" test would call the whole run refused
            // and back off for a day - suppressing the retry the timeout deserves.
            var settings = new AzureCostImportSettings { Scopes = new[] { "/subscriptions/a", "/subscriptions/b" } };
            var source = new PerScopeAzureCostSource
            {
                Failures =
                {
                    { "/subscriptions/a", new AgentCostAuthorisationException("refused") },
                    { "/subscriptions/b", new InvalidOperationException("timeout") },
                },
            };

            var outcome = await new AzureCostImporter(Logger, source, new RecordingAgentCostStore(), settings).ImportAsync();

            Assert.IsFalse(outcome.Succeeded);
            Assert.IsFalse(outcome.IsAuthorisationFailure,
                "A transient failure alongside a refusal must still earn a prompt retry.");
        }

        [TestMethod]
        public async Task AzureImporter_EveryScopeRefused_BacksOff()
        {
            var settings = new AzureCostImportSettings { Scopes = new[] { "/subscriptions/a", "/subscriptions/b" } };
            var source = new PerScopeAzureCostSource
            {
                Failures =
                {
                    { "/subscriptions/a", new AgentCostAuthorisationException("refused") },
                    { "/subscriptions/b", new AgentCostAuthorisationException("refused") },
                },
            };

            var outcome = await new AzureCostImporter(Logger, source, new RecordingAgentCostStore(), settings).ImportAsync();

            Assert.IsTrue(outcome.IsAuthorisationFailure,
                "Retrying cannot fix a role assignment, so an all-refused run waits for the normal interval.");
        }

        [TestMethod]
        public void AzureImporter_RefreshWindow_ReachesPastAPeriodsCloseSoItIsReadWhileFinal()
        {
            // If the window contracted the moment a period stopped being provisional, that period would never
            // once be read as final: its rows would keep their last estimate and stay flagged "estimate" for
            // ever, and any adjustment Azure made at close would be missed.
            var closesOn = new DateTime(2026, 9, 1).AddDays(AzureCostImporter.BillingPeriodFinalisationLagDays);

            // The day after August closes, August must still be in the refresh window...
            var dayAfterClose = closesOn.AddDays(1);
            Assert.IsFalse(AzureCostImporter.IsStillProvisional(new DateTime(2026, 8, 1), dayAfterClose),
                "August is final by this date.");
            Assert.AreEqual(new DateTime(2026, 8, 1), AzureCostImporter.EarliestRefreshDate(dayAfterClose),
                "...so it must still be re-read, in order to be stored as final.");

            // ...and later in the month it correctly drops out.
            Assert.AreEqual(new DateTime(2026, 9, 1), AzureCostImporter.EarliestRefreshDate(new DateTime(2026, 9, 20)));
        }

        [TestMethod]
        public async Task AzureImporter_ReplacesEachScopeAndWindowRatherThanOnlyAdding()
        {
            // A Cost Management result is a complete snapshot of its scope and window. Upserting only would
            // leave superseded rows behind, so narrowing the meter filter would keep the old wider rows and
            // changing the grouping would store the same money twice - both looking like a rise in spend.
            var settings = new AzureCostImportSettings { Scopes = new[] { "/subscriptions/a" } };
            var store = new RecordingAgentCostStore();
            var source = new PerScopeAzureCostSource();

            // A fixed date on which the window already covers the latest closed period, so it needs no catch-up read.
            await new AzureCostImporter(Logger, source, store, settings,
                new FixedClock(new DateTime(2026, 9, 7, 6, 0, 0, DateTimeKind.Utc))).ImportAsync();

            Assert.AreEqual(1, store.AzureReplaceCalls.Count, "The write must go through the replace path.");
            Assert.AreEqual("/subscriptions/a", store.AzureReplaceCalls[0].Item1,
                "The scope must be passed, or the replace could delete another scope's rows.");
            Assert.IsNotNull(store.AzureReplaceCalls[0].Item2, "The window must be passed even when no rows came back.");
        }

        [TestMethod]
        public async Task AzureImporter_APeriodNotYetReadWhileFinal_IsStillReadAfterItsPostCloseDays()
        {
            // The previous period used to leave the window on the 9th whether or not a run on the 6th-8th had
            // succeeded. If none had, its rows kept their last estimate - and is_estimated = 1 - for ever.
            const string scope = "/subscriptions/00000000-0000-0000-0000-000000000000";
            var settings = new AzureCostImportSettings { Scopes = new[] { scope } };
            var source = new PerScopeAzureCostSource();
            source.Rows.Add(new AzureCostRow { UsageDate = new DateTime(2026, 8, 31), MeterName = "Contoso meter", Currency = "GBP", Cost = 4m });
            var store = new RecordingAgentCostStore();

            var outcome = await new AzureCostImporter(Logger, source, store, settings,
                new FixedClock(new DateTime(2026, 9, 9, 6, 0, 0, DateTimeKind.Utc))).ImportAsync();

            Assert.IsTrue(outcome.Succeeded);
            Assert.IsTrue(source.Calls.Any(c => c.Item2 == new DateTime(2026, 8, 1) && c.Item3 == new DateTime(2026, 8, 31)),
                "Nothing records August being read since it became final, so it must still be re-read.");
            Assert.AreEqual(new DateTime(2026, 9, 1), source.Calls.Max(c => c.Item2),
                "As a query of its own: the usual window is not widened by it.");
            Assert.IsFalse(store.Costs.Single().IsEstimated, "Read after its close, August is stored as final.");
        }

        [TestMethod]
        public async Task AzureImporter_AClosedPeriodIsLetGoOnlyOnceEachScopeHasReadItAsFinal()
        {
            // No run succeeds on the 6th-8th. On the 9th August must still be read - for the scope that failed on the
            // 9th, again on the 10th - and only after that may each scope stop reading it.
            const string healthy = "/subscriptions/00000000-0000-0000-0000-00000000000a";
            const string flaky = "/subscriptions/00000000-0000-0000-0000-00000000000b";
            var august = Tuple.Create(new DateTime(2026, 8, 1), new DateTime(2026, 8, 31));
            var settings = new AzureCostImportSettings { Scopes = new[] { healthy, flaky } };
            var markers = new InMemoryImportLastRunStore();
            var source = new PerScopeAzureCostSource();
            var clock = new FixedClock(new DateTime(2026, 9, 5, 6, 0, 0, DateTimeKind.Utc));
            async Task<List<Tuple<string, DateTime, DateTime>>> RunOn(DateTime day)
            {
                clock.UtcNow = day.AddHours(6);
                var before = source.Calls.Count;
                await new AzureCostImporter(Logger, source, new RecordingAgentCostStore(), settings, clock, markers).ImportAsync();
                return source.Calls.Skip(before).ToList();
            }
            bool ReadAugust(IEnumerable<Tuple<string, DateTime, DateTime>> calls, string scope)
                => calls.Any(c => c.Item1 == scope && c.Item2 <= august.Item1 && c.Item3 >= august.Item2);

            var fifth = await RunOn(new DateTime(2026, 9, 5));
            Assert.IsTrue(ReadAugust(fifth, healthy), "August is still provisional on the 5th, so it is in the window anyway.");

            source.Failures[flaky] = new InvalidOperationException("Synthetic timeout");
            var ninth = await RunOn(new DateTime(2026, 9, 9));
            Assert.IsTrue(ReadAugust(ninth, healthy), "Never read while final, so it must still be read on the 9th.");

            source.Failures.Remove(flaky);
            var tenth = await RunOn(new DateTime(2026, 9, 10));
            Assert.IsFalse(ReadAugust(tenth, healthy), "Read as final on the 9th, so this scope can let August go.");
            Assert.IsTrue(ReadAugust(tenth, flaky), "The scope that failed on the 9th has not read August as final, so it still must.");

            var eleventh = await RunOn(new DateTime(2026, 9, 11));
            Assert.IsFalse(ReadAugust(eleventh, flaky));
            Assert.IsFalse(ReadAugust(eleventh, healthy));
        }

        [TestMethod]
        public async Task AzureImporter_ABlankSuccessOnTheReadThatFinalisesAMonth_NeitherClearsNorFinalisesIt()
        {
            // On the 7th the main window still covers August, and a successful read finalises it. Read as "no spend", a
            // blank 200 here cleared the scope's window and recorded August as read for good, so it was never read again.
            const string scope = "/subscriptions/00000000-0000-0000-0000-000000000000";
            var settings = new AzureCostImportSettings { Scopes = new[] { scope } };
            var store = new RecordingAgentCostStore();
            var markers = new InMemoryImportLastRunStore();
            var clock = new FixedClock(new DateTime(2026, 9, 7, 6, 0, 0, DateTimeKind.Utc));
            var handler = new RecordingPostHandler(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(string.Empty) });

            using (var client = new DataUtils.Http.AutoThrottleHttpClient(handler, Logger))
            {
                var outcome = await new AzureCostImporter(Logger, new AzureCostManagementSource(client, settings, Logger), store, settings, clock, markers)
                    .ImportAsync();

                Assert.IsTrue(outcome.IsTransientFailure, "Retried on the next cycle.");
                Assert.AreEqual(0, store.AzureReplaceCalls.Count, "Nothing stored for the scope was cleared.");
                Assert.IsNull(await markers.GetLastRunUtc(AzureCostImporter.FinalisedPeriodKeyPrefix + scope), "August is still to be read as final.");
            }
        }

        [TestMethod]
        public async Task AzureImporter_ARowlessSuccessOnTheClosedMonthCatchUp_LeavesTheMonthToBeReadAgain()
        {
            // On the 9th August is read on its own, after the main window. A result without its rows there replaced August
            // with nothing and marked it read as final.
            const string scope = "/subscriptions/00000000-0000-0000-0000-000000000000";
            var settings = new AzureCostImportSettings { Scopes = new[] { scope } };
            var markers = new InMemoryImportLastRunStore();
            var clock = new FixedClock(new DateTime(2026, 9, 9, 6, 0, 0, DateTimeKind.Utc));
            var marker = AzureCostImporter.FinalisedPeriodKeyPrefix + scope;
            Func<HttpResponseMessage> rowless = () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(@"{ ""properties"": { ""columns"": [ { ""name"": ""UsageDate"" }, { ""name"": ""PreTaxCost"" } ] } }"),
            };

            var store = new RecordingAgentCostStore();
            using (var client = new DataUtils.Http.AutoThrottleHttpClient(new RecordingPostHandler(OkCostPage(), rowless()), Logger))
            {
                var outcome = await new AzureCostImporter(Logger, new AzureCostManagementSource(client, settings, Logger), store, settings, clock, markers)
                    .ImportAsync();

                Assert.IsTrue(outcome.IsTransientFailure);
                Assert.AreEqual(new DateTime(2026, 9, 1), store.AzureReplaceCalls.Single().Item2, "Only the main window was replaced, not August.");
                Assert.IsNull(await markers.GetLastRunUtc(marker));
            }

            // The next cycle reads August again, and only a complete read marks it final.
            clock.UtcNow = clock.UtcNow.AddDays(1);
            store = new RecordingAgentCostStore();
            using (var client = new DataUtils.Http.AutoThrottleHttpClient(new RecordingPostHandler(OkCostPage(), OkCostPage()), Logger))
            {
                var outcome = await new AzureCostImporter(Logger, new AzureCostManagementSource(client, settings, Logger), store, settings, clock, markers)
                    .ImportAsync();

                Assert.IsTrue(outcome.Succeeded);
                Assert.IsTrue(store.AzureReplaceCalls.Any(c => c.Item2 == new DateTime(2026, 8, 1) && c.Item3 == new DateTime(2026, 8, 31)));
                Assert.AreEqual(new DateTime(2026, 8, 1), (await markers.GetLastRunUtc(marker))?.Date);
            }
        }

        [TestMethod]
        public void AzureImporter_FinalisationCatchUp_IsTheLatestClosedPeriodOnly()
        {
            var today = new DateTime(2026, 9, 20);

            Assert.IsNull(AzureCostImporter.PeriodAwaitingFinalRead(today, new DateTime(2026, 8, 1)),
                "August has been read while final: nothing is due.");
            Assert.AreEqual(new DateTime(2026, 8, 1), AzureCostImporter.PeriodAwaitingFinalRead(today, null),
                "With no record, the latest closed period is read once.");
            Assert.AreEqual(new DateTime(2026, 8, 1), AzureCostImporter.PeriodAwaitingFinalRead(today, new DateTime(2026, 6, 1)),
                "After a long outage only the latest closed period is caught up - one bounded query, not the whole gap.");
            Assert.AreEqual(new DateTime(2026, 7, 1), AzureCostImporter.PeriodAwaitingFinalRead(new DateTime(2026, 9, 3), null),
                "On the 3rd August is not final yet, so the latest final period is July.");
        }

        [TestMethod]
        public async Task AzureImporter_RejectedAndTransientScopes_AreStillRetriedPromptly()
        {
            // One scope misconfigured and another merely timing out: the timeout still deserves a prompt retry.
            var settings = new AzureCostImportSettings { Scopes = new[] { "/subscriptions/a", "/subscriptions/b", "/subscriptions/c" } };
            var source = new PerScopeAzureCostSource
            {
                Failures =
                {
                    { "/subscriptions/a", new AgentCostConfigurationException("Synthetic 404") },
                    { "/subscriptions/b", new InvalidOperationException("Synthetic timeout") },
                },
            };

            var mixed = await new AzureCostImporter(Logger, source, new RecordingAgentCostStore(), settings).ImportAsync();
            Assert.IsTrue(mixed.IsTransientFailure);
            Assert.IsFalse(mixed.IsConfigurationFailure);

            source.Failures.Remove("/subscriptions/b");
            var rejectedOnly = await new AzureCostImporter(Logger, source, new RecordingAgentCostStore(), settings).ImportAsync();
            Assert.IsTrue(rejectedOnly.IsConfigurationFailure, "Every failure is a rejected query, which retrying cannot fix.");
            Assert.IsFalse(rejectedOnly.IsTransientFailure);
            Assert.IsFalse(rejectedOnly.IsAuthorisationFailure, "A rejected query is not a permissions problem.");
        }

        [TestMethod]
        public async Task Phase_AzureFailureThatOutlastsAnHour_IsRetriedHourlyNotEveryCycle()
        {
            const string scope = "/subscriptions/00000000-0000-0000-0000-000000000000";
            var azure = new AzureCostImportSettings { Scopes = new[] { scope }, IntervalHours = 24 };
            var settings = new AppConfig
            {
                ImportJobSettings = new ImportTaskSettings { AzureCostManagement = true },
                AzureCostImport = azure,
            };
            var clock = new FixedClock(new DateTime(2026, 9, 7, 6, 0, 0, DateTimeKind.Utc));
            var source = new PerScopeAzureCostSource { Failures = { { scope, new InvalidOperationException("Synthetic outage") } } };
            var phase = new AgentCostImportPhase(Logger, settings, new InMemoryImportLastRunStore(),
                () => throw new AssertFailedException("The Copilot Studio import is not enabled."),
                () => new AzureCostImporter(Logger, source, new RecordingAgentCostStore(), azure, clock),
                clock);

            // Every 15 minutes for an hour: a blip is retried on every cycle.
            for (var i = 0; i < 5; i++)
            {
                await phase.RunAsync();
                clock.UtcNow = clock.UtcNow.AddMinutes(15);
            }
            Assert.AreEqual(5, source.Calls.Count, "Attempts at 0, 15, 30, 45 and 60 minutes.");

            // The attempt at 60 minutes found it had been failing for an hour, so the next cycle waits.
            await phase.RunAsync();
            Assert.AreEqual(5, source.Calls.Count, "A persistent failure must stop re-reading every scope every cycle.");

            source.Failures.Clear();
            clock.UtcNow = clock.UtcNow.AddMinutes(50);
            await phase.RunAsync();
            Assert.AreEqual(6, source.Calls.Count, "...but it is still retried hourly, well within the day.");
        }

        [DataTestMethod]
        [DataRow(HttpStatusCode.NotFound)]
        [DataRow(HttpStatusCode.BadRequest)]
        public async Task Phase_AzureQueryRejectedAsMisconfigured_WaitsInsteadOfRetryingEveryCycle(HttpStatusCode status)
        {
            // A 404 (a scope that does not exist, a cancelled subscription) or a 400 (a grouping or filter Cost
            // Management does not accept) cannot fix itself. Treated as transient, every scope was queried again -
            // and the healthy ones rewritten - on every cycle, indefinitely.
            const string scope = "/subscriptions/00000000-0000-0000-0000-000000000000";
            var azure = new AzureCostImportSettings { Scopes = new[] { scope }, IntervalHours = 24 };
            var settings = new AppConfig
            {
                ImportJobSettings = new ImportTaskSettings { AzureCostManagement = true },
                AzureCostImport = azure,
            };
            var clock = new FixedClock(new DateTime(2026, 9, 7, 6, 0, 0, DateTimeKind.Utc));
            var handler = new RecordingPostHandler(
                new HttpResponseMessage(status)
                {
                    Content = new StringContent(@"{ ""error"": { ""code"": ""BadRequest"", ""message"": ""Synthetic rejection"" } }"),
                },
                OkCostPage());
            var store = new RecordingAgentCostStore();

            using (var client = new DataUtils.Http.AutoThrottleHttpClient(handler, Logger,
                new AutoThrottleHttpClientTests.FakeRetryClock(new DateTimeOffset(2026, 9, 7, 6, 0, 0, TimeSpan.Zero))))
            {
                var phase = new AgentCostImportPhase(Logger, settings, new InMemoryImportLastRunStore(),
                    () => throw new AssertFailedException("The Copilot Studio import is not enabled."),
                    () => new AzureCostImporter(Logger, new AzureCostManagementSource(client, azure, Logger), store, azure, clock),
                    clock);

                await phase.RunAsync();
                Assert.AreEqual(1, handler.Uris.Count);
                StringAssert.Contains(store.Logs.Single().Error, ((int)status).ToString(CultureInfo.InvariantCulture),
                    "The rejection must still be recorded, so the Health page shows it.");

                clock.UtcNow = clock.UtcNow.AddMinutes(15);
                await phase.RunAsync();
                Assert.AreEqual(1, handler.Uris.Count, "Retrying cannot fix a rejected query, so the next cycle must not resend it.");

                // Correcting the configuration must not have to wait out the back-off.
                azure.GroupBy = new[] { "ResourceId" };
                clock.UtcNow = clock.UtcNow.AddMinutes(15);
                await phase.RunAsync();
                Assert.AreEqual(2, handler.Uris.Count, "A changed configuration is a new query, and must run on the next cycle.");
                Assert.IsTrue(string.IsNullOrEmpty(store.Logs.Last().Error));
            }
        }

        [TestMethod]
        public async Task Phase_AzureServerError_IsStillRetriedOnTheNextCycle()
        {
            // The other side of the test above: a 500 may well be gone by the next cycle, so it must not wait a day.
            const string scope = "/subscriptions/00000000-0000-0000-0000-000000000000";
            var azure = new AzureCostImportSettings { Scopes = new[] { scope }, IntervalHours = 24 };
            var settings = new AppConfig
            {
                ImportJobSettings = new ImportTaskSettings { AzureCostManagement = true },
                AzureCostImport = azure,
            };
            var clock = new FixedClock(new DateTime(2026, 9, 7, 6, 0, 0, DateTimeKind.Utc));
            var handler = new RecordingPostHandler(
                new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent(string.Empty) },
                OkCostPage());

            using (var client = new DataUtils.Http.AutoThrottleHttpClient(handler, Logger,
                new AutoThrottleHttpClientTests.FakeRetryClock(new DateTimeOffset(2026, 9, 7, 6, 0, 0, TimeSpan.Zero))))
            {
                var stamps = new InMemoryImportLastRunStore();
                var phase = new AgentCostImportPhase(Logger, settings, stamps,
                    () => throw new AssertFailedException("The Copilot Studio import is not enabled."),
                    () => new AzureCostImporter(Logger, new AzureCostManagementSource(client, azure, Logger),
                        new RecordingAgentCostStore(), azure, clock),
                    clock);

                await phase.RunAsync();
                clock.UtcNow = clock.UtcNow.AddMinutes(15);
                await phase.RunAsync();

                Assert.AreEqual(2, handler.Uris.Count, "A server error must be retried on the next cycle.");
                Assert.IsNotNull(await stamps.GetLastRunUtc(AgentCostImportPhase.AzureCostLastImportedKey));
            }
        }

        private static HttpResponseMessage OkCostPage() => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(@"{ ""properties"": { ""columns"": [ { ""name"": ""UsageDate"" }, { ""name"": ""PreTaxCost"" } ],
                ""rows"": [ [ 20260916, 5 ] ] } }", Encoding.UTF8, "application/json"),
        };

        /// <summary>An Azure source that throws a configured exception per scope, and records every window asked for.</summary>
        private class PerScopeAzureCostSource : IAzureCostSource
        {
            public Dictionary<string, Exception> Failures { get; } = new Dictionary<string, Exception>();

            /// <summary>(scope, from, to) of every query.</summary>
            public List<Tuple<string, DateTime, DateTime>> Calls { get; } = new List<Tuple<string, DateTime, DateTime>>();

            /// <summary>Returned for every successful query, limited to the window asked for.</summary>
            public List<AzureCostRow> Rows { get; } = new List<AzureCostRow>();

            public Task<IReadOnlyList<AzureCostRow>> GetDailyCostsAsync(string scope, DateTime fromDate, DateTime toDate)
            {
                Calls.Add(Tuple.Create(scope, fromDate.Date, toDate.Date));
                if (Failures.TryGetValue(scope, out var ex)) throw ex;
                return Task.FromResult<IReadOnlyList<AzureCostRow>>(
                    Rows.Where(r => r.UsageDate.Date >= fromDate.Date && r.UsageDate.Date <= toDate.Date).ToList());
            }
        }

        [TestMethod]
        public async Task Phase_UnreachableDelegatedStateDoesNotStopAzureCosts()
        {
            var settings = new AppConfig
            {
                ImportJobSettings = new ImportTaskSettings { CopilotStudioCredits = true, AzureCostManagement = true },
            };
            var store = new RecordingAgentCostStore();
            var azureConstructed = false;
            var phase = new AgentCostImportPhase(Logger, settings, new InMemoryImportLastRunStore(),
                () => throw new AssertFailedException("Do not silently fall back to app-only on a Storage outage."),
                () =>
                {
                    azureConstructed = true;
                    return new AzureCostImporter(Logger, new ThrowingAzureCostSource(), store, new AzureCostImportSettings());
                },
                creditConnectionVersion: () => throw new InvalidOperationException("Synthetic Storage outage"));
            await phase.RunAsync();
            Assert.IsTrue(azureConstructed);
        }

        /// <summary>Like <c>Assert.ThrowsExceptionAsync</c>, but also accepts a derived exception type.</summary>
        private static async Task<T> CatchAsync<T>(Func<Task> action) where T : Exception
        {
            try { await action(); }
            catch (T ex) { return ex; }
            Assert.Fail($"Expected {typeof(T).Name}, but nothing was thrown.");
            return null;
        }

        /// <summary>A clock fixed at a known instant, so window arithmetic is assertable. A test may move it on.</summary>
        private class FixedClock : IClock
        {
            public FixedClock(DateTime utcNow) { UtcNow = utcNow; }
            public DateTime UtcNow { get; set; }
        }

        private static AzureCostImporter NewAzureImporter(AzureCostImportSettings settings)
            => new AzureCostImporter(Logger, new ThrowingAzureCostSource(), new RecordingAgentCostStore(), settings);

        #endregion

        #region Credit importer behaviour

        [DataTestMethod]
        [DataRow(HttpStatusCode.Unauthorized)]
        [DataRow(HttpStatusCode.Forbidden)]
        public async Task CreditSource_RefusedCapacityRequest_DoesNotDiagnoseAMissingRole(HttpStatusCode status)
        {
            var handler = new RecordingPostHandler(new HttpResponseMessage(status)
            {
                Content = new StringContent("{}"),
            });
            using (var client = new DataUtils.Http.AutoThrottleHttpClient(handler, Logger))
            {
                var source = new PowerPlatformLicensingCreditSource(client, Logger);
                var error = await CatchAsync<AgentCostAuthorisationException>(() => source.GetCapacityAsync());

                Assert.IsTrue(error.Message.Length <= 1000, "Guidance must fit the import log's SQL column.");
                Assert.IsNotInstanceOfType(error, typeof(AgentCostAdminRoleRequiredException),
                    "The app-only capacity route keeps its own guidance; the administrator-role state is for the delegated usage reports.");
                StringAssert.Contains(error.Message, "HTTP " + (int)status + " (" + status + ")");
                StringAssert.Contains(error.Message, "already verified");
                StringAssert.Contains(error.Message, "same runtime app identity");
                StringAssert.Contains(error.Message, "Other imports are unaffected");
                Assert.IsFalse(error.Message.Contains("requires a signed-in"));
                if (status == HttpStatusCode.Unauthorized)
                    StringAssert.Contains(error.Message, "token audience (https://api.powerplatform.com)");
                else
                    StringAssert.Contains(error.Message, "does not prove that a role is missing");
            }
        }

        /// <summary>
        /// #847: a 200 whose body is blank or is not a JSON object is a failed read, never an empty one. It used to be
        /// read exactly like a documented 204, so a lost body made the entitlement read log "no entitlement for this tenant".
        /// </summary>
        [DataTestMethod]
        [DataRow("")]
        [DataRow("   ")]
        [DataRow("<html>synthetic gateway page</html>")]
        [DataRow("[]")]
        public async Task CreditSource_ABlankOrMalformed200_IsAFailedReadNotAnEmptyOne(string body)
        {
            var handler = new RecordingPostHandler(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
            using (var client = new DataUtils.Http.AutoThrottleHttpClient(handler, Logger))
            {
                var source = new PowerPlatformLicensingCreditSource(client, Logger);

                var error = await Assert.ThrowsExceptionAsync<AgentCostIncompleteReadException>(() => source.GetCapacityAsync());

                StringAssert.Contains(error.Message, "HTTP 200");
                Assert.IsFalse(error.Message.Contains("synthetic gateway page"), "The body never reaches the message.");
            }
        }

        [TestMethod]
        public async Task CreditSource_AppOnly_NeverCallsConsumptionRoutes()
        {
            var handler = new RecordingPostHandler();
            using (var client = new DataUtils.Http.AutoThrottleHttpClient(handler, Logger))
            {
                var source = new PowerPlatformLicensingCreditSource(client, Logger);
                Assert.IsFalse(source.CanReadConsumption);
                var names = await source.GetEnvironmentNamesAsync();
                Assert.AreEqual(0, names.Count);
                await Assert.ThrowsExceptionAsync<InvalidOperationException>(() =>
                    source.SubmitUsageReportAsync(new DateTime(2026, 9, 1), new DateTime(2026, 9, 7)));
                Assert.AreEqual(0, handler.Uris.Count,
                    "The usage reports API takes delegated tokens only, so the application identity sends nothing for consumption or names.");
            }
        }

        #endregion

        #region Settings

        [TestMethod]
        public void AzureCostSettings_ParseList_TrimsDeduplicatesAndIgnoresBlanks()
        {
            var parsed = AzureCostImportSettings.ParseList("/subscriptions/a ; /subscriptions/b;; /subscriptions/A ");

            Assert.AreEqual(2, parsed.Count, "Blank entries are dropped and duplicates collapsed case-insensitively.");
            CollectionAssert.Contains(parsed.ToList(), "/subscriptions/a");
            CollectionAssert.Contains(parsed.ToList(), "/subscriptions/b");
        }

        [TestMethod]
        public void AzureCostSettings_WithNoScopes_IsNotConfigured()
        {
            Assert.IsFalse(new AzureCostImportSettings().IsConfigured);
            Assert.IsTrue(new AzureCostImportSettings { Scopes = new[] { "/subscriptions/x" } }.IsConfigured);
        }

        [TestMethod]
        public void AzureCostSettings_DefaultTrailingWindow_CoversAzuresRestatementLag()
        {
            // Azure keeps amending charges until roughly the fifth day after a period ends, so anything
            // shorter would freeze the first (lowest) estimate and never correct it.
            Assert.IsTrue(AzureCostImportSettings.DefaultTrailingWindowDays >= 5);
        }

        #endregion

        #region Fakes

        private class ThrowingAzureCostSource : IAzureCostSource
        {
            public Task<IReadOnlyList<AzureCostRow>> GetDailyCostsAsync(string scope, DateTime fromDate, DateTime toDate)
                => throw new InvalidOperationException("this source should not be called");
        }

        private class RecordingAgentCostStore : IAgentCostStore
        {
            public Exception AgentCreditsError { get; set; }
            public List<CopilotStudioCreditDaily> Credits { get; } = new List<CopilotStudioCreditDaily>();
            public List<AzureCostDaily> Costs { get; } = new List<AzureCostDaily>();
            public List<AgentCostImportLog> Logs { get; } = new List<AgentCostImportLog>();
            public List<CopilotStudioCreditCapacity> Capacities { get; } = new List<CopilotStudioCreditCapacity>();

            /// <summary>The window of each replace call, so a test can assert which days the report replaced.</summary>
            public List<Tuple<DateTime, DateTime>> CreditReplaceCalls { get; } = new List<Tuple<DateTime, DateTime>>();

            public Task<int> ReplaceCopilotStudioCreditsAsync(IReadOnlyList<CopilotStudioCreditDaily> rows, DateTime from, DateTime to)
            {
                if (AgentCreditsError != null) throw AgentCreditsError;
                CreditReplaceCalls.Add(Tuple.Create(from, to));
                // Like the SQL store: only the days the report has rows for are replaced.
                var days = new HashSet<DateTime>(rows.Select(r => r.UsageDate.Date));
                Credits.RemoveAll(r => days.Contains(r.UsageDate.Date));
                Credits.AddRange(rows);
                return Task.FromResult(rows.Count);
            }

            public Task<int> UpsertAzureCostsAsync(IReadOnlyList<AzureCostDaily> rows)
            {
                Costs.AddRange(rows);
                return Task.FromResult(rows.Count);
            }

            /// <summary>Records the replace calls, so a test can assert the scope and window were passed.</summary>
            public List<Tuple<string, DateTime?, DateTime?>> AzureReplaceCalls { get; }
                = new List<Tuple<string, DateTime?, DateTime?>>();

            public Task<int> ReplaceAzureCostsAsync(IReadOnlyList<AzureCostDaily> rows, string scope, DateTime? from, DateTime? to)
            {
                AzureReplaceCalls.Add(Tuple.Create(scope, from, to));
                Costs.AddRange(rows ?? new List<AzureCostDaily>());
                return Task.FromResult(rows?.Count ?? 0);
            }

            public Task SaveCapacitySnapshotAsync(CopilotStudioCreditCapacity snapshot)
            {
                Capacities.Add(snapshot);
                return Task.CompletedTask;
            }

            public Task SaveImportLogAsync(AgentCostImportLog log)
            {
                Logs.Add(log);
                return Task.CompletedTask;
            }
        }

        /// <summary>Returns the given responses in order and records each request body as sent.</summary>
        private sealed class RecordingPostHandler : HttpMessageHandler
        {
            private readonly Queue<HttpResponseMessage> _responses;

            public RecordingPostHandler(params HttpResponseMessage[] responses)
            {
                _responses = new Queue<HttpResponseMessage>(responses);
            }

            public List<string> Bodies { get; } = new List<string>();
            public List<string> Uris { get; } = new List<string>();

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Uris.Add(request.RequestUri.ToString());
                Bodies.Add(request.Content == null ? null : await request.Content.ReadAsStringAsync());
                return _responses.Count > 0 ? _responses.Dequeue() : new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }
        }

        #endregion
    }
}

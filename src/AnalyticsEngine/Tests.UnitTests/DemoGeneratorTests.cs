using Common.Entities.Copilot;
using Common.Entities.CopilotAdoption;
using Common.Entities.ConversationContent;
using Common.Entities.Entities.AgentCosts;
using Common.Entities.PromptCategories;
using DataUtils;
using Microsoft.Data.SqlClient;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Tests.FakeDataGen.Demo;
using Tests.FakeDataGen.Seeding;

namespace Tests.UnitTests
{
    [TestClass]
    [TestCategory("DemoGenerator")]
    public class DemoGeneratorTests
    {
        public TestContext TestContext { get; set; }
        internal static DemoOptions Options(params string[] extra) => DemoOptions.Parse(
            new[] { "--preview", "--users", "40", "--days", "35", "--as-of", "2026-09-01" }.Concat(extra).ToArray(), DateTime.UtcNow);

        [TestMethod]
        public void Options_RejectUnsafeTargetsAndInvalidOrDuplicateFlags()
        {
            var invalid = new[]
            {
                new string[0], new[] { "--database", "CustomerDatabase" },
                new[] { "--database", "ContosoDemo_x];DROP DATABASE master;--" },
                new[] { "--database", "ContosoDemo_../file" },
                new[] { "--database", "ContosoDemo_Καλημέρα" },
                new[] { "--preview", "--connection", "Server=contoso.example" },
                new[] { "--preview", "--users", "0" }, new[] { "--preview", "--users", "-1" },
                new[] { "--preview", "--days", "30" }, new[] { "--preview", "--skus", "9" },
                new[] { "--preview", "--seed", "2147483648" },
                new[] { "--preview", "--users", "1", "--users", "2" },
                new[] { "--preview", "--mix", "30,30,30,30,30" },
                new[] { "--preview", "--mix", "50,50" },
                new[] { "--preview", "--as-of", "2026-02-30" }, new[] { "--preview", "--batch-size" }
            };
            foreach (var args in invalid)
                Assert.ThrowsException<ArgumentException>(() => DemoOptions.Parse(args, DateTime.UtcNow), string.Join(" ", args));
            Assert.IsTrue(DemoOptions.Parse(new[] { "--help" }, DateTime.UtcNow).Help);
            var connection = new SqlConnectionStringBuilder(SqlDemoDatabase.LocalConnection("ContosoDemo_Example"));
            Assert.AreEqual(@"(localdb)\MSSQLLocalDB", connection.DataSource);
            Assert.IsTrue(connection.IntegratedSecurity);
            Assert.AreEqual(string.Empty, connection.Password);
        }

        [TestMethod]
        public void Fingerprint_IsIndependentOfDestinationBatchSizeAndClockWhenAsOfIsExplicit()
        {
            var first = Options("--batch-size", "1", "--database", "ContosoDemo_First");
            var second = Options("--batch-size", "1000", "--database", "ContosoDemo_Second", "--output", "unused.json");
            Assert.AreEqual(first.Fingerprint, second.Fingerprint);
            Assert.AreNotEqual(first.Fingerprint, Options("--seed", "43").Fingerprint);
            Assert.AreNotEqual(first.Fingerprint, Options("--no-profiles").Fingerprint);
            Assert.AreEqual(DateTimeKind.Utc, first.AsOf.Kind);
        }

        [TestMethod]
        public void PreviewCommand_WritesANewSummaryAndNeverOverwritesAnExistingFile()
        {
            string directory = ".demo-output-test-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(directory);
            try
            {
                string path = Path.Combine(directory, "summary.json");
                string[] arguments = { "--preview", "--users", "1", "--days", "31", "--as-of", "2026-09-01", "--output", path };
                Assert.AreEqual(0, DemoCommand.Run(arguments));
                string original = File.ReadAllText(path);
                var summary = JsonConvert.DeserializeObject<DemoSummary>(original);
                Assert.AreEqual("Preview", summary.Status);
                Assert.AreEqual(1, summary.Users);
                Assert.IsTrue(summary.TotalRows > 0);
                Assert.AreNotEqual(0, DemoCommand.Run(arguments));
                Assert.AreEqual(original, File.ReadAllText(path));
                Assert.AreEqual(2, DemoCommand.Run(new[] { "--preview", "--users", "0" }));
            }
            finally { Directory.Delete(directory, true); }
        }

        [DataTestMethod]
        [DataRow(false, false)]
        [DataRow(true, false)]
        [DataRow(false, true)]
        [DataRow(true, true)]
        public void ConversationContent_OptInsAreIndependentAndProduceLinkedUnicodeOriginalsAndOutcomes(bool full, bool summaries)
        {
            var args = new[] { "--areas", "copilot-history" }
                .Concat(full ? new[] { "--full-content" } : new string[0])
                .Concat(summaries ? new[] { "--response-summaries" } : new string[0]).ToArray();
            var options = Options(args);
            var capture = Generate(options, t => t.Schema == "conversation_content"
                || t == DemoTables.Interactions || t == DemoTables.InteractionWatermarks);
            var interactions = capture.For(DemoTables.Interactions)
                .ToDictionary(r => (long)r[Col(DemoTables.Interactions, "id")]);
            var bodies = capture.For(DemoTables.InteractionBodies);
            var outcomes = capture.For(DemoTables.ResponseSummaries);
            Assert.IsTrue(interactions.Count > 100);
            Assert.AreEqual(full ? interactions.Count : 0, bodies.Count);
            Assert.AreEqual(summaries ? interactions.Count / 2 : 0, outcomes.Count);
            Assert.AreEqual(full || summaries ? 1 : 0, capture.For(DemoTables.ConversationCaptureState).Count);
            Assert.AreEqual(full || summaries ? options.Users * options.CopilotPercent / 100 : 0,
                capture.For(DemoTables.ConversationUserReads).Count);
            Assert.AreEqual(capture.For(DemoTables.ConversationUserReads).Count, capture.For(DemoTables.InteractionWatermarks).Count);
            bool renderedUnicode = false, renderedCardOnlyReply = false, sawFileReference = false;
            foreach (var body in bodies)
            {
                var interaction = interactions[(long)body[0]];
                Assert.AreEqual(interaction[Col(DemoTables.Interactions, "created_utc")], body[1]);
                Assert.AreEqual(Convert.ToByte(interaction[Col(DemoTables.Interactions, "interaction_type_id")]), body[2]);
                string original = ConversationContentCodec.Decompress((byte[])body[5]);
                Assert.AreEqual(original.Length, body[4]);
                var format = (ConversationContentFormat)(byte)body[3];
                var rendered = ConversationContentRendering.ToPlainText(format, original);
                Assert.IsNotNull(rendered);
                var envelope = format == ConversationContentFormat.Envelope ? JObject.Parse(original) : null;
                int attachments = (envelope?["attachments"] as JArray)?.Count ?? 0;
                int references = (envelope?["references"] as JArray)?.Count ?? 0;
                Assert.AreEqual(attachments + references, interaction[Col(DemoTables.Interactions, "attachment_count")]);
                string rawBody = envelope == null ? original : (string)envelope["body"]["content"];
                var counted = StringUtils.StripHtmlToPlainText(rawBody);
                Assert.AreEqual(counted.Length, interaction[Col(DemoTables.Interactions, "body_char_count")]);
                Assert.AreEqual(StringUtils.CountWords(counted), interaction[Col(DemoTables.Interactions, "body_word_count")]);
                renderedUnicode |= rendered.Contains("Προϋπολογισμός");
                renderedCardOnlyReply |= (byte)body[2] == (byte)ConversationInteractionKind.Response
                    && attachments > 0 && counted.Length == 0 && !string.IsNullOrWhiteSpace(rendered);
                sawFileReference |= references > 0;
            }
            if (full)
            {
                CollectionAssert.AreEquivalent(new byte[] { 1, 2, 3 }, bodies.Select(r => (byte)r[3]).Distinct().ToArray());
                Assert.IsTrue(renderedUnicode, "Greek workstream names must survive rendering.");
                Assert.IsTrue(renderedCardOnlyReply, "An inline card can carry a reply whose body contains only a marker.");
                Assert.IsTrue(sawFileReference, "File references must remain separate from inline cards.");
            }
            foreach (var outcome in outcomes)
            {
                Assert.AreEqual(2, interactions[(long)outcome[0]][Col(DemoTables.Interactions, "interaction_type_id")]);
                Assert.AreEqual((byte)ResponseSummaryOutcome.Summary == (byte)outcome[2], outcome[3] != null);
            }
            if (summaries)
                CollectionAssert.AreEquivalent(new byte[] { 1, 2, 3 }, outcomes.Select(r => (byte)r[2]).Distinct().ToArray());
            Assert.IsTrue(interactions.Values.Where(r => (int)r[4] == 2).All(r => r[15] == null && r[16] == null),
                "The importer never applies prompt sentiment or language enrichment to a response.");
            var repeat = Generate(Options(args.Concat(new[] { "--batch-size", "1" }).ToArray()),
                t => t.Schema == "conversation_content");
            foreach (var table in new[] { DemoTables.InteractionBodies, DemoTables.ResponseSummaries,
                DemoTables.ConversationUserReads, DemoTables.ConversationCaptureState })
                Assert.AreEqual(JsonConvert.SerializeObject(capture.For(table)),
                    JsonConvert.SerializeObject(repeat.For(table)), "Content must be repeatable independently of SQL batching.");
        }

        [TestMethod]
        public void ConversationContent_ChangesFingerprintRequiresHistoryAndKeepsLongAnswersWhole()
        {
            Assert.AreNotEqual(Options().Fingerprint, Options("--full-content").Fingerprint);
            Assert.AreNotEqual(Options("--full-content").Fingerprint, Options("--response-summaries").Fingerprint);
            Assert.AreNotEqual(Options("--full-content").Fingerprint, Options("--full-content", "--response-summaries").Fingerprint);
            Assert.ThrowsException<ArgumentException>(() => Options("--areas", "teams", "--full-content"));
            Assert.ThrowsException<ArgumentException>(() => Options("--areas", "directory", "--response-summaries"));
            var longAnswer = Tests.FakeDataGen.Copilot.SyntheticConversationMessage.Create("delegated-research", 6, 9, true, 450, 0);
            var capture = new RecordingSink(_ => true);
            longAnswer.Write(capture, 1, Options().Start, Options().AsOf, true, true, true);
            var body = capture.For(DemoTables.InteractionBodies).Single();
            Assert.AreEqual((byte)ConversationContentFormat.Envelope, (byte)body[3]);
            var rendered = ConversationContentRendering.ToPlainText(ConversationContentFormat.Envelope,
                ConversationContentCodec.Decompress((byte[])body[5]));
            Assert.IsTrue(rendered.Length > 1000, "The expanded research brief should survive card rendering without padding.");
            StringAssert.Contains(rendered, "No supplier has been contacted.");
        }

        [TestMethod]
        public void ConversationContent_AnalysisAnswersAndSummariesUseThePromptFacts()
        {
            var capture = Generate(Options("--areas", "copilot-history", "--full-content", "--response-summaries"),
                t => t == DemoTables.Interactions || t == DemoTables.InteractionBodies || t == DemoTables.ResponseSummaries
                    || t == DemoTables.PromptClassifications);
            int id = Col(DemoTables.Interactions, "id"), request = Col(DemoTables.Interactions, "request_id");
            var interactions = capture.For(DemoTables.Interactions).ToDictionary(r => (long)r[id]);
            var replies = interactions.Values.Where(r => (int)r[Col(DemoTables.Interactions, "interaction_type_id")] == 2)
                .ToDictionary(r => (string)r[request]);
            var bodies = capture.For(DemoTables.InteractionBodies).ToDictionary(r => (long)r[0], r =>
                ConversationContentRendering.ToPlainText((ConversationContentFormat)(byte)r[3], ConversationContentCodec.Decompress((byte[])r[5])));
            var summaries = capture.For(DemoTables.ResponseSummaries).Where(r => r[3] != null).ToDictionary(r => (long)r[0], r => (string)r[3]);
            Assert.IsTrue(summaries.Values.Distinct().Count() > summaries.Count / 2,
                "The data should offer more than one generic summary per workstream.");

            var analysisTurns = capture.For(DemoTables.PromptClassifications).Where(r => (string)r[1] == "analysis")
                .Select(r => (Prompt: (long)r[0], Reply: (long)replies[(string)interactions[(long)r[0]][request]][id]))
                .Where(turn => summaries.ContainsKey(turn.Reply)).ToArray();
            Assert.IsTrue(analysisTurns.Length > 1);
            bool foundShortfall = false, foundBuffer = false;
            foreach (var turn in analysisTurns)
            {
                var source = Regex.Match(bodies[turn.Prompt], @"(\d+) staff hours and used (\d+).*?(\d+) access checks at two hours each");
                Assert.IsTrue(source.Success, "The analysis prompt supplies a budget, actual usage and remaining work.");
                int remaining = int.Parse(source.Groups[1].Value, CultureInfo.InvariantCulture)
                    - int.Parse(source.Groups[2].Value, CultureInfo.InvariantCulture);
                int buffer = remaining - 2 * int.Parse(source.Groups[3].Value, CultureInfo.InvariantCulture);
                string balance = buffer < 0 ? $"{-buffer} hours short" : $"{buffer} hours as a buffer";
                StringAssert.Contains(bodies[turn.Reply], $"{remaining} staff hours left");
                StringAssert.Contains(summaries[turn.Reply], $"{remaining} staff hours left");
                StringAssert.Contains(bodies[turn.Reply], balance);
                StringAssert.Contains(summaries[turn.Reply], balance);
                foundShortfall |= buffer < 0;
                foundBuffer |= buffer > 0;
            }
            Assert.IsTrue(foundShortfall && foundBuffer, "The sample needs both feasible and infeasible requests.");
        }

        [TestMethod]
        public void LicenceMemberships_AreExactDistinctOverlappingAndLinearAt300000Users50Skus()
        {
            var options = DemoOptions.Parse(new[] { "--preview", "--users", "300000", "--skus", "50" }, new DateTime(2026, 9, 1));
            var population = new DemoPopulation(options);
            var counts = new int[options.Skus];
            long assignments = 0;
            for (int user = 1; user <= options.Users; user++)
            {
                int bases = 0;
                for (int sku = 0; sku < counts.Length; sku++)
                    if (population.Skus[sku].Includes(user, options.Users))
                    {
                        counts[sku]++; assignments++;
                        if (sku >= 2 && sku <= 4) bases++;
                    }
                Assert.AreEqual(1, bases, "E3/E5/Business are alternatives, not duplicate base subscriptions.");
            }
            CollectionAssert.AreEqual(population.Skus.Select(s => s.Members).ToArray(), counts);
            CollectionAssert.AreEqual(new[] { 1, 5, 25, 50, 100 }, counts.Skip(5).Take(5).ToArray());
            Assert.AreEqual(options.Users, counts[0]);
            Assert.IsTrue(assignments > 3000000, "Exercise millions of overlapping relationships, not fifty isolated populations.");
            Assert.AreEqual(1, CopilotLicenceClassifier.ResolveSeatLicenceTypeIds(population.Skus.Select(s =>
                new LicenceTypeRow { Id = s.Id, Name = s.Name, SkuPartNumber = s.PartNumber }).ToList(), null).Count);
        }

        [TestMethod]
        public void TinyPopulations_ClampRareSkusWithoutInventingUsers()
        {
            var options = DemoOptions.Parse(new[] { "--preview", "--users", "1" }, new DateTime(2026, 9, 1));
            var population = new DemoPopulation(options);
            foreach (var sku in population.Skus)
                Assert.AreEqual(sku.Members, sku.Includes(1, 1) ? 1 : 0);
        }

        /// <summary>
        /// The demo tenant must span several email domains.
        ///
        /// <para>It used to sit entirely on one, which meant the dataset anyone would reach for to look
        /// at or demonstrate the Copilot Adoption email-domain table and filter was the one dataset that
        /// could never show either of them - both correctly hide themselves below two domains, so the
        /// feature simply looked missing.</para>
        /// </summary>
        [TestMethod]
        public void DemoPopulation_SpansSeveralEmailDomains()
        {
            var options = DemoOptions.Parse(new[] { "--preview", "--users", "4000" }, new DateTime(2026, 9, 1));
            var population = new DemoPopulation(options);

            var byDomain = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int id = 1; id <= options.Users; id++)
            {
                var domain = CopilotAdoptionEmailDomain.From(population.User(id).Upn);
                byDomain[domain] = byDomain.TryGetValue(domain, out var n) ? n + 1 : 1;
            }

            CollectionAssert.AreEquivalent(
                DemoPopulation.Domains,
                byDomain.Keys.ToArray(),
                "Every configured domain must actually be populated, and no other domain may appear.");

            Assert.IsTrue(byDomain.Count > 1,
                "A single-domain demo tenant cannot exercise the email-domain table or filter at all.");

            // Each one has to clear the minimum-seats-per-segment bar, or it is filtered out of the
            // table and the demo is back to showing one row.
            var minimum = CopilotAdoptionOptions.Default.MinSeatsPerSegment;
            foreach (var pair in byDomain)
            {
                Assert.IsTrue(pair.Value >= minimum,
                    $"'{pair.Key}' has {pair.Value} users, below the {minimum}-user floor a segment needs to be shown.");
            }

            Assert.AreEqual(DemoPopulation.PrimaryDomain, byDomain.OrderByDescending(p => p.Value).First().Key,
                "The parent organisation should still be the largest population.");
        }

        [TestMethod]
        public void UserOrganisations_AreDeterministicCorrelatedAndLeaveNotSetSegments()
        {
            var options = DemoOptions.Parse(new[] { "--preview", "--users", "4000", "--days", "35",
                "--as-of", "2026-09-01", "--areas", "directory" }, DateTime.UtcNow);
            var first = Generate(options, t => t == DemoTables.Users || t == DemoTables.UserOrgTypes
                || t == DemoTables.UserOrgValues || t == DemoTables.UserOrgAssignments);
            var second = Generate(options, t => t == DemoTables.UserOrgTypes
                || t == DemoTables.UserOrgValues || t == DemoTables.UserOrgAssignments);

            CollectionAssert.AreEqual(
                first.For(DemoTables.UserOrgTypes).Select(r => string.Join("|", r.Select(v => v ?? "<null>"))).ToArray(),
                second.For(DemoTables.UserOrgTypes).Select(r => string.Join("|", r.Select(v => v ?? "<null>"))).ToArray());
            CollectionAssert.AreEqual(
                first.For(DemoTables.UserOrgValues).Select(r => string.Join("|", r.Select(v => v ?? "<null>"))).ToArray(),
                second.For(DemoTables.UserOrgValues).Select(r => string.Join("|", r.Select(v => v ?? "<null>"))).ToArray());
            CollectionAssert.AreEqual(
                first.For(DemoTables.UserOrgAssignments).Select(r => string.Join("|", r.Select(v => v ?? "<null>"))).ToArray(),
                second.For(DemoTables.UserOrgAssignments).Select(r => string.Join("|", r.Select(v => v ?? "<null>"))).ToArray());

            Assert.AreEqual(3, first.For(DemoTables.UserOrgTypes).Count);
            Assert.IsTrue(first.For(DemoTables.UserOrgValues).Count >= 15);
            Assert.IsTrue(first.For(DemoTables.UserOrgValues).Any(r => ((string)r[Col(DemoTables.UserOrgValues, "name")]).Contains("Αθήνα")));

            foreach (var row in first.For(DemoTables.UserOrgTypes))
            {
                Assert.AreEqual(DemoUserOrganisations.CsvUploadSourceKind, row[Col(DemoTables.UserOrgTypes, "source_kind")]);
                Assert.AreEqual(true, row[Col(DemoTables.UserOrgTypes, "is_enabled")]);
                Assert.AreEqual(options.AsOf, row[Col(DemoTables.UserOrgTypes, "last_refreshed_utc")]);
            }

            var duplicateSlots = first.For(DemoTables.UserOrgAssignments)
                .GroupBy(r => ((int)r[Col(DemoTables.UserOrgAssignments, "user_id")],
                               (int)r[Col(DemoTables.UserOrgAssignments, "org_type_id")]))
                .Where(g => g.Count() > 1).ToArray();
            Assert.AreEqual(0, duplicateSlots.Length, "Each user can have at most one value per org type.");

            foreach (var type in DemoUserOrganisations.Types)
            {
                int assigned = first.For(DemoTables.UserOrgAssignments)
                    .Count(r => (int)r[Col(DemoTables.UserOrgAssignments, "org_type_id")] == type.Id);
                double missing = 1.0 - assigned / (double)options.Users;
                Assert.IsTrue(missing >= 0.03 && missing <= 0.17,
                    $"{type.Name} should leave a realistic not-set segment; missing={missing:P1}.");
            }

            var valueById = first.For(DemoTables.UserOrgValues)
                .ToDictionary(r => (int)r[Col(DemoTables.UserOrgValues, "id")],
                    r => (string)r[Col(DemoTables.UserOrgValues, "name")]);
            var usersById = first.For(DemoTables.Users).ToDictionary(r => (int)r[Col(DemoTables.Users, "id")]);
            var businessUnitAssignments = first.For(DemoTables.UserOrgAssignments)
                .Where(r => (int)r[Col(DemoTables.UserOrgAssignments, "org_type_id")] == 2).ToArray();
            Assert.IsTrue(businessUnitAssignments.Any(r =>
                ((string)usersById[(int)r[Col(DemoTables.UserOrgAssignments, "user_id")]][Col(DemoTables.Users, "user_name")])
                    .EndsWith("@fabrikam.example", StringComparison.Ordinal)
                && valueById[(int)r[Col(DemoTables.UserOrgAssignments, "org_value_id")]] == "Fabrikam Services"));
            Assert.IsTrue(businessUnitAssignments.Any(r =>
                ((string)usersById[(int)r[Col(DemoTables.UserOrgAssignments, "user_id")]][Col(DemoTables.Users, "user_name")])
                    .EndsWith("@tailspintoys.example", StringComparison.Ordinal)
                && valueById[(int)r[Col(DemoTables.UserOrgAssignments, "org_value_id")]] == "Tailspin Consumer"));
        }

        /// <summary>
        /// Domain is drawn conditionally on the cohort so the acquired businesses skew towards the idle
        /// end - that is what gives the demo a story worth looking at rather than four identical rows.
        /// This asserts the skew exists AND that it did not disturb the cohort mix itself, which is the
        /// thing that would have made it a data bug rather than a presentation choice.
        /// </summary>
        [TestMethod]
        public void DemoDomains_SkewTowardsIdleWithoutChangingTheCohortMix()
        {
            var options = DemoOptions.Parse(new[] { "--preview", "--users", "4000" }, new DateTime(2026, 9, 1));
            var population = new DemoPopulation(options);

            var cohorts = new Dictionary<string, int>(StringComparer.Ordinal);
            int primaryIdle = 0, primaryTotal = 0, acquiredIdle = 0, acquiredTotal = 0;

            for (int id = 1; id <= options.Users; id++)
            {
                var user = population.User(id);
                var key = user.Cohort.ToString();
                cohorts[key] = cohorts.TryGetValue(key, out var n) ? n + 1 : 1;

                var idle = user.Cohort == DemoCohort.Zero || user.Cohort == DemoCohort.Inactive;
                if (user.Domain == DemoPopulation.PrimaryDomain)
                {
                    primaryTotal++;
                    if (idle) primaryIdle++;
                }
                else
                {
                    acquiredTotal++;
                    if (idle) acquiredIdle++;
                }
            }

            Assert.IsTrue(primaryTotal > 0 && acquiredTotal > 0);
            Assert.IsTrue(
                (double)acquiredIdle / acquiredTotal > (double)primaryIdle / primaryTotal,
                "The acquired domains should carry proportionally more idle seats than the parent, "
                + "or the email-domain table has nothing to show.");

            // The mix is what DemoOptions promised; conditioning domain on cohort must not have moved it.
            var expected = options.Mix;
            var order = new[] { DemoCohort.High, DemoCohort.Moderate, DemoCohort.Low, DemoCohort.Zero, DemoCohort.Inactive };
            for (int i = 0; i < expected.Length; i++)
            {
                cohorts.TryGetValue(order[i].ToString(), out var actual);
                var actualPct = actual * 100.0 / options.Users;
                Assert.IsTrue(Math.Abs(actualPct - expected[i]) <= 3,
                    $"{order[i]} is {actualPct:F1}% but the configured mix asks for {expected[i]}%.");
            }
        }

        [TestMethod]
        public void OfficeHours_RespectEverySeedLocaleAndSeasonWithoutUtcWeekendLeakage()
        {
            foreach (var asOf in new[] { "2026-02-01", "2026-07-01", "2026-11-15" })
            {
                var options = DemoOptions.Parse(new[] { "--preview", "--days", "35", "--as-of", asOf }, DateTime.UtcNow);
                var calendar = new DemoCalendar(options);
                foreach (var locale in SeedDataCatalogue.Locales)
                {
                    var profile = new SeedDataCatalogue.UserProfile { UsageLocation = locale.UsageLocation, StateOrProvince = locale.StateOrProvince };
                    var zoneId = DemoCalendar.ZoneFor(profile);
                    var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
                    for (int d = 0; d < options.Days; d++)
                    {
                        var date = options.Start.AddDays(d);
                        if (!DemoCalendar.IsWorkingDate(date)) continue;
                        foreach (uint jitter in new uint[] { 0, 100, uint.MaxValue })
                        {
                            var stamp = calendar.Timestamp(zoneId, d, jitter);
                            var local = TimeZoneInfo.ConvertTimeFromUtc(stamp, zone);
                            Assert.AreEqual(date, stamp.Date);
                            Assert.IsTrue(DemoCalendar.IsWeekday(local));
                            Assert.IsTrue(local.Hour >= 9 && local.Hour < 17, zoneId);
                        }
                    }
                }
            }
        }

        [TestMethod]
        public void Timelines_HaveNoWeekendActionsAndInactiveUsersHaveOnlyHistoricActivity()
        {
            var options = DemoOptions.Parse(new[] { "--preview", "--users", "300", "--as-of", "2026-09-01" }, DateTime.UtcNow);
            var population = new DemoPopulation(options);
            bool sawHistoricInactive = false;
            for (int id = 1; id <= options.Users; id++)
            {
                var user = population.User(id);
                var timeline = new DemoTimeline(options, user);
                Assert.IsTrue(user.Upn.All(c => c <= 127));
                for (int d = 0; d < options.Days; d++)
                {
                    var day = timeline.Day(d);
                    if (!DemoCalendar.IsWorkingDate(options.Start.AddDays(d)) || DemoTimeline.IsOnLeave(id, d) || user.Cohort == DemoCohort.Zero
                        || (user.Cohort == DemoCohort.Inactive && options.Days - d <= 60))
                    {
                        Assert.IsFalse(day.HasWorkloadActivity);
                        Assert.AreEqual(0, day.CopilotTurns);
                    }
                    if (user.Cohort == DemoCohort.Inactive && day.HasWorkloadActivity) sawHistoricInactive = true;
                }
            }
            Assert.IsTrue(sawHistoricInactive);
        }

        [TestMethod]
        public void DailyRows_ExplicitlyCoverEveryUserAndDateWithAccurateCarriedLastActivity()
        {
            var options = Options();
            var tables = new[] { DemoTables.Teams, DemoTables.Outlook, DemoTables.SharePoint, DemoTables.OneDrive };
            var sink = Generate(options, t => tables.Contains(t));
            var population = new DemoPopulation(options);
            foreach (var table in tables)
            {
                var rows = sink.For(table);
                Assert.AreEqual(options.Users * (options.Days - 2), rows.Count);
                Assert.AreEqual(rows.Count, rows.Select(r => r[0] + "|" + ((DateTime)r[1]).Ticks).Distinct().Count());
                foreach (var group in rows.GroupBy(r => (int)r[0]))
                {
                    DateTime? last = null;
                    var timeline = new DemoTimeline(options, population.User(group.Key));
                    foreach (var row in group.OrderBy(r => (DateTime)r[1]))
                    {
                        var date = (DateTime)row[1];
                        var day = timeline.Day((int)(date - options.Start).TotalDays);
                        int total = table == DemoTables.Teams ? day.Messages + day.Meetings
                            : table == DemoTables.Outlook ? day.Sent + day.Read
                            : table == DemoTables.SharePoint ? day.SharePointFiles : day.OneDriveFiles;
                        if (total > 0) last = date;
                        Assert.AreEqual(last, (DateTime?)row[2]);
                        if (!DemoCalendar.IsWeekday(date)) Assert.IsTrue(row.Skip(3).All(v => Convert.ToInt64(v) == 0));
                        if (table == DemoTables.Teams)
                        {
                            long chat = Convert.ToInt64(row[3]), channel = Convert.ToInt64(row[4]);
                            Assert.AreEqual(day.Messages, chat + channel);
                            Assert.AreEqual(channel, Convert.ToInt64(row[5]) + Convert.ToInt64(row[6]),
                                "Graph's team chat count is the user's channel posts plus their replies.");
                        }
                    }
                }
            }
            Assert.IsTrue(sink.For(DemoTables.Teams).Any(r => r[2] != null && (DateTime)r[2] < (DateTime)r[1]));
        }

        [TestMethod]
        public void OfficialCopilotSnapshots_AreLicensedOnlyCompleteD28WindowsAndMatchCounters()
        {
            var options = Options();
            var population = new DemoPopulation(options);
            var sink = Generate(options, t => t == DemoTables.CopilotUsage || t == DemoTables.CopilotCounts);
            var details = sink.For(DemoTables.CopilotUsage).Where(r => (int)r[3] == 28).ToList();
            // The official report now covers every reported day, exactly like the M365 daily tables: the
            // rolling 28-day counters are warmed up before the window starts rather than inside it.
            Assert.AreEqual(population.Skus[1].Members * (options.Days - 2), details.Count);
            Assert.AreEqual(details.Count, details.Select(r => r[0] + "|" + r[1] + "|" + r[3]).Distinct().Count());
            foreach (var group in details.GroupBy(r => (int)r[0]))
            {
                var user = population.User(group.Key);
                Assert.IsTrue(user.CopilotLicensed);
                var timeline = new DemoTimeline(options, user);
                foreach (var row in group)
                {
                    var date = (DateTime)row[1];
                    Assert.IsTrue(date >= options.Start && date <= options.ReportEnd);
                    int end = (int)(date - options.Start).TotalDays;
                    var window = Enumerable.Range(end - 27, 28).Select(timeline.Day).ToList();
                    Assert.AreEqual(window.Sum(d => d.CopilotTurns), row[4]);
                    Assert.AreEqual(window.Count(d => d.CopilotTurns > 0), row[7]);
                    Assert.AreEqual(0, row[6]);
                }
            }
            foreach (var row in sink.For(DemoTables.CopilotCounts).Where(r => (string)r[4] == "Any App"))
            {
                var date = (DateTime)row[1];
                if ((string)row[2] == "Summary")
                {
                    var sameDate = details.Where(r => (DateTime)r[1] == date).ToList();
                    Assert.AreEqual(sameDate.Count(r => (int)r[4] > 0), row[6]);
                    Assert.AreEqual(sameDate.Sum(r => (long)(int)r[4]), row[7]);
                }
                else
                {
                    Assert.IsNull(row[3], "Trend's key is period-independent.");
                    if (!DemoCalendar.IsWeekday(date)) { Assert.AreEqual(0, row[6]); Assert.AreEqual(0L, row[7]); }
                }
            }
        }

        [DataTestMethod]
        [DataRow("2026-09-01", 4)]
        [DataRow("2026-09-02", 5)]
        public void WeeklyCopilotReadings_AreLicensedSundaySnapshotsWithSevenDaysOfCounters(string asOf, int weeks)
        {
            var options = DemoOptions.Parse(new[] { "--preview", "--users", "40", "--days", "31",
                "--as-of", asOf }, DateTime.UtcNow);
            var population = new DemoPopulation(options);
            var details = Generate(options, t => t == DemoTables.CopilotUsage).For(DemoTables.CopilotUsage);
            var weekly = details.Where(r => (int)r[3] == 7).ToArray();
            var daily = details.Where(r => (int)r[3] == 28).ToDictionary(r => (r[0], r[1]));
            var firstSunday = new DateTime(2026, 8, 2);
            var sundays = Enumerable.Range(0, weeks).Select(w => firstSunday.AddDays(7 * w)).ToArray();
            var licensedUsers = Enumerable.Range(1, options.Users).Where(id => population.User(id).CopilotLicensed).ToArray();
            CollectionAssert.AreEquivalent(licensedUsers, weekly.Select(r => (int)r[0]).Distinct().ToArray());
            Assert.IsTrue(weekly.Any(r => (int)r[4] == 0), "A licensed user without use must still be measured.");
            Assert.IsTrue(weekly.Any(r => (int)r[4] > 0), "The fixture must exercise non-zero weekly counters.");
            foreach (var group in weekly.GroupBy(r => (int)r[0]))
            {
                CollectionAssert.AreEqual(sundays, group.Select(r => (DateTime)r[1]).ToArray());
                var timeline = new DemoTimeline(options, population.User(group.Key));
                foreach (var row in group)
                {
                    int end = ((DateTime)row[1] - options.Start).Days;
                    var offsets = Enumerable.Range(end - 6, 7).ToArray();
                    Assert.AreEqual(offsets.Sum(d => timeline.Day(d).CopilotTurns), row[4]);
                    Assert.AreEqual(offsets.Sum(d => Enumerable.Range(0, timeline.Day(d).CopilotTurns)
                        .Count(slot => timeline.HostIndex(d, slot) == 0)), row[5]);
                    Assert.AreEqual(0, row[6]);
                    Assert.AreEqual(offsets.Count(d => timeline.Day(d).CopilotTurns > 0), row[7]);
                    var sameDate = daily[(row[0], row[1])];
                    Assert.AreEqual(sameDate[2], row[2], "The overall last activity is as of the refresh date.");
                    CollectionAssert.AreEqual(sameDate.Skip(8).ToArray(), row.Skip(8).ToArray(),
                        "Per-app last activity and identity flags agree across periods for the same refresh date.");
                }
            }
        }

        [TestMethod]
        public void PromptCategories_CoverEveryPromptAndDefaultCategoryWithoutClassifyingResponses()
        {
            var options = DemoOptions.Parse(new[] { "--preview", "--users", "200", "--days", "35",
                "--as-of", "2026-09-01", "--areas", "copilot-history" }, DateTime.UtcNow);
            var tables = new[] { DemoTables.Interactions, DemoTables.PromptTaxonomies, DemoTables.PromptClassifications };
            var sink = Generate(options, tables.Contains);
            var taxonomy = PromptCategoryConfiguration.Defaults();
            taxonomy.ValidateAndVersion();
            var stored = sink.For(DemoTables.PromptTaxonomies).Single();
            Assert.AreEqual(taxonomy.Version, stored[0]);
            Assert.AreEqual(JsonConvert.SerializeObject(taxonomy.Categories), stored[1]);
            var interactions = sink.For(DemoTables.Interactions)
                .ToDictionary(r => (long)r[Col(DemoTables.Interactions, "id")]);
            var facts = sink.For(DemoTables.PromptClassifications);
            Assert.AreEqual(interactions.Count / 2, facts.Count);
            Assert.AreEqual(facts.Count, facts.Select(r => r[0]).Distinct().Count());
            foreach (var fact in facts)
            {
                var prompt = interactions[(long)fact[0]];
                Assert.AreEqual(1, prompt[Col(DemoTables.Interactions, "interaction_type_id")]);
                Assert.AreEqual(taxonomy.Version, fact[2]);
                Assert.AreEqual(taxonomy.Categories.Single(c => c.Id == (string)fact[1]).HumanMode, fact[3]);
            }
            CollectionAssert.AreEquivalent(taxonomy.Categories.Select(c => c.Id).ToArray(),
                facts.Select(r => (string)r[1]).Distinct().ToArray());
            foreach (var group in facts.GroupBy(r => (string)r[1]))
                Assert.IsTrue(group.Select(r => interactions[(long)r[0]][Col(DemoTables.Interactions, "user_id")])
                    .Distinct().Count() >= 10, "Every category must clear the real report's privacy threshold.");

            var full = Generate(DemoOptions.Parse(new[] { "--preview", "--users", "200", "--days", "35",
                "--as-of", "2026-09-01" }, DateTime.UtcNow), tables.Contains);
            Assert.AreEqual(JsonConvert.SerializeObject(full.Rows), JsonConvert.SerializeObject(sink.Rows),
                "The full demo and individual history area must generate the same categories.");
            var directory = Generate(Options("--areas", "directory"), tables.Contains);
            Assert.AreEqual(0, directory.Rows.Count, "Unselected history must not invent taxonomy or classification rows.");
        }

        [TestMethod]
        public void CopilotAuditAndPairedMetadata_AgreeOnUsersThreadsAndWeekdayTimestamps()
        {
            var options = Options();
            var sink = Generate(options, t => t == DemoTables.Audit || t == DemoTables.Chats || t == DemoTables.Interactions
                || t == DemoTables.InteractionSessions);
            var audits = sink.For(DemoTables.Audit).ToDictionary(r => (Guid)r[0]);
            var sessions = sink.For(DemoTables.InteractionSessions).ToDictionary(r => (int)r[0]);
            var population = new DemoPopulation(options);
            foreach (var chat in sink.For(DemoTables.Chats))
            {
                var audit = audits[(Guid)chat[0]];
                Assert.AreEqual(audit[1], chat[6]);
                Assert.AreEqual(audit[3], chat[7]);
                Assert.IsTrue(DemoCalendar.IsWeekday((DateTime)chat[7]));
                if (!population.User((int)chat[6]).CopilotLicensed) Assert.AreEqual("bizchat", chat[1]);
            }
            foreach (var pair in sink.For(DemoTables.Interactions).GroupBy(r => (string)r[3]))
            {
                Assert.AreEqual(2, pair.Count());
                var prompt = pair.Single(r => (int)r[4] == 1);
                var response = pair.Single(r => (int)r[4] == 2);
                Assert.IsTrue(population.User((int)prompt[2]).CopilotLicensed);
                Assert.IsNull(prompt[14]);
                Assert.AreEqual((DateTime)prompt[7] + TimeSpan.FromMilliseconds((int)response[14]), response[7]);
                Assert.AreEqual(prompt[2], response[2]);
                Assert.AreEqual(prompt[2], sessions[(int)prompt[1]][2]);
                Assert.IsTrue((DateTime)response[7] < options.AsOf);
            }
        }

        [TestMethod]
        public void SeededStreams_AreIdenticalAcrossBatchSizesAndChangeWithSeed()
        {
            var one = Generate(Options("--batch-size", "1"), _ => true);
            var many = Generate(Options("--batch-size", "1000"), _ => true);
            Assert.AreEqual(JsonConvert.SerializeObject(one.Rows), JsonConvert.SerializeObject(many.Rows));
            var other = Generate(Options("--seed", "100"), _ => true);
            Assert.AreNotEqual(JsonConvert.SerializeObject(one.Rows), JsonConvert.SerializeObject(other.Rows));
        }

        [TestMethod]
        public void DefaultPopulation_ProducesAllAdoptionBandsWithTheActualScorer()
        {
            var options = DemoOptions.Parse(new[] { "--preview", "--as-of", "2026-09-01" }, DateTime.UtcNow);
            var summary = DemoCommand.NewSummary(options);
            using (var sink = new CountingDemoSink(summary)) new DemoGenerator(options).Generate(sink, summary, null);
            Assert.AreEqual(600, summary.AdoptionBands.Values.Sum());
            Assert.AreEqual(6, summary.AdoptionBands.Count);
            Assert.AreEqual(5, summary.Cohorts.Count);
            Assert.IsTrue(summary.AdoptionBands.Values.All(n => n > 0));
        }

        [TestMethod]
        public void DefaultAgentInventory_ContainsEveryHealthVerdictAndCowork()
        {
            var options = DemoOptions.Parse(new[] { "--preview", "--as-of", "2026-09-01" }, DateTime.UtcNow);
            var population = new DemoPopulation(options);
            var first = new DateTime?[6];
            var last = new DateTime?[6];
            var people = Enumerable.Range(0, 6).Select(_ => new HashSet<int>()).ToArray();
            for (int id = 1; id <= options.Users; id++)
            {
                var timeline = new DemoTimeline(options, population.User(id));
                for (int day = options.Days - CopilotAdoptionOptions.Default.AgentHistoryDays; day < options.Days; day++)
                    for (int slot = 0; slot < timeline.Day(day).CopilotTurns; slot++)
                    {
                        int agent = timeline.Agent(day, slot);
                        if (agent == 0) continue;
                        var date = options.Start.AddDays(day);
                        if (!first[agent].HasValue || first[agent] > date) first[agent] = date;
                        if (!last[agent].HasValue || last[agent] < date) last[agent] = date;
                        people[agent].Add(id);
                    }
            }
            var expected = new[] { AgentHealth.Keep, AgentHealth.Review, AgentHealth.Retire, AgentHealth.New };
            for (int agent = 1; agent <= 4; agent++)
            {
                Assert.IsTrue(people[agent].Count > 0);
                var scored = CopilotAdoptionScoring.ScoreAgent(new AgentUsageQueryRow
                {
                    AgentId = agent, IsCustomAgent = true, Users = people[agent].Count,
                    FirstUsedUtc = first[agent], LastUsedUtc = last[agent]
                }, options.AsOf);
                Assert.AreEqual(expected[agent - 1], scored.Health);
            }
            Assert.IsTrue(people[5].Count > 0, "The Cowork surface must be present in the default demo.");
        }

        [TestMethod]
        public void OfficeAppAndDeviceRows_IncludeTheAppsActuallyUsedForCopilot()
        {
            var options = Options();
            var sink = Generate(options, t => t == DemoTables.Platforms || t == DemoTables.TeamsDevices || t == DemoTables.Chats);
            var apps = sink.For(DemoTables.Platforms).ToDictionary(r => ((int)r[0], (DateTime)r[1]));
            var devices = sink.For(DemoTables.TeamsDevices).ToDictionary(r => ((int)r[0], (DateTime)r[1]));
            var field = new Dictionary<string, string>
            {
                ["Teams"] = "teams", ["Word"] = "word", ["Outlook"] = "outlook",
                ["Excel"] = "excel", ["PowerPoint"] = "powerpoint", ["OneNote"] = "onenote"
            };
            foreach (var chat in sink.For(DemoTables.Chats))
            {
                var date = ((DateTime)chat[7]).Date;
                if (date > options.ReportEnd || !field.TryGetValue((string)chat[1], out var column)) continue;
                var key = ((int)chat[6], date);
                int index = DemoTables.Platforms.Columns.Select(c => c.Name).ToList().IndexOf(column);
                Assert.AreEqual(true, apps[key][index]);
                Assert.AreEqual(date, apps[key][2]);
                if ((string)chat[1] == "Teams") Assert.AreEqual(date, devices[key][2]);
            }
        }

        [TestMethod]
        public void PageTitles_AreUniqueAndSharedAcrossSitesWithValidHitReferences()
        {
            var sink = Generate(Options(), t => t == DemoTables.Titles || t == DemoTables.Hits || t == DemoTables.Urls);
            var titles = sink.For(DemoTables.Titles);
            Assert.AreEqual(DemoWebCatalogue.UrlCount, titles.Count);
            Assert.AreEqual(titles.Count, titles.Select(r => (string)r[1]).Distinct(StringComparer.OrdinalIgnoreCase).Count());

            // Every URL must be distinct too. IX_urls_full_url is UNIQUE WITH IGNORE_DUP_KEY = ON, so
            // a duplicate is silently DISCARDED at insert rather than rejected - and the first symptom
            // is a foreign-key failure several tables later, in a completely unrelated area.
            var urls = sink.For(DemoTables.Urls);
            Assert.AreEqual(DemoWebCatalogue.UrlCount, urls.Count);
            Assert.AreEqual(urls.Count, urls.Select(r => (string)r[1]).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                "Duplicate URLs are dropped by IGNORE_DUP_KEY, leaving dangling references.");

            var keys = new HashSet<int>(titles.Select(r => (int)r[0]));
            var hits = sink.For(DemoTables.Hits);
            Assert.IsTrue(hits.Select(r => (int)r[0]).Distinct().Count() > DemoWebCatalogue.PagesPerSite,
                "Exercise more than one site's pages.");
            foreach (var hit in hits)
            {
                Assert.IsTrue(keys.Contains((int)hit[3]));
                Assert.AreEqual(hit[0], hit[3], "Each page has exactly one title, so the ids match.");
            }
        }

        [TestMethod]
        public void NeverActivePopulation_HasCoverageButNoInventedActions()
        {
            var options = Options("--mix", "0,0,0,100,0");
            var sink = Generate(options, t => t == DemoTables.Teams || t == DemoTables.CopilotUsage || t == DemoTables.Audit || t == DemoTables.Platforms);
            Assert.AreEqual(0, sink.For(DemoTables.Audit).Count);
            Assert.AreEqual(options.Users * (options.Days - 2), sink.For(DemoTables.Teams).Count);
            foreach (var row in sink.For(DemoTables.Teams))
            {
                Assert.IsNull(row[2]);
                Assert.IsTrue(row.Skip(3).All(v => Convert.ToInt64(v) == 0));
            }
            foreach (var row in sink.For(DemoTables.Platforms))
            {
                Assert.IsNull(row[2]);
                Assert.IsTrue(row.Skip(3).All(v => !(bool)v));
            }
            foreach (var row in sink.For(DemoTables.CopilotUsage)) { Assert.IsNull(row[2]); Assert.AreEqual(0, row[4]); Assert.AreEqual(0, row[7]); }
        }

        [TestMethod]
        public void DlpEvents_AreAMinorityOfInteractionsAndSeparateBlockedFromAuditedOnly()
        {
            var options = Options();
            var sink = Generate(options, t => t == DemoTables.Chats || t == DemoTables.CopilotDlpEvents
                || t == DemoTables.DlpRuleMatches || t == DemoTables.DlpPolicies || t == DemoTables.DlpRules
                || t == DemoTables.DlpActions || t == DemoTables.SensitivityLabels);

            var chats = sink.For(DemoTables.Chats);
            var dlp = sink.For(DemoTables.CopilotDlpEvents);
            var tenant = sink.For(DemoTables.DlpRuleMatches);

            Assert.IsTrue(chats.Count > 0, "The fixture must produce Copilot interactions to attach DLP events to.");
            Assert.IsTrue(dlp.Count > 0, "The demo database must contain DLP events, or the DLP page renders empty.");

            // A healthy tenant blocks a small minority of Copilot use. A demo database where most
            // interactions were blocked would misrepresent the product to whoever is being shown it.
            Assert.IsTrue(dlp.Count < chats.Count / 4,
                $"DLP events ({dlp.Count}) should be a small minority of interactions ({chats.Count}).");

            // The page's central distinction. Without both present the "Blocked" vs "Audited only"
            // columns can't be demonstrated - and a bug collapsing them would go unnoticed.
            const int blockedIndex = 7;
            Assert.IsTrue(dlp.Any(r => (bool)r[blockedIndex]), "Some DLP events must be genuine blocks.");
            Assert.IsTrue(dlp.Any(r => !(bool)r[blockedIndex]),
                "Some DLP events must be audited-only, so the report's simulation case is demonstrated.");

            // Every event must point at a real chat and real dimensions, or the merge/report joins drop it.
            var chatIds = new HashSet<Guid>(chats.Select(r => (Guid)r[0]));
            int policyCount = sink.For(DemoTables.DlpPolicies).Count;
            int ruleCount = sink.For(DemoTables.DlpRules).Count;
            int actionCount = sink.For(DemoTables.DlpActions).Count;
            int labelCount = sink.For(DemoTables.SensitivityLabels).Count;
            Assert.IsTrue(policyCount > 1 && ruleCount == policyCount && actionCount > 0 && labelCount > 0);

            foreach (var row in dlp)
            {
                Assert.IsTrue(chatIds.Contains((Guid)row[0]), "Every DLP event must belong to a generated interaction.");
                Assert.IsTrue((int)row[1] >= 1 && (int)row[1] <= policyCount, "policy id out of range");
                Assert.IsTrue((int)row[2] >= 1 && (int)row[2] <= ruleCount, "rule id out of range");
                Assert.IsTrue((int)row[3] >= 1 && (int)row[3] <= actionCount, "action id out of range");
                Assert.IsTrue((int)row[6] >= 1 && (int)row[6] <= labelCount, "sensitivity label id out of range");
            }

            // The tenant-wide feed is populated too, so the page's second section isn't empty.
            Assert.AreEqual(dlp.Count, tenant.Count);

            // A rule in "Audit only" mode must never be recorded as a block - that is exactly the
            // classification CopilotDlpRules makes, and the demo data has to agree with the importer.
            var rulesByPolicy = sink.For(DemoTables.DlpRules).ToDictionary(r => (int)r[0], r => (string)r[5]);
            foreach (var row in dlp)
            {
                if (rulesByPolicy[(int)row[2]] == "Audit only")
                    Assert.IsFalse((bool)row[blockedIndex], "An 'Audit only' rule withheld nothing and must not be a block.");
            }
        }

        [TestMethod]
        public void AgentCosts_FollowTheGeneratedAgentTrafficAndCoverEveryBillingDimension()
        {
            var options = Options();
            var sink = Generate(options, t => t == DemoTables.Chats || t == DemoTables.StudioCredits);
            var credits = sink.For(DemoTables.StudioCredits);
            Assert.IsTrue(credits.Count > 0, "The demo must bill the agent traffic it generated.");

            // What the audit half of the demo says happened, so the billing half can be checked against it
            // rather than against itself. Cowork is excluded: it is not a Copilot Studio agent.
            var traffic = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
            foreach (var chat in sink.For(DemoTables.Chats))
            {
                if (chat[Col(DemoTables.Chats, "agent_id")] == null) continue;
                int agent = (int)chat[Col(DemoTables.Chats, "agent_id")];
                if (agent > DemoAgentCosts.Agents.Length) continue;
                string key = TrafficKey(DemoAgentCosts.Agents[agent - 1].AgentId,
                    ((DateTime)chat[Col(DemoTables.Chats, "time_stamp")]).Date);
                if (!traffic.TryGetValue(key, out var users)) traffic.Add(key, users = new HashSet<int>());
                users.Add((int)chat[Col(DemoTables.Chats, "user_id")]);
            }
            Assert.IsTrue(traffic.Count > 0, "This population must use agents, or the check below proves nothing.");

            var billedDays = new HashSet<string>(StringComparer.Ordinal);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            var harnesses = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in credits)
            {
                var date = (DateTime)row[Col(DemoTables.StudioCredits, "usage_date")];
                var agentId = (string)row[Col(DemoTables.StudioCredits, "agent_id")];
                string key = TrafficKey(agentId, date);
                Assert.IsTrue(traffic.ContainsKey(key), "Billed credits must have real synthetic usage behind them.");
                billedDays.Add(key);

                var feature = (string)row[Col(DemoTables.StudioCredits, "feature_name")];
                Assert.AreEqual(CopilotStudioHarnessClassifier.Classify(feature),
                    (string)row[Col(DemoTables.StudioCredits, "harness")],
                    "The demo must classify a harness exactly as the importer would.");
                harnesses.Add((string)row[Col(DemoTables.StudioCredits, "harness")]);

                Assert.IsNull(row[Col(DemoTables.StudioCredits, "distinct_users")],
                    "Microsoft's usage reports give no number of people for a line, so the demo invents none.");

                var billed = (decimal)row[Col(DemoTables.StudioCredits, "billed_credits")];
                Assert.IsTrue(billed > 0m, "A zero-credit row is not something the API reports.");
                var waived = row[Col(DemoTables.StudioCredits, "non_billed_credits")];
                if (waived != null) Assert.IsTrue((decimal)waived <= billed);

                Assert.IsNull(row[Col(DemoTables.StudioCredits, "last_refreshed_utc")],
                    "The usage report carries no Microsoft refresh stamp."); 

                // The (usage_date, dimension_hash) unique index is the upsert key: a duplicate here would
                // fail the insert against the real schema rather than merely look odd.
                Assert.IsTrue(keys.Add(date.ToString("yyyy-MM-dd") + "|"
                    + (string)row[Col(DemoTables.StudioCredits, "dimension_hash")]), "Duplicate upsert key.");
            }
            CollectionAssert.AreEquivalent(traffic.Keys.ToList(), billedDays.ToList(),
                "Every agent-day of synthetic usage must produce billed credits, and no other day may.");

            // The page pivots on harness, and two of the three values it can show are only reachable through
            // the feature names below - an all-"StandardOrCopilotChat" demo would never exercise them.
            CollectionAssert.IsSubsetOf(
                new[] { CopilotStudioHarness.StandardOrCopilotChat, CopilotStudioHarness.GitHubCopilot, CopilotStudioHarness.Unknown },
                DemoAgentCosts.Agents.SelectMany(a => a.Slices)
                    .Select(s => CopilotStudioHarnessClassifier.Classify(s.FeatureName)).Distinct().ToList());
            Assert.IsTrue(harnesses.Contains(CopilotStudioHarness.StandardOrCopilotChat));

            // Every filter the page offers must have something behind it somewhere in the window.
            foreach (var column in new[] { "environment_id", "feature_name" })
            {
                Assert.IsTrue(credits.Any(r => r[Col(DemoTables.StudioCredits, column)] != null),
                    "No value was generated for the filter dimension " + column);
            }
        }

        /// <summary>
        /// The demo matches what the import can now know: Microsoft's Copilot Credit usage reports bill per agent and carry
        /// no person, so there is no per-person Copilot Studio row and no per-agent number of people.
        /// </summary>
        [TestMethod]
        public void AgentCosts_HaveNoPerPersonRowsAndNoNumberOfPeople_LikeTheUsageReports()
        {
            var options = Options();
            var sink = Generate(options, t => t == DemoTables.StudioUserCredits || t == DemoTables.StudioCredits);

            Assert.AreEqual(0, sink.For(DemoTables.StudioUserCredits).Count, "No supported source attributes Copilot Studio credits to a person.");
            var credits = sink.For(DemoTables.StudioCredits);
            Assert.IsTrue(credits.Count > 0);
            Assert.IsTrue(credits.All(r => r[Col(DemoTables.StudioCredits, "distinct_users")] == null),
                "The usage report gives no number of people for a line.");
        }

        [TestMethod]
        public void AzureCosts_BillFixedMetersEveryDayAndTokenMetersOnlyWhereThereWasTraffic()
        {
            var options = Options();
            var sink = Generate(options, t => t == DemoTables.AzureCosts || t == DemoTables.StudioCredits);
            var rows = sink.For(DemoTables.AzureCosts);
            Assert.IsTrue(rows.Count > 0);

            int fixedMeters = DemoAgentCosts.AzureMeters.Count(m => m.CostPerDay > 0m);
            var byDate = rows.GroupBy(r => (DateTime)r[Col(DemoTables.AzureCosts, "usage_date")]).ToList();
            Assert.AreEqual(options.Days, byDate.Count,
                "Deployed resources cost money on every day of the window, including weekends.");

            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var day in byDate)
            {
                Assert.IsTrue(day.Count() >= fixedMeters, "Every fixed meter bills every day.");
                bool estimated = day.Key >= options.AsOf.AddDays(-DemoAgentCosts.EstimatedTrailingDays);
                foreach (var row in day)
                {
                    Assert.AreEqual(estimated, (bool)row[Col(DemoTables.AzureCosts, "is_estimated")],
                        "Only the days Microsoft has not closed yet are estimates.");
                    Assert.AreEqual(DemoAgentCosts.Currency, (string)row[Col(DemoTables.AzureCosts, "currency")]);
                    Assert.IsTrue((decimal)row[Col(DemoTables.AzureCosts, "cost")] > 0m);
                    Assert.IsTrue(((string)row[Col(DemoTables.AzureCosts, "resource_id")])
                        .StartsWith(DemoAgentCosts.Scope + "/resourceGroups/", StringComparison.Ordinal));
                    Assert.IsTrue(keys.Add(day.Key.ToString("yyyy-MM-dd") + "|"
                        + (string)row[Col(DemoTables.AzureCosts, "row_hash")]), "Duplicate upsert key.");
                }
            }

            // Token meters follow usage. A day with no agent traffic must not invent inference spend.
            var busyDates = new HashSet<DateTime>(sink.For(DemoTables.StudioCredits)
                .Select(r => (DateTime)r[Col(DemoTables.StudioCredits, "usage_date")]));
            var tokenMeter = DemoAgentCosts.AzureMeters.First(m => m.CostPerDay == 0m && m.CostPerTurn > 0m).MeterName;
            foreach (var day in byDate)
            {
                bool billedTokens = day.Any(r => (string)r[Col(DemoTables.AzureCosts, "meter_name")] == tokenMeter);
                Assert.AreEqual(busyDates.Contains(day.Key), billedTokens,
                    "Inference meters must appear exactly on the days the agents were used.");
            }

            // More than one value on every Azure pivot the report offers, or its pickers are dead ends.
            foreach (var column in new[] { "resource_group", "service_name", "meter_category", "meter_sub_category", "meter_name", "resource_id" })
                Assert.IsTrue(rows.Select(r => (string)r[Col(DemoTables.AzureCosts, column)]).Distinct().Count() > 1, column);
        }

        [TestMethod]
        public void CapacitySnapshotsAndImportLogs_ReportAnHonestEntitlementAndACleanRun()
        {
            var options = Options();
            var sink = Generate(options, t => t == DemoTables.StudioCapacity || t == DemoTables.AgentCostImports
                || t == DemoTables.StudioCredits);

            var capacity = sink.For(DemoTables.StudioCapacity);
            Assert.AreEqual(options.Days, capacity.Count, "One entitlement snapshot per day.");
            var entitled = (decimal)capacity[0][Col(DemoTables.StudioCapacity, "entitled")];
            Assert.IsTrue(entitled > 0m);
            foreach (var row in capacity)
            {
                var consumed = (decimal)row[Col(DemoTables.StudioCapacity, "consumed")];
                var available = (decimal)row[Col(DemoTables.StudioCapacity, "available")];
                var overage = (decimal)row[Col(DemoTables.StudioCapacity, "pay_as_you_go_consumed")];
                Assert.AreEqual(entitled, (decimal)row[Col(DemoTables.StudioCapacity, "entitled")],
                    "Purchased capacity does not move day to day.");
                Assert.AreEqual("MonthToDate", (string)row[Col(DemoTables.StudioCapacity, "consumption_type")]);
                Assert.AreEqual(overage > 0m ? "Overage" : "WithinCapacity", (string)row[Col(DemoTables.StudioCapacity, "status")]);
                Assert.AreEqual(Math.Max(0m, entitled - consumed), available);
                Assert.IsTrue((DateTime)row[Col(DemoTables.StudioCapacity, "snapshot_utc")]
                    >= (DateTime)row[Col(DemoTables.StudioCapacity, "consumption_as_of")],
                    "Consumption is always as of a day we have already reached.");
            }

            // Month-to-date restarts with the calendar month rather than running away over the window.
            var consumedByDate = capacity.ToDictionary(
                r => (DateTime)r[Col(DemoTables.StudioCapacity, "consumption_as_of")],
                r => (decimal)r[Col(DemoTables.StudioCapacity, "consumed")]);
            foreach (var pair in consumedByDate)
            {
                var previous = pair.Key.AddDays(-1);
                if (pair.Key.Day == 1 || !consumedByDate.ContainsKey(previous)) continue;
                Assert.IsTrue(pair.Value >= consumedByDate[previous], "Month-to-date consumption cannot fall mid-month.");
            }
            Assert.IsTrue(consumedByDate.Any(p => p.Key.Day == 1 && p.Value < entitled));

            var logs = sink.For(DemoTables.AgentCostImports);
            var names = new[]
            {
                AgentCostImportNames.CopilotStudioCredits,
                AgentCostImportNames.CopilotStudioCapacity, AgentCostImportNames.AzureCostManagement,
            };
            CollectionAssert.AreEquivalent(names,
                logs.Select(r => (string)r[Col(DemoTables.AgentCostImports, "import_name")]).Distinct().ToList(),
                "Every agent-cost import needs a log row, or the report cannot tell 'never ran' from 'nothing to import'.");
            Assert.AreEqual(names.Length * DemoAgentCosts.ImportLogDays, logs.Count);
            foreach (var row in logs)
            {
                Assert.IsNull(row[Col(DemoTables.AgentCostImports, "error")], "The demo's imports all succeeded.");
                Assert.AreEqual((int)row[Col(DemoTables.AgentCostImports, "rows_read")],
                    (int)row[Col(DemoTables.AgentCostImports, "rows_saved")]);
            }

            // The report reads this setting, not the rows, to decide whether to explain an empty page.
            var settings = new Common.Entities.ImportTaskSettings(DemoPortalReadiness.RequiredImportJobSettings);
            Assert.IsTrue(settings.CopilotStudioCredits);
            Assert.IsTrue(settings.AzureCostManagement);
        }

        [TestMethod]
        public void PopulationThatNeverUsesAnAgent_IsBilledForInfrastructureButNeverForCredits()
        {
            var options = Options("--mix", "0,0,0,100,0");
            var sink = Generate(options, t => t == DemoTables.StudioCredits || t == DemoTables.StudioUserCredits
                || t == DemoTables.StudioCapacity || t == DemoTables.AzureCosts || t == DemoTables.AgentCostImports);

            Assert.AreEqual(0, sink.For(DemoTables.StudioCredits).Count, "No usage, no billed credits.");
            Assert.AreEqual(0, sink.For(DemoTables.StudioUserCredits).Count);
            Assert.AreEqual(0, sink.For(DemoTables.StudioCapacity).Count,
                "An entitlement this product never observed must not be invented.");

            // Azure is the deliberate exception: the resources exist and are billed whether or not anyone
            // talks to the agents. The log rows are written too, so the page can say the import ran cleanly
            // and simply found nothing rather than leaving an unexplained zero.
            Assert.IsTrue(sink.For(DemoTables.AzureCosts).Count > 0);
            Assert.IsTrue(sink.For(DemoTables.AgentCostImports).Count > 0);
            Assert.IsTrue(sink.For(DemoTables.AgentCostImports)
                .Where(r => (string)r[Col(DemoTables.AgentCostImports, "import_name")] == AgentCostImportNames.CopilotStudioCredits)
                .All(r => (int)r[Col(DemoTables.AgentCostImports, "rows_saved")] == 0));
        }

        [TestMethod]
        public void PromptKeyPhrases_AreOneToThreeDistinctPhrasesOnAnalysedPromptsOnly()
        {
            var options = DemoOptions.Parse(new[] { "--preview", "--users", "120", "--days", "35",
                "--as-of", "2026-09-01", "--areas", "copilot-history" }, DateTime.UtcNow);
            var sink = Generate(options, t => t == DemoTables.Interactions || t == DemoTables.InteractionKeywords
                || t == DemoTables.Keywords);
            var keywords = sink.For(DemoTables.Keywords).ToDictionary(r => (int)r[0], r => (string)r[1]);
            Assert.AreEqual(DemoCopilotPersonas.FirstKeywordId - 1 + DemoCopilotPersonas.KeywordCount, keywords.Count,
                "The prompt key phrases follow the Teams channel keywords, which keep ids 1-5.");
            Assert.IsTrue(keywords.Count <= 205, "Key phrases must stay a bounded vocabulary.");
            Assert.IsTrue(keywords.Values.Any(k => k.Contains("Προϋπολογισμός")),
                "A key phrase is customer text, so the demo must carry Unicode ones.");

            var phrases = sink.For(DemoTables.InteractionKeywords).GroupBy(r => (long)r[0])
                .ToDictionary(g => g.Key, g => g.Select(r => (int)r[1]).ToList());
            int analysed = 0, unanalysed = 0;
            foreach (var row in sink.For(DemoTables.Interactions))
            {
                phrases.TryGetValue((long)row[Col(DemoTables.Interactions, "id")], out var ids);
                bool prompt = (int)row[Col(DemoTables.Interactions, "interaction_type_id")] == 1;
                if (!prompt || row[Col(DemoTables.Interactions, "language_id")] == null)
                {
                    Assert.IsNull(ids, "Azure AI Language only extracts key phrases from the user prompts it analysed.");
                    if (prompt) unanalysed++;
                    continue;
                }
                analysed++;
                Assert.IsNotNull(ids, "Every analysed prompt must carry key phrases.");
                Assert.IsTrue(ids.Count >= 1 && ids.Count <= DemoCopilotPersonas.MaxKeywordsPerPrompt);
                Assert.AreEqual(ids.Count, ids.Distinct().Count(), "(interaction_id, keyword_id) is unique in the real schema.");
                Assert.IsTrue(ids.All(k => k >= DemoCopilotPersonas.FirstKeywordId && keywords.ContainsKey(k)),
                    "Prompt key phrases must not reuse the Teams channel keywords.");
            }
            Assert.IsTrue(analysed > 0 && unanalysed > 0, "The fixture must contain analysed and unanalysed prompts.");
            Assert.AreEqual(analysed, phrases.Count);
            Assert.IsTrue(phrases.Values.Any(p => p.Count == 1) && phrases.Values.Any(p => p.Count == 3));
        }

        [TestMethod]
        public void PromptCategories_FollowTheDepartmentPersonaWithASmallOtherShare()
        {
            var options = DemoOptions.Parse(new[] { "--preview", "--users", "300", "--days", "35",
                "--as-of", "2026-09-01", "--areas", "copilot-history" }, DateTime.UtcNow);
            var sink = Generate(options, t => t == DemoTables.Interactions || t == DemoTables.PromptClassifications);
            var population = new DemoPopulation(options);
            var department = sink.For(DemoTables.Interactions).ToDictionary(r => (long)r[Col(DemoTables.Interactions, "id")],
                r => SeedDataCatalogue.Departments[population.User((int)r[Col(DemoTables.Interactions, "user_id")]).Department]);
            var facts = sink.For(DemoTables.PromptClassifications);
            foreach (var group in facts.GroupBy(f => department[(long)f[0]]).OrderBy(g => g.Key))
                TestContext.WriteLine("{0}: {1}", group.Key, string.Join(", ", group.GroupBy(f => (string)f[1])
                    .OrderByDescending(c => c.Count()).Select(c => c.Key + " " + (c.Count() / (double)group.Count()).ToString("P0"))));
            var top = facts.GroupBy(f => department[(long)f[0]]).ToDictionary(g => g.Key,
                g => g.GroupBy(f => (string)f[1]).OrderByDescending(c => c.Count()).First().Key);
            Assert.AreEqual("analysis", top["Finance"]);
            Assert.AreEqual("content-drafting", top["Sales"]);
            Assert.AreEqual("document-editing", top["Legal"]);
            Assert.AreEqual("delegated-problem-solving", top["Engineering"]);
            Assert.AreEqual("content-drafting", top["Marketing"]);

            double other = facts.Count(f => (string)f[1] == "other") / (double)facts.Count;
            Assert.IsTrue(other > 0.02 && other < 0.06, "'other' must stay a small residue, not " + other.ToString("P1"));
        }

        [TestMethod]
        public void AgentTurns_CarryTheImportersCreditEstimate_GroundedExactlyWhenATenantResourceWasRead()
        {
            var sink = Generate(Options(), t => t == DemoTables.Chats || t == DemoTables.Resources || t == DemoTables.Agents);
            var agents = sink.For(DemoTables.Agents).ToDictionary(r => (int)r[0],
                r => CopilotAgentClassifier.ClassifyStoredAgentId((string)r[Col(DemoTables.Agents, "agent_id")]));
            for (int agent = 1; agent < DemoCopilotPersonas.CoworkAgent; agent++)
            {
                Assert.AreEqual(CopilotAgentKind.CustomEngine, agents[agent].Kind, "Only a custom-engine agent is priced.");
                Assert.AreEqual(CopilotAgentOrigin.CustomerBuilt, agents[agent].Origin);
            }
            Assert.AreEqual(CopilotAgentOrigin.Microsoft, agents[DemoCopilotPersonas.CoworkAgent].Origin);

            var read = sink.For(DemoTables.Resources).GroupBy(r => (Guid)r[0]).ToDictionary(g => g.Key, g => g.ToList());
            Assert.IsTrue(read.Values.All(r => r.Count <= 2 && r.Select(x => x[1]).Distinct().Count() == r.Count),
                "A turn lists at most two distinct resources.");
            int priced = 0, grounded = 0, ungroundedWithResource = 0;
            foreach (var chat in sink.For(DemoTables.Chats))
            {
                int total = (int)chat[Col(DemoTables.Chats, "copilot_credit_estimate_total")];
                var json = (string)chat[Col(DemoTables.Chats, "copilot_credit_estimate_json")];
                var agent = chat[Col(DemoTables.Chats, "agent_id")];
                if (agent == null)
                {
                    Assert.AreEqual(0, total, "Copilot without an agent is not billed in Copilot Credits.");
                    Assert.IsNull(json);
                    continue;
                }
                var estimate = Newtonsoft.Json.Linq.JObject.Parse(json);
                Assert.AreEqual(total, (int)estimate["TotalCredits"], "The column and its JSON must agree, as the importer stores them.");
                if ((int)agent == DemoCopilotPersonas.CoworkAgent)
                {
                    Assert.AreEqual(0, total);
                    Assert.AreEqual("MicrosoftAgent", (string)estimate["AgentCreditBasis"]);
                    continue;
                }
                if (total > 0) priced++;
                if ((string)estimate["AgentCreditBasis"] != "CustomEngine")
                {
                    Assert.AreEqual("NoMessages", (string)estimate["AgentCreditBasis"]);
                    Assert.AreEqual(0, total);
                    continue;
                }
                read.TryGetValue((Guid)chat[0], out var resources);
                bool tenant = resources != null && resources.Any(r => IsTenantResource((int)r[1]));
                bool charged = (int)estimate["TenantGraphGroundedAnswers"] > 0;
                Assert.AreEqual(tenant, charged, "The +10 grounding charge applies exactly when the turn read tenant content.");
                if (charged) grounded++;
                else if (resources != null) ungroundedWithResource++;
            }
            Assert.IsTrue(priced > 0 && grounded > 0 && ungroundedWithResource > 0,
                "The fixture must price agent turns, ground some on tenant content and read the public web on others.");
        }

        private static bool IsTenantResource(int resource) =>
            CopilotAccessedResourceTaxonomy.IsTenantContentUrl(DemoCopilotPersonas.ResourceSiteUrl(resource))
            || CopilotAccessedResourceTaxonomy.Classify(DemoCopilotPersonas.ResourceTypeName(resource)) == CopilotResourceTypeKind.TenantContent;

        [TestMethod]
        public void AgentCreditEstimates_AverageCloseToWhatEachAgentIsBilledPerTurn()
        {
            var options = DemoOptions.Parse(new[] { "--preview", "--users", "300", "--days", "120",
                "--as-of", "2026-09-01", "--areas", "copilot" }, DateTime.UtcNow);
            var sink = Generate(options, t => t == DemoTables.Chats);
            var turns = new int[DemoCopilotPersonas.CoworkAgent + 1];
            var credits = new long[DemoCopilotPersonas.CoworkAgent + 1];
            foreach (var chat in sink.For(DemoTables.Chats))
            {
                var agent = chat[Col(DemoTables.Chats, "agent_id")];
                if (agent == null) continue;
                turns[(int)agent]++;
                credits[(int)agent] += (int)chat[Col(DemoTables.Chats, "copilot_credit_estimate_total")];
            }
            for (int agent = 1; agent <= DemoAgentCosts.Agents.Length; agent++)
            {
                var billed = (double)DemoAgentCosts.Agents[agent - 1].CreditsPerTurn;
                double mean = credits[agent] / (double)turns[agent];
                TestContext.WriteLine("{0}: {1} turns, mean estimate {2:0.00} vs billed {3:0.00} credits per turn",
                    DemoAgentCosts.Agents[agent - 1].AgentName, turns[agent], mean, billed);
                Assert.IsTrue(turns[agent] >= 50, "Too few turns to judge agent " + agent);
                Assert.IsTrue(mean >= billed * 0.75 && mean <= billed * 1.25,
                    "The estimate must tell the same story as the billed ledger for agent " + agent);
            }
            Assert.IsTrue(turns[DemoCopilotPersonas.CoworkAgent] > 0);
            Assert.AreEqual(0L, credits[DemoCopilotPersonas.CoworkAgent], "Microsoft's own agents are never priced.");
        }

        private static string TrafficKey(string agentId, DateTime date) =>
            agentId + "|" + date.ToString("yyyy-MM-dd");

        private static int Col(DemoTable table, string column)
        {
            for (int i = 0; i < table.Columns.Count; i++)
                if (table.Columns[i].Name == column) return i;
            throw new InvalidOperationException("No column " + column + " on " + table.Name);
        }

        [TestMethod]
        public void DeclaredRows_StayWithinParameterAndTextLimitsAndPreserveUnicode()
        {
            var sink = Generate(Options(), _ => true);
            foreach (var table in DemoTables.All)
            {
                Assert.IsTrue(table.BatchLimit(1000) <= 1000);
                Assert.IsTrue(table.BatchLimit(1000) * table.Columns.Count <= 2000);
                foreach (var row in sink.For(table))
                {
                    table.ValidateValues(row);
                    Assert.AreEqual(table.Columns.Count, row.Length);
                    for (int i = 0; i < row.Length; i++)
                        if (row[i] is string text && table.Columns[i].Size > 0)
                            Assert.IsTrue(text.Length <= table.Columns[i].Size, table.Name + "." + table.Columns[i].Name);
                }
            }
            Assert.IsTrue(sink.For(DemoTables.Urls).Any(r => ((string)r[1]).Contains("Καλημέρα")));
            Assert.IsTrue(sink.For(DemoTables.States).Any(r => (string)r[1] == "Αττική"));
            Assert.IsTrue(sink.For(DemoTables.StudioCredits)
                .Any(r => ((string)r[Col(DemoTables.StudioCredits, "agent_name")] ?? string.Empty).Contains("Καλημέρα")),
                "An agent name is customer-named text, so the demo must prove that column carries Unicode.");
            Assert.ThrowsException<InvalidOperationException>(() => DemoTables.WebCities.ValidateValues(new object[] { 1, "Αθήνα" }));
            DemoTables.States.ValidateValues(new object[] { 1, "Αττική" });
        }

        [TestMethod]
        [TestCategory("Scale")]
        public void StreamingGeneration_300000Users50Skus_OptInBenchmark()
        {
            if (Environment.GetEnvironmentVariable("RUN_DEMO_SCALE") != "1")
                Assert.Inconclusive("Set RUN_DEMO_SCALE=1 and select this test explicitly; this streams a large synthetic history without SQL.");
            var options = DemoOptions.Parse(new[] { "--preview", "--users", "300000", "--skus", "50", "--days", "31",
                "--as-of", "2026-09-01" }, DateTime.UtcNow);
            var summary = DemoCommand.NewSummary(options);
            var stopwatch = Stopwatch.StartNew();
            using (var sink = new CountingDemoSink(summary)) new DemoGenerator(options).Generate(sink, summary, null);
            stopwatch.Stop();
            summary.Status = "Preview";
            summary.ElapsedMilliseconds = stopwatch.ElapsedMilliseconds;
            using (var process = Process.GetCurrentProcess()) summary.PeakWorkingSetBytes = process.PeakWorkingSet64;
            Assert.AreEqual(300000L * 29, summary.Rows["teams_user_activity_log"]);
            Assert.AreEqual(300000L * 29, summary.Rows["outlook_user_activity_log"]);
            Assert.AreEqual(300000L * 29, summary.Rows["sharepoint_user_activity_log"]);
            Assert.AreEqual(300000L * 29, summary.Rows["onedrive_user_activity_log"]);
            Assert.IsTrue(summary.Rows["user_license_type_lookups"] > 3000000);
            Assert.AreEqual(180000, summary.AdoptionBands.Values.Sum());
            TestContext.WriteLine(JsonConvert.SerializeObject(summary, Formatting.Indented));
        }

        internal static RecordingSink Generate(DemoOptions options, Func<DemoTable, bool> capture)
        {
            var recording = new RecordingSink(capture);
            var summary = DemoCommand.NewSummary(options);
            using (var sink = new CountingDemoSink(summary, recording)) new DemoGenerator(options).Generate(sink, summary, null);
            return recording;
        }

        internal sealed class RecordingSink : IDemoSink
        {
            private readonly Func<DemoTable, bool> _capture;
            public Dictionary<string, List<object[]>> Rows { get; } = new Dictionary<string, List<object[]>>();
            public RecordingSink(Func<DemoTable, bool> capture) { _capture = capture; }
            public void Write(DemoTable table, params object[] values)
            {
                if (!_capture(table)) return;
                if (!Rows.TryGetValue(table.Name, out var rows)) { rows = new List<object[]>(); Rows.Add(table.Name, rows); }
                rows.Add(values);
            }
            public List<object[]> For(DemoTable table) => Rows.TryGetValue(table.Name, out var rows) ? rows : new List<object[]>();
            public void Flush() { }
            public void Dispose() { }
        }
    }
}

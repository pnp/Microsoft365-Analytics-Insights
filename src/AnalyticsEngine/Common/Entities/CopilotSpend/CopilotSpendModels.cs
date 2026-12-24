using Common.Entities.Copilot;
using Common.Entities.CopilotAdoption;
using Common.Entities.CopilotInvestment;
using Common.Entities.UserFilters;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Common.Entities.CopilotSpend
{
    /// <summary>
    /// Copilot spend: who consumed what, when, from which source and where in the organisation. Facts only - no value,
    /// return, break-even or recommendation, and no price, so it needs no assumptions.
    /// </summary>
    /// <remarks>
    /// Two sources are kept apart and never added: the Copilot Studio ledger is billed usage by day, so it sums over a
    /// period; the preview Copilot credit balances are each person's latest reading in a period the source does not
    /// identify, so they are reported as balances on a date, never as a sum of days.
    /// </remarks>
    public sealed class CopilotSpendSummary
    {
        [JsonProperty("generatedUtc")]
        public DateTime GeneratedUtc { get; set; }

        [JsonProperty("fromUtc")]
        public DateTime FromUtc { get; set; }

        [JsonProperty("toUtc")]
        public DateTime ToUtc { get; set; }

        [JsonProperty("windowDays")]
        public int WindowDays { get; set; }

        /// <summary>True when an administrator's or a reader's filter narrows the view; tenant-only facts are then withheld.</summary>
        [JsonProperty("filtered")]
        public bool Filtered { get; set; }

        [JsonProperty("userFilter")]
        public UserFilterEcho UserFilter { get; set; }

        [JsonProperty("globalFilter")]
        public GlobalFilterEcho GlobalFilter { get; set; }

        [JsonProperty("studio")]
        public CopilotSpendStudio Studio { get; set; } = new CopilotSpendStudio();

        [JsonProperty("balances")]
        public CopilotSpendBalances Balances { get; set; } = new CopilotSpendBalances();

        [JsonProperty("organisation")]
        public CopilotSpendOrganisation Organisation { get; set; } = new CopilotSpendOrganisation();

        /// <summary>How many people consumed anything, or carry a balance flag, in this view.</summary>
        [JsonProperty("peopleCount")]
        public int PeopleCount { get; set; }

        [JsonProperty("individualDataHidden")]
        public bool IndividualDataHidden { get; set; }

        /// <summary>The people behind every figure. Never serialised in the summary: served by the See PII people endpoint.</summary>
        [JsonIgnore]
        public List<CopilotSpendPersonRow> People { get; set; } = new List<CopilotSpendPersonRow>();

        /// <summary>
        /// A copy for a reader without See PII: no people, no grouping that names a person, no source's figures in a group
        /// that describe fewer people than the smallest group shown, no environment small enough to stand for one (its name and
        /// amount are combined with the other small ones), no section total or day of the ledger that describes fewer people
        /// than that, and distributions without the named lists or any figure that describes fewer people than the smallest
        /// group shown. A figure withheld for its own sake also takes with it enough others that a total less what is shown
        /// cannot give it back. Summaries are cached and shared between readers, so the cached object is never edited.
        /// </summary>
        public CopilotSpendSummary WithoutIndividualData()
        {
            var copy = (CopilotSpendSummary)MemberwiseClone();
            copy.People = new List<CopilotSpendPersonRow>();
            copy.IndividualDataHidden = true;
            if (Organisation != null && CopilotInvestmentDimensions.NamesPeople(Organisation.Dimension))
            {
                var organisation = (CopilotSpendOrganisation)Organisation.MemberwiseCopy();
                organisation.Groups = new List<CopilotSpendGroupRow>();
                organisation.AllGroups = new List<CopilotSpendGroupRow>();
                organisation.Hidden = true;
                copy.Organisation = organisation;
            }
            else if (Organisation != null)
            {
                // The page's own floor, never below the portal's: in practice both are five.
                copy.Organisation = Organisation.WithoutSmallContributorPopulations(Math.Max(Organisation.MinGroupSize, CopilotSpendCalculator.DefaultMinGroupSize));
            }
            if (Studio != null)
            {
                copy.Studio = Studio.WithoutSmallPopulations(CopilotSpendCalculator.DefaultMinGroupSize);
                copy.Studio.Distribution = Studio.Distribution?.Anonymised(CopilotSpendCalculator.DefaultMinGroupSize);
            }
            if (Balances != null)
            {
                copy.Balances = Balances.Copy();
                copy.Balances.Distribution = Balances.Distribution?.Anonymised(CopilotSpendCalculator.DefaultMinGroupSize);
                copy.Balances.Services = CopilotInvestmentServiceRow.WithoutSmallPopulations(Balances.Services, CopilotSpendCalculator.DefaultMinGroupSize);
                // In a filtered view the total is the people's own; unfiltered, it less the unmatched accounts' credits is.
                if (SmallPopulations.IsSmall(Balances.Contributors, CopilotSpendCalculator.DefaultMinGroupSize))
                {
                    copy.Balances.Credits = null;
                    copy.Balances.CreditsWithheld = true;
                }
                // One to four unmatched accounts' balances are theirs (#844); the total less the groups shown beside it would
                // give them back, so it goes with them.
                if (SmallPopulations.IsSmall(Balances.UnresolvedContributors, CopilotSpendCalculator.DefaultMinGroupSize))
                {
                    copy.Balances.UnresolvedCredits = null;
                    copy.Balances.UnresolvedCreditsWithheld = true;
                    copy.Balances.Credits = null;
                    copy.Balances.CreditsWithheld = true;
                }
                // The pools, which only an unfiltered view has, count the same credits as that total.
                copy.Balances.TenantBalances = CopilotInvestmentTenantBalanceRow.WithoutFewPeoplesUse(
                    Balances.TenantBalances, copy.Balances.CreditsWithheld, CopilotSpendCalculator.DefaultMinGroupSize);
            }
            return copy;
        }

        /// <summary>
        /// A copy carrying one request's filter echoes. Readers who cover the same people share a cached summary, but the
        /// administrator's filter echo withholds people's names from a reader without See PII, so the echoes are attached per
        /// request and never stored on the cached object.
        /// </summary>
        public CopilotSpendSummary WithFilterEchoes(UserFilterEcho userFilter, GlobalFilterEcho globalFilter)
        {
            var copy = (CopilotSpendSummary)MemberwiseClone();
            copy.UserFilter = userFilter;
            copy.GlobalFilter = globalFilter;
            return copy;
        }
    }

    /// <summary>Billed Copilot Studio usage from the daily ledger: a quantity that sums over the period.</summary>
    public sealed class CopilotSpendStudio
    {
        [JsonProperty("importEnabled")]
        public bool ImportEnabled { get; set; }

        [JsonProperty("hasData")]
        public bool HasData { get; set; }

        /// <summary>A stable code when the ledger could not be read; the rest of the report still shows.</summary>
        [JsonProperty("failureCode")]
        public string FailureCode { get; set; }

        [JsonProperty("lastImportUtc")]
        public DateTime? LastImportUtc { get; set; }

        [JsonProperty("lastImportFailed")]
        public bool LastImportFailed { get; set; }

        /// <summary>The ledger's first day, whatever the window.</summary>
        [JsonProperty("earliestDate")]
        public DateTime? EarliestDate { get; set; }

        /// <summary>False when the ledger starts after the window does, so the period's first days have no data, not zero.</summary>
        [JsonProperty("coversWindow")]
        public bool CoversWindow { get; set; }

        /// <summary>The ledger's latest stored day, whatever the window: how far it reaches, not proof every earlier day was imported.</summary>
        [JsonProperty("latestDate")]
        public DateTime? LatestDate { get; set; }

        /// <summary>
        /// True when the ledger's figures are known: it was read and holds rows. Otherwise (the import is off and nothing was
        /// ever imported, or the ledger could not be read) every Studio figure is null - not available - rather than zero.
        /// A ledger whose import has since been switched off but still holds rows is available: its history is real.
        /// </summary>
        [JsonProperty("available")]
        public bool Available { get; set; }

        /// <summary>
        /// The tenant's billed credits in the window, from the per-agent ledger. Null when not available, and in a filtered
        /// view (<see cref="NotAttributableToPeople"/>).
        /// </summary>
        [JsonProperty("credits")]
        public double? Credits { get; set; }

        /// <summary>
        /// True when, for a reader without See PII, every ledger line of the window was withheld by the privacy floor, so
        /// <see cref="Credits"/> describes none of them.
        /// </summary>
        [JsonProperty("creditsWithheld")]
        public bool CreditsWithheld { get; set; }

        /// <summary>
        /// True in a view narrowed to some people: Copilot Studio credits can no longer be attributed to people (Microsoft's
        /// usage reports have no person), so the section has no figures for it rather than a zero.
        /// </summary>
        [JsonProperty("notAttributableToPeople")]
        public bool NotAttributableToPeople { get; set; }

        /// <summary>
        /// True when, for a reader without See PII, the figures leave out ledger lines whose number of people is unknown or
        /// below the minimum - as on the Agent costs page. Every line from Microsoft's usage reports has no number of people.
        /// </summary>
        [JsonProperty("linesWithheld")]
        public bool LinesWithheld { get; set; }

        /// <summary>Always null: the per-agent ledger has no people. Kept so older clients read "not available", not zero.</summary>
        [JsonProperty("people")]
        public int? People { get; set; }

        /// <summary>Always null: there is no per-person ledger to leave unmatched charges.</summary>
        [JsonProperty("unmatchedCredits")]
        public double? UnmatchedCredits { get; set; }

        /// <summary>Every calendar day of the window, in order, each saying whether the ledger recorded charges for it.</summary>
        [JsonProperty("days")]
        public List<CopilotSpendDay> Days { get; set; } = new List<CopilotSpendDay>();

        /// <summary>Billed credits per Power Platform environment, tenant-wide, from the per-agent ledger.</summary>
        [JsonProperty("environments")]
        public List<CopilotSpendEnvironment> Environments { get; set; } = new List<CopilotSpendEnvironment>();

        /// <summary>
        /// Billed credits per agent from the same per-agent ledger, so its total is <see cref="Credits"/>. Null in a filtered
        /// view, which it cannot be narrowed to, and when the ledger was not read.
        /// </summary>
        [JsonProperty("agents")]
        public List<CopilotSpendAgent> Agents { get; set; } = new List<CopilotSpendAgent>();

        /// <summary>The agent ledger's own total for the period; null when <see cref="Agents"/> is.</summary>
        [JsonProperty("agentLedgerCredits")]
        public double? AgentLedgerCredits { get; set; }

        /// <summary>A stable code when the per-day, per-environment and per-agent breakdown could not be read.</summary>
        [JsonProperty("breakdownFailureCode")]
        public string BreakdownFailureCode { get; set; }

        /// <summary>Always null: Copilot Studio credits cannot be spread across people, who are not in the ledger.</summary>
        [JsonProperty("distribution")]
        public CopilotSpendDistribution Distribution { get; set; }

        /// <summary>
        /// A copy whose environments used by fewer than <paramref name="minPeople"/> people are combined into one row, named
        /// by the report rather than by the tenant, with no figures: a developer's own environment would otherwise show one
        /// person's charges under a name that identifies them.
        /// <para>The row is always withheld because nothing here can show the combination is large enough. Each
        /// environment's count is its own distinct people, so someone who used two of them is in both counts: adding them
        /// overstates the combination, and the ledger query keeps no distinct count of it. Every environment folded for being
        /// small is below <paramref name="minPeople"/> on its own, so the largest of them proves nothing either. The count is
        /// stated only when one environment is folded, where it is exact.</para>
        /// <para>The environments add up to the period's total, so that total less the ones shown would be the combined
        /// row's credits: the smallest environment used by at least <paramref name="minPeople"/> people is combined with
        /// small ones that hold anyone, so whatever that difference gives holds at least that many people
        /// (<see cref="SmallPopulations.WithholdOverlappingComplement"/>).</para>
        /// </summary>
        public CopilotSpendStudio WithSmallEnvironmentsCombined(int minPeople)
        {
            var copy = (CopilotSpendStudio)MemberwiseClone();
            var named = Environments.Where(e => e.EmptyKey == null).ToList();
            var fold = named.Select(e => e.People < minPeople).ToArray();
            SmallPopulations.WithholdOverlappingComplement(named.Select(e => e.People ?? 0).ToList(), fold, minPeople);
            var small = named.Where((e, i) => fold[i]).ToList();
            if (small.Count == 0) return copy;
            copy.Environments = Environments.Except(small).ToList();
            copy.Environments.Add(new CopilotSpendEnvironment
            {
                EmptyKey = CopilotSpendGroupKeys.OtherEnvironments,
                Folded = small.Count,
                People = small.Count == 1 ? small[0].People : (int?)null,
                Withheld = true,
            });
            return copy;
        }

        /// <summary>
        /// A copy for a reader without See PII, with the privacy floor of the Agent costs page: every figure is the sum of only
        /// the ledger lines (one agent, environment, billing feature and day) whose number of people is known and at least the
        /// minimum the ledger statements were read with; every other line is left out, and <see cref="LinesWithheld"/> says
        /// so. Microsoft's usage reports give no number of people, so every line they supply is left out. A day, environment
        /// or agent with no line left is withheld (environments combined into one row without figures). Every figure is a sum
        /// of the same shown lines, so no total less the figures shown gives a withheld line back. Never edits this object.
        /// </summary>
        internal CopilotSpendStudio WithoutSmallPopulations(int minPeople)
        {
            var copy = (CopilotSpendStudio)MemberwiseClone();
            if (!Available || NotAttributableToPeople || !Credits.HasValue) return copy;

            copy.LinesWithheld = (Days ?? new List<CopilotSpendDay>()).Any(d => d.WithheldLines > 0)
                || (Environments ?? new List<CopilotSpendEnvironment>()).Any(e => e.WithheldLines > 0)
                || (Agents ?? new List<CopilotSpendAgent>()).Any(a => a.WithheldLines > 0);

            copy.Days = (Days ?? new List<CopilotSpendDay>()).Select(d =>
                d.Status != CopilotSpendDayStatus.Recorded ? d
                : HasShownLines(d.ShownCredits, d.WithheldLines)
                    ? new CopilotSpendDay { Date = d.Date, Status = d.Status, Credits = d.ShownCredits }
                    : new CopilotSpendDay { Date = d.Date, Status = d.Status, Withheld = true }).ToList();

            var environments = Environments ?? new List<CopilotSpendEnvironment>();
            var hidden = environments.Where(e => e.EmptyKey == null && !HasShownLines(e.ShownCredits, e.WithheldLines)).ToList();
            copy.Environments = environments.Except(hidden)
                .Select(e => e.EmptyKey != null ? e : new CopilotSpendEnvironment
                {
                    EnvironmentId = e.EnvironmentId,
                    EnvironmentName = e.EnvironmentName,
                    Credits = e.ShownCredits,
                    Days = e.ShownDays,
                })
                .ToList();
            if (hidden.Count > 0)
            {
                copy.Environments.Add(new CopilotSpendEnvironment
                {
                    EmptyKey = CopilotSpendGroupKeys.OtherEnvironments,
                    Folded = hidden.Count,
                    Withheld = true,
                });
            }

            copy.Agents = Agents?.Where(a => HasShownLines(a.ShownCredits, a.WithheldLines))
                .Select(a => new CopilotSpendAgent { AgentId = a.AgentId, AgentName = a.AgentName, Credits = a.ShownCredits, Days = a.ShownDays })
                .ToList();
            copy.Credits = Math.Round(copy.Days.Where(d => d.Credits.HasValue).Sum(d => d.Credits.Value), 6);
            copy.AgentLedgerCredits = copy.Agents == null ? (double?)null : Math.Round(copy.Agents.Sum(a => a.Credits), 6);
            copy.CreditsWithheld = copy.LinesWithheld && !copy.Days.Any(d => d.Status == CopilotSpendDayStatus.Recorded && !d.Withheld);
            if (copy.CreditsWithheld) copy.Credits = null;
            return copy;
        }

        /// <summary>
        /// Whether a day, environment or agent keeps any line a reader without See PII may be given: some credits shown, or no
        /// line withheld at all. One whose shown lines billed nothing beside withheld ones counts as withheld, which fails closed.
        /// </summary>
        private static bool HasShownLines(double shownCredits, int withheldLines) => shownCredits > 0 || withheldLines == 0;
    }

    /// <summary>The ledger's recording state for one calendar day.</summary>
    public static class CopilotSpendDayStatus
    {
        /// <summary>The ledger holds charges for the day.</summary>
        public const string Recorded = "recorded";

        /// <summary>The day lies within the ledger's stored days but it holds no charges for it, for the people in view.</summary>
        public const string NoneRecorded = "noneRecorded";

        /// <summary>After the ledger's latest stored day (or before its first): not reported yet, which is not zero.</summary>
        public const string NotReported = "notReported";
    }

    public sealed class CopilotSpendDay
    {
        [JsonProperty("date")]
        public DateTime Date { get; set; }

        /// <summary>One of <see cref="CopilotSpendDayStatus"/>.</summary>
        [JsonProperty("status")]
        public string Status { get; set; } = CopilotSpendDayStatus.Recorded;

        /// <summary>Billed credits; null unless <see cref="Status"/> is <c>recorded</c>, or when <see cref="Withheld"/>.</summary>
        [JsonProperty("credits")]
        public double? Credits { get; set; }

        /// <summary>Always null for Copilot Studio days: the per-agent ledger has no people.</summary>
        [JsonProperty("people")]
        public int? People { get; set; }

        /// <summary>
        /// True when, for a reader without See PII, a recorded day's <see cref="Credits"/> are null: every ledger line of the
        /// day was withheld by the privacy floor (see <see cref="CopilotSpendStudio.WithoutSmallPopulations"/>).
        /// </summary>
        [JsonProperty("withheld")]
        public bool Withheld { get; set; }

        /// <summary>Of <see cref="Credits"/>, the lines a reader without See PII may be given. Never serialised.</summary>
        [JsonIgnore]
        public double ShownCredits { get; set; }

        /// <summary>Ledger lines of the day withheld from a reader without See PII. Never serialised.</summary>
        [JsonIgnore]
        public int WithheldLines { get; set; }

        /// <summary>
        /// Copies of the days for a reader without See PII. A day's credits are withheld when one to
        /// <paramref name="minPeople"/> - 1 people were billed on it. The days add up to the period's total, which the reader is
        /// given, and one person can be billed on several days, so no sum of the withheld days' counts shows how many different
        /// people they hold: the smallest day billed to at least <paramref name="minPeople"/> people is withheld with them,
        /// so whatever the total less the days shown gives holds at least that many (<see cref="SmallPopulations.WithholdOverlappingComplement"/>).
        /// The people count of a withheld day stays: it is a count, not anyone's charges. Days are copied, never edited.
        /// </summary>
        internal static List<CopilotSpendDay> WithoutSmallPopulations(List<CopilotSpendDay> days, int minPeople)
        {
            if (days == null) return null;
            var people = days.Select(d => d.Credits.HasValue ? d.People ?? 0 : 0).ToList();
            var withheld = people.Select(p => SmallPopulations.IsSmall(p, minPeople)).ToArray();
            SmallPopulations.WithholdOverlappingComplement(people, withheld, minPeople);
            return days.Select((d, i) => withheld[i] ? new CopilotSpendDay { Date = d.Date, Status = d.Status, People = d.People, Withheld = true } : d).ToList();
        }
    }

    public sealed class CopilotSpendEnvironment
    {
        [JsonProperty("environmentId")]
        public string EnvironmentId { get; set; }

        /// <summary>Null when the environment lookup was unavailable at import, or on a row the report labels itself.</summary>
        [JsonProperty("environmentName")]
        public string EnvironmentName { get; set; }

        /// <summary><c>otherEnvironments</c> on the row that combines environments too small to show on their own.</summary>
        [JsonProperty("emptyKey")]
        public string EmptyKey { get; set; }

        /// <summary>How many environments the combined row holds.</summary>
        [JsonProperty("folded")]
        public int Folded { get; set; }

        /// <summary>True on the combined row, which is never shown with figures: its credits and days are null (see <see cref="CopilotSpendStudio.WithSmallEnvironmentsCombined"/>).</summary>
        [JsonProperty("withheld")]
        public bool Withheld { get; set; }

        [JsonProperty("credits")]
        public double? Credits { get; set; }

        /// <summary>Always null: the per-agent ledger has no people.</summary>
        [JsonProperty("people")]
        public int? People { get; set; }

        [JsonProperty("days")]
        public int? Days { get; set; }

        /// <summary>Of <see cref="Credits"/>, the lines a reader without See PII may be given. Never serialised.</summary>
        [JsonIgnore]
        public double ShownCredits { get; set; }

        /// <summary>Ledger lines withheld from a reader without See PII. Never serialised.</summary>
        [JsonIgnore]
        public int WithheldLines { get; set; }

        /// <summary>Days with a line a reader without See PII may be given. Never serialised.</summary>
        [JsonIgnore]
        public int ShownDays { get; set; }
    }

    /// <summary>One agent's billed credits in the per-agent ledger. No people count: that ledger is not kept per person.</summary>
    public sealed class CopilotSpendAgent
    {
        [JsonProperty("agentId")]
        public string AgentId { get; set; }

        [JsonProperty("agentName")]
        public string AgentName { get; set; }

        [JsonProperty("credits")]
        public double Credits { get; set; }

        [JsonProperty("days")]
        public int Days { get; set; }

        /// <summary>Of <see cref="Credits"/>, the lines a reader without See PII may be given. Never serialised.</summary>
        [JsonIgnore]
        public double ShownCredits { get; set; }

        /// <summary>Ledger lines withheld from a reader without See PII. Never serialised.</summary>
        [JsonIgnore]
        public int WithheldLines { get; set; }

        /// <summary>Days with a line a reader without See PII may be given. Never serialised.</summary>
        [JsonIgnore]
        public int ShownDays { get; set; }
    }

    /// <summary>The latest preview Copilot credit balance of each person: readings on a date, not a period's spend.</summary>
    public sealed class CopilotSpendBalances
    {
        /// <summary>False when the preview tables do not exist yet (database not upgraded).</summary>
        [JsonProperty("tablesPresent")]
        public bool TablesPresent { get; set; }

        [JsonProperty("collectionEnabled")]
        public bool CollectionEnabled { get; set; }

        [JsonProperty("hasData")]
        public bool HasData { get; set; }

        [JsonProperty("failureCode")]
        public string FailureCode { get; set; }

        /// <summary>The newest sweep date in the window: each person's latest reading is taken from the few days up to it.</summary>
        [JsonProperty("snapshotDate")]
        public DateTime? SnapshotDate { get; set; }

        /// <summary>
        /// True when the newest reading is older than the selected period's first day (the collector stopped, say): it is
        /// still each person's latest reading, but it says nothing about consumption in this period.
        /// </summary>
        [JsonProperty("snapshotBeforeWindow")]
        public bool SnapshotBeforeWindow { get; set; }

        /// <summary>True when readings were found; otherwise every balance figure is null - not available - rather than zero.</summary>
        [JsonProperty("available")]
        public bool Available { get; set; }

        [JsonProperty("snapshotBandFrom")]
        public DateTime? SnapshotBandFrom { get; set; }

        [JsonProperty("firstObservationDate")]
        public DateTime? FirstObservationDate { get; set; }

        /// <summary><c>verified</c>, <c>unverified</c> or <c>mixed</c>: whether the source said which period a balance covers.</summary>
        [JsonProperty("periodStatus")]
        public string PeriodStatus { get; set; }

        /// <summary>The oldest and newest time the source last changed a reading in view: its freshness, not a billing period.</summary>
        [JsonProperty("oldestFreshness")]
        public DateTimeOffset? OldestFreshness { get; set; }

        [JsonProperty("newestFreshness")]
        public DateTimeOffset? NewestFreshness { get; set; }

        /// <summary>Latest balances, in credits, of the people in view; unfiltered, also the accounts no user matched. Null when not available.</summary>
        [JsonProperty("credits")]
        public double? Credits { get; set; }

        /// <summary>
        /// True when, for a reader without See PII, <see cref="Credits"/> is null because fewer than the minimum number of
        /// people in view have a reading other than zero: it would be their own (with the unmatched accounts', stated beside it).
        /// </summary>
        [JsonProperty("creditsWithheld")]
        public bool CreditsWithheld { get; set; }

        /// <summary>People in view whose latest reading is other than zero, adjustments below zero included: who <see cref="Credits"/> describes.</summary>
        [JsonIgnore]
        internal int Contributors { get; set; }

        /// <summary>People in view with a latest reading at all, zero or not.</summary>
        [JsonProperty("observedPeople")]
        public int ObservedPeople { get; set; }

        [JsonProperty("consumingPeople")]
        public int ConsumingPeople { get; set; }

        /// <summary>Readings with a category the source could not evaluate, or from a sweep that did not complete.</summary>
        [JsonProperty("partialPeople")]
        public int PartialPeople { get; set; }

        /// <summary>People with a category whose amount the source did not report - unknown, not zero.</summary>
        [JsonProperty("unknownAmountPeople")]
        public int UnknownAmountPeople { get; set; }

        /// <summary>People with a category reported in a unit other than Copilot credits, which the credit totals leave out.</summary>
        [JsonProperty("otherUnitPeople")]
        public int OtherUnitPeople { get; set; }

        [JsonProperty("limitExhaustedPeople")]
        public int LimitExhaustedPeople { get; set; }

        [JsonProperty("notEntitledPeople")]
        public int NotEntitledPeople { get; set; }

        /// <summary>Directory accounts with a reading that no imported user matches. Null in a filtered view.</summary>
        [JsonProperty("unresolvedAccounts")]
        public int? UnresolvedAccounts { get; set; }

        /// <summary>The unmatched accounts' latest balances. Null in a filtered view, or when <see cref="UnresolvedCreditsWithheld"/>.</summary>
        [JsonProperty("unresolvedCredits")]
        public double? UnresolvedCredits { get; set; }

        /// <summary>
        /// True when, for a reader without See PII, <see cref="UnresolvedCredits"/> is null because one to four unmatched
        /// accounts have a reading other than zero: it would be their own (#844). <see cref="Credits"/> adds them to the people's
        /// balances, which the groups beside it add up, so it is withheld with them.
        /// </summary>
        [JsonProperty("unresolvedCreditsWithheld")]
        public bool UnresolvedCreditsWithheld { get; set; }

        /// <summary>Unmatched accounts whose latest reading is other than zero: who <see cref="UnresolvedCredits"/> describes.</summary>
        [JsonIgnore]
        internal int UnresolvedContributors { get; set; }

        [JsonProperty("sweepsInWindow")]
        public int SweepsInWindow { get; set; }

        [JsonProperty("completedSweepsInWindow")]
        public int CompletedSweepsInWindow { get; set; }

        [JsonProperty("services")]
        public List<CopilotInvestmentServiceRow> Services { get; set; } = new List<CopilotInvestmentServiceRow>();

        /// <summary>Tenant-wide spending policies. Empty in a filtered view, which they do not describe.</summary>
        [JsonProperty("policies")]
        public List<CopilotInvestmentPolicyRow> Policies { get; set; } = new List<CopilotInvestmentPolicyRow>();

        /// <summary>Tenant-wide pool balances. Empty in a filtered view: a tenant total would describe people outside it.</summary>
        [JsonProperty("tenantBalances")]
        public List<CopilotInvestmentTenantBalanceRow> TenantBalances { get; set; } = new List<CopilotInvestmentTenantBalanceRow>();

        /// <summary>
        /// How the latest balances of the people in view are spread across those whose balance is above zero. Null when no
        /// reading is available. Accounts no imported user matched are not in it.
        /// </summary>
        [JsonProperty("distribution")]
        public CopilotSpendDistribution Distribution { get; set; }

        internal CopilotSpendBalances Copy() => (CopilotSpendBalances)MemberwiseClone();
    }

    public sealed class CopilotSpendOrganisation
    {
        [JsonProperty("dimension")]
        public string Dimension { get; set; }

        [JsonProperty("dimensionName")]
        public string DimensionName { get; set; }

        /// <summary>
        /// The smallest group shown on its own: 5 for a grouping any reader may see, so no group's figures describe fewer
        /// people; 1 for a grouping that names people (manager), which only a reader with See PII is served anyway.
        /// </summary>
        [JsonProperty("minGroupSize")]
        public int MinGroupSize { get; set; }

        /// <summary>Groups below <see cref="MinGroupSize"/>, combined into the <c>otherSmallGroups</c> row.</summary>
        [JsonProperty("foldedGroups")]
        public int FoldedGroups { get; set; }

        /// <summary>
        /// Groups beyond the most the page lists, combined into the <c>moreGroups</c> row. They are not small: the Excel
        /// export lists every one of them.
        /// </summary>
        [JsonProperty("moreGroups")]
        public int MoreGroups { get; set; }

        /// <summary>
        /// A stable code when the people cannot be grouped at all (<see cref="CopilotSpendGroupingUnavailable"/>): no
        /// directory, or a dimension the directory does not hold. Groups are then empty rather than all "not set".
        /// </summary>
        [JsonProperty("unavailableCode")]
        public string UnavailableCode { get; set; }

        /// <summary>True when the grouping names people and the reader may not see them.</summary>
        [JsonProperty("hidden")]
        public bool Hidden { get; set; }

        /// <summary>The groups the page lists: the largest, then the combined rows.</summary>
        [JsonProperty("groups")]
        public List<CopilotSpendGroupRow> Groups { get; set; } = new List<CopilotSpendGroupRow>();

        /// <summary>Every group, with only the small ones combined: what the Excel export lists. Not sent to the page.</summary>
        [JsonIgnore]
        public List<CopilotSpendGroupRow> AllGroups { get; set; } = new List<CopilotSpendGroupRow>();

        internal object MemberwiseCopy() => MemberwiseClone();

        /// <summary>
        /// A copy for a reader without See PII in which no source's figures in a row describe between one and
        /// <paramref name="minPeople"/> - 1 people. A group can have enough people while only one or two of them were billed
        /// for Copilot Studio, or hold a consumed-credit reading: that source's people, credits and share in the row would then
        /// be theirs (#791 did the same for the investment report). Each source is judged on its own, so a department with
        /// many readings and one Studio maker still shows its readings: the Studio figures are withheld (<see
        /// cref="CopilotSpendGroupRow.StudioWithheld"/>), the readings are not. Rows are copied, never edited: the cached
        /// organisation is the one a reader with See PII is given.
        /// </summary>
        /// <remarks>
        /// Decisions are made once per group, on the export's list (<see cref="AllGroups"/>), so the page and the workbook
        /// withhold the same groups. Every person is in exactly one group and the groups add up to totals the reader is given
        /// (through each row's share, if nothing else), so withholding one group alone would not hide it: the total less the
        /// groups shown is that group. Each source's figures are therefore withheld in further groups, the fewest such people
        /// first, until the withheld groups together hold no one or at least <paramref name="minPeople"/> of the people
        /// behind that source's figures (<see cref="SmallPopulations.WithholdComplements"/>). The page's combined row of the
        /// groups beyond its top ones (<c>moreGroups</c>) is the sum of rows the export lists one by one, so a source withheld
        /// in any of them is withheld in it too: otherwise the combined row less the ones shown would give the withheld one back.
        /// </remarks>
        internal CopilotSpendOrganisation WithoutSmallContributorPopulations(int minPeople)
        {
            var copy = (CopilotSpendOrganisation)MemberwiseClone();
            var studio = AllGroups.Select(g => g.Withheld || SmallPopulations.IsSmall(g.StudioContributors, minPeople)).ToArray();
            var balances = AllGroups.Select(g => g.Withheld || SmallPopulations.IsSmall(g.BalanceContributors, minPeople)
                || SmallPopulations.IsSmall(g.UnknownAmountContributors, minPeople)).ToArray();
            SmallPopulations.WithholdComplements(AllGroups.Select(g => new[] { g.StudioContributors }).ToList(), studio, minPeople);
            SmallPopulations.WithholdComplements(AllGroups.Select(g => new[] { g.BalanceContributors, g.UnknownAmountContributors }).ToList(), balances, minPeople);

            var trimmed = new Dictionary<CopilotSpendGroupRow, CopilotSpendGroupRow>();
            for (var i = 0; i < AllGroups.Count; i++) trimmed[AllGroups[i]] = Withhold(AllGroups[i], studio[i], balances[i]);
            copy.AllGroups = AllGroups.Select(g => trimmed[g]).ToList();

            var onPage = new HashSet<CopilotSpendGroupRow>(Groups);
            var beyondPage = Enumerable.Range(0, AllGroups.Count).Where(i => !onPage.Contains(AllGroups[i])).ToList();
            var moreStudio = beyondPage.Any(i => studio[i]);
            var moreBalances = beyondPage.Any(i => balances[i]);
            copy.Groups = Groups.Select(g => trimmed.TryGetValue(g, out var row) ? row : Withhold(g, moreStudio, moreBalances)).ToList();
            return copy;
        }

        private static CopilotSpendGroupRow Withhold(CopilotSpendGroupRow row, bool studio, bool balances)
        {
            // A row withheld whole already carries no figures; one with nothing to withhold is shared as it is.
            if (row.Withheld || (!studio && !balances)) return row;
            var copy = row.Copy();
            if (studio)
            {
                copy.StudioWithheld = true;
                copy.StudioPeople = null;
                copy.StudioCredits = null;
                copy.ShareOfStudio = null;
            }
            if (balances)
            {
                copy.BalancesWithheld = true;
                copy.BalancePeople = null;
                copy.BalanceCredits = null;
                copy.ShareOfBalances = null;
                copy.UnknownAmountPeople = null;
            }
            return copy;
        }
    }

    /// <summary>
    /// One group's consumption. A source that is not available leaves its figures null - not zero - and a combined row too
    /// small to show is <see cref="Withheld"/>, with its figures null.
    /// </summary>
    public sealed class CopilotSpendGroupRow
    {
        /// <summary>The tenant's own value (a department name, say). Null for a row the report labels itself.</summary>
        [JsonProperty("label")]
        public string Label { get; set; }

        /// <summary><c>notSet</c>, <c>otherSmallGroups</c> or <c>moreGroups</c> when <see cref="Label"/> is null.</summary>
        [JsonProperty("emptyKey")]
        public string EmptyKey { get; set; }

        /// <summary>How many groups a combined row holds.</summary>
        [JsonProperty("folded")]
        public int Folded { get; set; }

        /// <summary>True when a combined row still has fewer people than the smallest group shown: its figures are null.</summary>
        [JsonProperty("withheld")]
        public bool Withheld { get; set; }

        [JsonProperty("people")]
        public int People { get; set; }

        /// <summary>Always null: Copilot Studio credits can no longer be attributed to people (Microsoft's usage reports bill per agent).</summary>
        [JsonProperty("studioPeople")]
        public int? StudioPeople { get; set; }

        /// <summary>Always null: Copilot Studio credits can no longer be attributed to people (Microsoft's usage reports bill per agent).</summary>
        [JsonProperty("studioCredits")]
        public double? StudioCredits { get; set; }

        /// <summary>Always null: Copilot Studio credits can no longer be attributed to people (Microsoft's usage reports bill per agent).</summary>
        [JsonProperty("shareOfStudio")]
        public double? ShareOfStudio { get; set; }

        [JsonProperty("balancePeople")]
        public int? BalancePeople { get; set; }

        [JsonProperty("balanceCredits")]
        public double? BalanceCredits { get; set; }

        [JsonProperty("shareOfBalances")]
        public double? ShareOfBalances { get; set; }

        [JsonProperty("unknownAmountPeople")]
        public int? UnknownAmountPeople { get; set; }

        /// <summary>
        /// Always false now that no group has Copilot Studio figures (they can no longer be attributed to people). Kept so
        /// older clients still read the row.
        /// </summary>
        [JsonProperty("studioWithheld")]
        public bool StudioWithheld { get; set; }

        /// <summary>As <see cref="StudioWithheld"/>, for the consumed-credit figures and the count of unknown amounts.</summary>
        [JsonProperty("balancesWithheld")]
        public bool BalancesWithheld { get; set; }

        /// <summary>People in the row with a Studio amount other than zero: who its Studio figures describe. Kept on a withheld row too.</summary>
        [JsonIgnore]
        internal int StudioContributors { get; set; }

        /// <summary>People in the row with a consumed-credit amount other than zero, adjustments below zero included.</summary>
        [JsonIgnore]
        internal int BalanceContributors { get; set; }

        /// <summary>People in the row with an amount the source did not state: who <see cref="UnknownAmountPeople"/> counts.</summary>
        [JsonIgnore]
        internal int UnknownAmountContributors { get; set; }

        internal CopilotSpendGroupRow Copy() => (CopilotSpendGroupRow)MemberwiseClone();
    }

    /// <summary>Why the people cannot be grouped.</summary>
    public static class CopilotSpendGroupingUnavailable
    {
        /// <summary>The user directory could not be read, so nobody's department, manager or other value is known.</summary>
        public const string Directory = "directoryUnavailable";

        /// <summary>The directory does not hold this dimension (a custom organisation type since removed, say).</summary>
        public const string Dimension = "dimensionUnknown";
    }

    /// <summary>Labels of the rows the report names itself.</summary>
    public static class CopilotSpendGroupKeys
    {
        /// <summary>Groups beyond the most the page lists. Not small: listed one by one in the Excel export.</summary>
        public const string MoreGroups = "moreGroups";

        /// <summary>Environments used by too few people to show on their own to a reader without See PII.</summary>
        public const string OtherEnvironments = "otherEnvironments";
    }

    /// <summary>One person's consumption: their latest Copilot credit balance. Copilot Studio credits name no person any more.</summary>
    public sealed class CopilotSpendPersonRow
    {
        [JsonProperty("userId")]
        public int UserId { get; set; }

        [JsonProperty("userPrincipalName")]
        public string UserPrincipalName { get; set; }

        [JsonProperty("department")]
        public string Department { get; set; }

        [JsonProperty("jobTitle")]
        public string JobTitle { get; set; }

        [JsonProperty("company")]
        public string Company { get; set; }

        [JsonProperty("country")]
        public string Country { get; set; }

        [JsonProperty("manager")]
        public string Manager { get; set; }

        /// <summary>Always null: Copilot Studio credits can no longer be attributed to people (Microsoft's usage reports bill per agent).</summary>
        [JsonProperty("studioCredits")]
        public double? StudioCredits { get; set; }

        /// <summary>Always null: Copilot Studio credits can no longer be attributed to people (Microsoft's usage reports bill per agent).</summary>
        [JsonProperty("studioDays")]
        public int? StudioDays { get; set; }

        /// <summary>Null when the person has no reading, or no category in Copilot credits: absent, not zero.</summary>
        [JsonProperty("balanceCredits")]
        public double? BalanceCredits { get; set; }

        [JsonProperty("balanceDate")]
        public DateTime? BalanceDate { get; set; }

        [JsonProperty("balancePartial")]
        public bool BalancePartial { get; set; }

        [JsonProperty("unknownAmounts")]
        public bool UnknownAmounts { get; set; }

        [JsonProperty("otherUnits")]
        public bool OtherUnits { get; set; }

        [JsonProperty("limitExhausted")]
        public bool LimitExhausted { get; set; }

        [JsonProperty("notEntitled")]
        public bool NotEntitled { get; set; }

        [JsonIgnore]
        public Guid? CreditObjectId { get; set; }
    }

    public sealed class CopilotSpendPeoplePage
    {
        [JsonProperty("total")]
        public int Total { get; set; }

        [JsonProperty("rows")]
        public List<CopilotSpendPersonRow> Rows { get; set; } = new List<CopilotSpendPersonRow>();
    }

    /// <summary>
    /// One person's drill-down: where they stand among the people in view, their balance by category and over time, their
    /// billed Studio use by day and by environment, and what they used Copilot for - never the text of a prompt.
    /// </summary>
    public sealed class CopilotSpendPersonDetail
    {
        [JsonProperty("person")]
        public CopilotSpendPersonRow Person { get; set; }

        [JsonProperty("ranks")]
        public CopilotSpendPersonRanks Ranks { get; set; } = new CopilotSpendPersonRanks();

        [JsonProperty("services")]
        public List<CopilotInvestmentPersonService> Services { get; set; } = new List<CopilotInvestmentPersonService>();

        [JsonProperty("balances")]
        public List<PersonBalancePoint> Balances { get; set; } = new List<PersonBalancePoint>();

        /// <summary>Always empty: Copilot Studio credits can no longer be attributed to people (Microsoft's usage reports bill per agent).</summary>
        [JsonProperty("studioEnvironments")]
        public List<CopilotInvestmentStudioEnvironment> StudioEnvironments { get; set; } = new List<CopilotInvestmentStudioEnvironment>();

        /// <summary>Always null: Copilot Studio credits can no longer be attributed to people (Microsoft's usage reports bill per agent).</summary>
        [JsonProperty("studioDays")]
        public List<CopilotSpendDay> StudioDays { get; set; }

        [JsonProperty("usage")]
        public CopilotSpendPersonUsage Usage { get; set; } = new CopilotSpendPersonUsage();

        /// <summary>
        /// <see cref="CopilotSpendErrorCodes.PersonUsageUnavailable"/> when the person's prompts, Studio days and resources
        /// could not be read. The rest of the drill-down still shows, and those parts read as not available, never as zero.
        /// </summary>
        [JsonProperty("usageFailureCode")]
        public string UsageFailureCode { get; set; }
    }

    /// <summary>
    /// Where one person stands among the people in view, for each source on its own: 1 is the largest consumer, people with
    /// the same amount share a rank, and a share is of the credits matched to people in view. Null for a source the person
    /// consumed nothing from, or that is not available.
    /// </summary>
    public sealed class CopilotSpendPersonRanks
    {
        /// <summary>Always null: Copilot Studio credits can no longer be attributed to people (Microsoft's usage reports bill per agent).</summary>
        [JsonProperty("studioRank")]
        public int? StudioRank { get; set; }

        /// <summary>Always null: Copilot Studio credits can no longer be attributed to people (Microsoft's usage reports bill per agent).</summary>
        [JsonProperty("studioConsumers")]
        public int? StudioConsumers { get; set; }

        /// <summary>Always null: Copilot Studio credits can no longer be attributed to people (Microsoft's usage reports bill per agent).</summary>
        [JsonProperty("studioShare")]
        public double? StudioShare { get; set; }

        [JsonProperty("balanceRank")]
        public int? BalanceRank { get; set; }

        /// <summary>People in view with a latest balance above zero. Null when no reading is available.</summary>
        [JsonProperty("balanceConsumers")]
        public int? BalanceConsumers { get; set; }

        [JsonProperty("balanceShare")]
        public double? BalanceShare { get; set; }
    }

    /// <summary>
    /// What one person used Copilot for in the period: the activity behind their spend. Counts, apps, agents, classified goals
    /// and key phrases - never the text of a prompt or a response, which the product does not store. A part this deployment
    /// cannot assess has its flag false and reads as not available, never as zero.
    /// </summary>
    public sealed class CopilotSpendPersonUsage
    {
        /// <summary>False when the Copilot audit tables are not available, so no turn figure is known.</summary>
        [JsonProperty("turnsAssessed")]
        public bool TurnsAssessed { get; set; }

        /// <summary>Copilot turns in the period, each counted once however many audit records it has.</summary>
        [JsonProperty("turns")]
        public long Turns { get; set; }

        /// <summary>Of <see cref="Turns"/>, those with Microsoft 365 Copilot itself, with no agent.</summary>
        [JsonProperty("noAgentTurns")]
        public long NoAgentTurns { get; set; }

        /// <summary>Of <see cref="Turns"/>, those with an agent other than Copilot Cowork, outside Copilot Studio's test pane.</summary>
        [JsonProperty("agentTurns")]
        public long AgentTurns { get; set; }

        [JsonProperty("coworkTurns")]
        public long CoworkTurns { get; set; }

        /// <summary>Of <see cref="Turns"/>, those in Copilot Studio's test pane: a maker trying out an agent they are building.</summary>
        [JsonProperty("makerTestTurns")]
        public long MakerTestTurns { get; set; }

        [JsonProperty("activeDays")]
        public int ActiveDays { get; set; }

        /// <summary>
        /// The importer's own credit estimate over these turns. An estimate, never a bill: it prices customer-built
        /// custom-engine agents only, and it is never added to billed credits or balances. Null when no turn carries one.
        /// </summary>
        [JsonProperty("estimateCredits")]
        public double? EstimateCredits { get; set; }

        /// <summary>Of <see cref="Turns"/>, those the estimate priced above zero.</summary>
        [JsonProperty("pricedTurns")]
        public long PricedTurns { get; set; }

        /// <summary>Every calendar day of the period, so a quiet day keeps its place on the axis. Empty when turns are not assessed.</summary>
        [JsonProperty("days")]
        public List<CopilotSpendUsageDay> Days { get; set; } = new List<CopilotSpendUsageDay>();

        /// <summary>Turns by the app Copilot was used in, as the audit log names it.</summary>
        [JsonProperty("apps")]
        public List<CopilotSpendAppUse> Apps { get; set; } = new List<CopilotSpendAppUse>();

        /// <summary>The agents the person used, the most estimated credits first, then the most turns.</summary>
        [JsonProperty("agents")]
        public List<CopilotSpendPersonAgent> Agents { get; set; } = new List<CopilotSpendPersonAgent>();

        /// <summary>False when the interaction history was not imported, so nothing below is known.</summary>
        [JsonProperty("promptsAssessed")]
        public bool PromptsAssessed { get; set; }

        /// <summary>The person's prompts in the period. Null when not assessed.</summary>
        [JsonProperty("prompts")]
        public CopilotSpendPromptTotals Prompts { get; set; }

        /// <summary>Prompts by the app they were written in, as the interaction history names it.</summary>
        [JsonProperty("promptApps")]
        public List<CopilotSpendAppUse> PromptApps { get; set; } = new List<CopilotSpendAppUse>();

        /// <summary>False when prompt classification has never run, so no goal is known.</summary>
        [JsonProperty("categoriesAssessed")]
        public bool CategoriesAssessed { get; set; }

        /// <summary>Classified prompts by goal, the most first; a goal renamed between taxonomy versions is one row.</summary>
        [JsonProperty("categories")]
        public List<CopilotSpendPersonCategory> Categories { get; set; } = new List<CopilotSpendPersonCategory>();

        /// <summary>Prompts the classifier could not place in any goal.</summary>
        [JsonProperty("notClassifiedPrompts")]
        public long NotClassifiedPrompts { get; set; }

        /// <summary>False when key phrase extraction has never run, so no phrase is known.</summary>
        [JsonProperty("phrasesAssessed")]
        public bool PhrasesAssessed { get; set; }

        /// <summary>The key phrases found most often in the person's prompts.</summary>
        [JsonProperty("phrases")]
        public List<CopilotSpendPhrase> Phrases { get; set; } = new List<CopilotSpendPhrase>();

        /// <summary>The person's latest prompts, newest first: when, where, what kind and how much was attached - never the text.</summary>
        [JsonProperty("recent")]
        public List<CopilotSpendRecentPrompt> Recent { get; set; } = new List<CopilotSpendRecentPrompt>();

        [JsonProperty("resourcesAssessed")]
        public bool ResourcesAssessed { get; set; }

        /// <summary>How the audit log typed what Copilot referenced for the person: files, sites, web searches and so on.</summary>
        [JsonProperty("resourceTypes")]
        public List<AdoptionResourceTypeRow> ResourceTypes { get; set; } = new List<AdoptionResourceTypeRow>();
    }

    public sealed class CopilotSpendUsageDay
    {
        [JsonProperty("date")]
        public DateTime Date { get; set; }

        [JsonProperty("turns")]
        public long Turns { get; set; }

        /// <summary>Of <see cref="Turns"/>, those with any agent: an agent, Copilot Cowork or a Copilot Studio test.</summary>
        [JsonProperty("agentTurns")]
        public long AgentTurns { get; set; }
    }

    /// <summary>Use of one app: turns, or prompts, and on how many days. The app is named as the source names it.</summary>
    public sealed class CopilotSpendAppUse
    {
        [JsonProperty("app")]
        public string App { get; set; }

        [JsonProperty("count")]
        public long Count { get; set; }

        [JsonProperty("days")]
        public int Days { get; set; }
    }

    /// <summary>One agent a person used, with the importer's estimate for those turns: an estimate, never a bill.</summary>
    public sealed class CopilotSpendPersonAgent
    {
        [JsonIgnore]
        public int Id { get; set; }

        /// <summary>The agent's id as the audit log reported it; null when the agent is no longer stored.</summary>
        [JsonProperty("agentId")]
        public string AgentId { get; set; }

        /// <summary>The agent's name as the tenant set it; null when not known.</summary>
        [JsonProperty("name")]
        public string Name { get; set; }

        /// <summary>One of <see cref="CopilotSpendAgentKindKeys"/>.</summary>
        [JsonProperty("kindKey")]
        public string KindKey { get; set; } = CopilotSpendAgentKindKeys.Unknown;

        /// <summary>One of <see cref="CopilotAgentOriginKeys"/>.</summary>
        [JsonProperty("originKey")]
        public string OriginKey { get; set; } = CopilotAgentOriginKeys.Unknown;

        [JsonProperty("cowork")]
        public bool Cowork { get; set; }

        [JsonProperty("turns")]
        public long Turns { get; set; }

        /// <summary>Of <see cref="Turns"/>, those in Copilot Studio's test pane.</summary>
        [JsonProperty("testTurns")]
        public long TestTurns { get; set; }

        [JsonProperty("estimateCredits")]
        public double? EstimateCredits { get; set; }

        [JsonProperty("pricedTurns")]
        public long PricedTurns { get; set; }

        [JsonProperty("days")]
        public int Days { get; set; }

        [JsonProperty("lastDate")]
        public DateTime? LastDate { get; set; }
    }

    /// <summary>
    /// The stable keys the drill-down sends for <see cref="CopilotAgentKind"/>. The portal maps each to translated text, so
    /// these are a contract with the SPA: never rename one.
    /// </summary>
    public static class CopilotSpendAgentKindKeys
    {
        public const string CustomEngine = "customEngine";
        public const string Declarative = "declarative";
        public const string Unknown = "unknown";

        public static string For(CopilotAgentKind kind)
        {
            switch (kind)
            {
                case CopilotAgentKind.CustomEngine: return CustomEngine;
                case CopilotAgentKind.Declarative: return Declarative;
                default: return Unknown;
            }
        }
    }

    /// <summary>One classified goal of a person's prompts, named from the taxonomy that classified most of them.</summary>
    public sealed class CopilotSpendPersonCategory
    {
        [JsonProperty("categoryId")]
        public string CategoryId { get; set; }

        /// <summary>The name the taxonomy gave the goal; null when its taxonomy could not be read.</summary>
        [JsonProperty("name")]
        public string Name { get; set; }

        /// <summary>The portal's translation key for a built-in goal; null for one the tenant named or renamed.</summary>
        [JsonProperty("nameKey")]
        public string NameKey { get; set; }

        [JsonProperty("humanMode")]
        public string HumanMode { get; set; }

        [JsonProperty("prompts")]
        public long Prompts { get; set; }

        [JsonProperty("lastUtc")]
        public DateTime? LastUtc { get; set; }
    }

    /// <summary>One person's prompts in the period: how many, how long and what they carried. Counts only.</summary>
    public sealed class CopilotSpendPromptTotals
    {
        [JsonProperty("prompts")]
        public long Prompts { get; set; }

        [JsonProperty("conversations")]
        public int Conversations { get; set; }

        [JsonProperty("days")]
        public int Days { get; set; }

        [JsonProperty("averageWords")]
        public double? AverageWords { get; set; }

        [JsonProperty("withAttachments")]
        public int WithAttachments { get; set; }

        [JsonProperty("withLinks")]
        public int WithLinks { get; set; }

        [JsonProperty("withMentions")]
        public int WithMentions { get; set; }

        [JsonProperty("withContext")]
        public int WithContext { get; set; }

        [JsonProperty("firstUtc")]
        public DateTime? FirstUtc { get; set; }

        [JsonProperty("lastUtc")]
        public DateTime? LastUtc { get; set; }
    }

    /// <summary>A key phrase Azure AI Language found in a person's prompts, as it found it: tenant text, never translated.</summary>
    public sealed class CopilotSpendPhrase
    {
        [JsonProperty("phrase")]
        public string Phrase { get; set; }

        [JsonProperty("prompts")]
        public long Prompts { get; set; }

        [JsonProperty("lastUtc")]
        public DateTime? LastUtc { get; set; }
    }

    /// <summary>One of a person's latest prompts: when, in which app, its goal and key phrases, and what it carried. Never its text.</summary>
    public sealed class CopilotSpendRecentPrompt
    {
        [JsonIgnore]
        public long InteractionId { get; set; }

        [JsonProperty("createdUtc")]
        public DateTime CreatedUtc { get; set; }

        /// <summary>The app the prompt was written in, as the interaction history names it.</summary>
        [JsonProperty("appClass")]
        public string AppClass { get; set; }

        [JsonProperty("words")]
        public int Words { get; set; }

        [JsonProperty("attachments")]
        public int Attachments { get; set; }

        [JsonProperty("links")]
        public int Links { get; set; }

        [JsonProperty("mentions")]
        public int Mentions { get; set; }

        [JsonProperty("context")]
        public int Context { get; set; }

        /// <summary>The classified goal; null when the prompt has not been classified.</summary>
        [JsonProperty("categoryId")]
        public string CategoryId { get; set; }

        [JsonIgnore]
        public string TaxonomyVersion { get; set; }

        [JsonProperty("categoryName")]
        public string CategoryName { get; set; }

        [JsonProperty("categoryNameKey")]
        public string CategoryNameKey { get; set; }

        /// <summary>Up to <see cref="SqlCopilotSpendFactsSource.PhrasesPerPrompt"/> of the prompt's key phrases.</summary>
        [JsonProperty("phrases")]
        public List<string> Phrases { get; set; } = new List<string>();
    }

    /// <summary>
    /// How one source's credits are spread across the people in view who consumed any: how concentrated the spend is, who
    /// spends the most and the least, and how many people sit at each level. Built from the person rows, so credits no
    /// imported user matched are not in it.
    /// </summary>
    /// <remarks>
    /// A reader without See PII is sent <see cref="Anonymised"/>: no named list, no smallest or largest amount, and no
    /// figure that could be narrowed to fewer than <see cref="MinPeople"/> people, whether on its own or by subtracting
    /// one share of the total from another.
    /// </remarks>
    public sealed class CopilotSpendDistribution
    {
        public const double Top10Fraction = 0.1;
        public const double Top20Fraction = 0.2;

        /// <summary>People with an amount above zero: everyone below is about them.</summary>
        [JsonProperty("consumers")]
        public int Consumers { get; set; }

        /// <summary>The fewest people any figure describes to a reader without See PII.</summary>
        [JsonProperty("minPeople")]
        public int MinPeople { get; set; }

        /// <summary>Balances only: people in view whose latest reading is zero. Null for the Studio ledger, which records only charges.</summary>
        [JsonProperty("zeroPeople")]
        public int? ZeroPeople { get; set; }

        [JsonProperty("total")]
        public double? Total { get; set; }

        [JsonProperty("median")]
        public double? Median { get; set; }

        [JsonProperty("mean")]
        public double? Mean { get; set; }

        /// <summary>The nearest-rank 90th percentile: nine in ten consumers are at or below it.</summary>
        [JsonProperty("p90")]
        public double? P90 { get; set; }

        [JsonProperty("min")]
        public double? Min { get; set; }

        [JsonProperty("max")]
        public double? Max { get; set; }

        /// <summary>0 when everyone consumed the same; towards 1 when a few consumed nearly everything.</summary>
        [JsonProperty("gini")]
        public double? Gini { get; set; }

        /// <summary>The share of the total consumed by the tenth of consumers with the largest amounts (at least one person).</summary>
        [JsonProperty("top10Share")]
        public double? Top10Share { get; set; }

        [JsonProperty("top20Share")]
        public double? Top20Share { get; set; }

        /// <summary>The fewest people, the largest first, whose amounts make up at least half the total.</summary>
        [JsonProperty("peopleForHalf")]
        public int? PeopleForHalf { get; set; }

        /// <summary>True when <see cref="PeopleForHalf"/> is withheld because it is below <see cref="MinPeople"/>.</summary>
        [JsonProperty("halfFromFewerThanMin")]
        public bool HalfFromFewerThanMin { get; set; }

        /// <summary>The cumulative share of the total against the share of consumers, the largest first, from (0, 0) to (1, 1).</summary>
        [JsonProperty("pareto")]
        public List<CopilotSpendParetoPoint> Pareto { get; set; } = new List<CopilotSpendParetoPoint>();

        /// <summary>Consumers by amount, in bands on a 1-2-5 scale so that both small and large amounts can be read.</summary>
        [JsonProperty("bands")]
        public List<CopilotSpendBand> Bands { get; set; } = new List<CopilotSpendBand>();

        /// <summary>The largest consumers, largest first. Empty for a reader without See PII.</summary>
        [JsonProperty("top")]
        public List<CopilotSpendRankedPerson> Top { get; set; } = new List<CopilotSpendRankedPerson>();

        /// <summary>The smallest consumers above zero, smallest first. Empty for a reader without See PII.</summary>
        [JsonProperty("lowest")]
        public List<CopilotSpendRankedPerson> Lowest { get; set; } = new List<CopilotSpendRankedPerson>();

        /// <summary>True when there are too few consumers to describe to a reader without See PII: only the count is sent.</summary>
        [JsonProperty("withheld")]
        public bool Withheld { get; set; }

        /// <summary>
        /// A copy for a reader without See PII. Distributions are cached and shared between readers, so this is never applied
        /// to the cached object. Every share of the total is a sum over the people above a cut, and two cuts closer together
        /// than <paramref name="minPeople"/> would give, by subtraction, the sum of fewer people than that: so the cuts kept
        /// (the top-share figures and the points of the curve) are at least that far apart, and from both ends.
        /// </summary>
        public CopilotSpendDistribution Anonymised(int minPeople)
        {
            var copy = (CopilotSpendDistribution)MemberwiseClone();
            copy.MinPeople = minPeople;
            copy.Top = new List<CopilotSpendRankedPerson>();
            copy.Lowest = new List<CopilotSpendRankedPerson>();
            copy.Min = null;
            copy.Max = null;
            var n = Consumers;
            // No one consumed any: there is nothing to withhold and nothing to narrow, so the report says so rather than "too few".
            if (n == 0) return copy;
            if (n < minPeople)
            {
                copy.Withheld = true;
                copy.Total = copy.Median = copy.Mean = copy.P90 = copy.Gini = copy.Top10Share = copy.Top20Share = null;
                copy.PeopleForHalf = null;
                copy.HalfFromFewerThanMin = false;
                copy.Pareto = new List<CopilotSpendParetoPoint>();
                copy.Bands = new List<CopilotSpendBand>();
                return copy;
            }

            // A percentile is one person's amount: shown only when enough people are at or above it that it is not the largest few.
            if (n - CopilotInvestmentStatistics.NearestRank(n, 0.9) + 1 < minPeople) copy.P90 = null;

            var cuts = new List<int> { 0, n };
            bool Fits(int k) => cuts.All(c => c == k || Math.Abs(c - k) >= minPeople);
            var top10 = CopilotInvestmentStatistics.TopCount(n, Top10Fraction);
            if (Top10Share.HasValue && Fits(top10)) cuts.Add(top10);
            else copy.Top10Share = null;
            var top20 = CopilotInvestmentStatistics.TopCount(n, Top20Fraction);
            if (Top20Share.HasValue && Fits(top20)) cuts.Add(top20);
            else copy.Top20Share = null;

            copy.Pareto = new List<CopilotSpendParetoPoint>();
            foreach (var point in Pareto)
            {
                if (point.People != 0 && point.People != n)
                {
                    if (!Fits(point.People)) continue;
                    cuts.Add(point.People);
                }
                copy.Pareto.Add(point);
            }

            if (PeopleForHalf.HasValue && PeopleForHalf.Value < minPeople)
            {
                copy.PeopleForHalf = null;
                copy.HalfFromFewerThanMin = true;
            }
            copy.Bands = BandsOfAtLeast(Bands, minPeople);
            return copy;
        }

        /// <summary>
        /// Adjacent bands combined until each holds no one or at least <paramref name="minPeople"/> people, so no band narrows
        /// the largest or smallest consumers to a few. Their amounts are left out: a band's total is a sum over a cut too.
        /// </summary>
        internal static List<CopilotSpendBand> BandsOfAtLeast(IEnumerable<CopilotSpendBand> bands, int minPeople)
        {
            var merged = new List<CopilotSpendBand>();
            CopilotSpendBand current = null;
            foreach (var band in bands ?? Enumerable.Empty<CopilotSpendBand>())
            {
                if (current == null && band.People == 0)
                {
                    merged.Add(new CopilotSpendBand { From = band.From, To = band.To });
                    continue;
                }
                if (current == null) current = new CopilotSpendBand { From = band.From, To = band.To, People = band.People };
                else
                {
                    current.To = band.To;
                    current.People += band.People;
                }
                if (current.People >= minPeople)
                {
                    merged.Add(current);
                    current = null;
                }
            }
            if (current != null)
            {
                // The largest amounts still hold too few people: they join the band below, with any empty bands between.
                var last = merged.FindLastIndex(b => b.People > 0);
                if (last < 0) merged.Add(current);
                else
                {
                    merged[last].To = current.To;
                    merged[last].People += current.People;
                    merged.RemoveRange(last + 1, merged.Count - last - 1);
                }
            }
            return merged;
        }
    }

    public sealed class CopilotSpendParetoPoint
    {
        /// <summary>How many consumers, the largest first.</summary>
        [JsonProperty("people")]
        public int People { get; set; }

        [JsonProperty("peopleShare")]
        public double PeopleShare { get; set; }

        /// <summary>Their share of the total.</summary>
        [JsonProperty("creditShare")]
        public double CreditShare { get; set; }
    }

    /// <summary>Consumers whose amount is at least <see cref="From"/> and below <see cref="To"/>.</summary>
    public sealed class CopilotSpendBand
    {
        [JsonProperty("from")]
        public double From { get; set; }

        [JsonProperty("to")]
        public double To { get; set; }

        [JsonProperty("people")]
        public int People { get; set; }

        /// <summary>Their credits together. Null for a reader without See PII.</summary>
        [JsonProperty("credits")]
        public double? Credits { get; set; }
    }

    /// <summary>A named consumer in a distribution's largest or smallest list: only ever sent to a reader with See PII.</summary>
    public sealed class CopilotSpendRankedPerson
    {
        [JsonProperty("userId")]
        public int UserId { get; set; }

        [JsonProperty("userPrincipalName")]
        public string UserPrincipalName { get; set; }

        [JsonProperty("department")]
        public string Department { get; set; }

        [JsonProperty("credits")]
        public double Credits { get; set; }

        /// <summary>Their share of the distribution's total.</summary>
        [JsonProperty("share")]
        public double Share { get; set; }
    }

    /// <summary>Stable codes the API answers with; the portal writes the words.</summary>
    public static class CopilotSpendErrorCodes
    {
        public const string StudioUnavailable = "studioUnavailable";
        public const string StudioBreakdownUnavailable = "studioBreakdownUnavailable";
        public const string CreditsUnavailable = "creditsUnavailable";

        /// <summary>A person's own prompts, Studio days and resources could not be read; the rest of their drill-down shows.</summary>
        public const string PersonUsageUnavailable = "personUsageUnavailable";
    }
}

using Common.Entities.Localisation;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Common.Entities.LicenceActivity
{
    /// <summary>The presentation of an already-scoped overview. Never asks for additional figures.</summary>
    [JsonObject(NamingStrategyType = typeof(CamelCaseNamingStrategy))]
    public sealed class LicenceActivityView : LicenceActivitySnapshot
    {
        public const int MaximumComparisonRows = 500;
        private static readonly Regex Digits = new Regex("[0-9]+");

        public string OverviewId { get; private set; }
        public int? LicenceTypeId { get; private set; }
        public int? CompareWithId { get; private set; }
        public string Search { get; private set; }
        public bool HideUnassigned { get; private set; }
        public string Sort { get; private set; }
        public string Direction { get; private set; }
        public List<int> VisibleLicenceIds { get; private set; }
        public bool Truncated { get; private set; }
        public int? ScoreRank { get; private set; }
        public int? ScoreRankOf { get; private set; }
        public Dictionary<string, LicenceActivityRank> WorkloadRanks { get; private set; }
        [JsonIgnore]
        public PortalLanguage Language { get; private set; }

        public static LicenceActivityView Project(LicenceActivityOverview overview, int? licenceTypeId,
            int? compareWithId, string search, bool hideUnassigned, string sort, string direction, PortalLanguage language)
        {
            if (overview.Suppressed) throw new ArgumentException("The overview is withheld.");
            if (!ContainsLicence(overview, licenceTypeId) || !ContainsLicence(overview, compareWithId)
                || (compareWithId.HasValue && (!licenceTypeId.HasValue || compareWithId == licenceTypeId)))
                throw new ArgumentException("Choose licences from the current overview.");
            if ((sort != "name" && sort != "people" && sort != "score" && !LicenceActivityQuery.Workloads.Contains(sort))
                || (direction != "asc" && direction != "desc"))
                throw new ArgumentException("Choose a supported sort and asc or desc direction.");
            search = (search ?? "").Trim();
            if (search.Length > 100 || search.Any(char.IsControl))
                throw new ArgumentException("Search must contain at most 100 characters and no control characters.");

            var culture = PortalLanguages.Culture(language).CompareInfo;
            var catalog = PortalCatalog.For("licenceActivity", language);
            Func<LicenceActivitySku, string> name = sku => NameOf(sku, catalog);
            Func<LicenceActivitySku, string> naturalName = sku => Digits.Replace(name(sku), match =>
            {
                var digits = match.Value.TrimStart('0');
                // Equal-length digit runs compare by value. Prefix their length to keep E2 before E10.
                return digits.Length.ToString("D10", CultureInfo.InvariantCulture) + digits;
            });
            var compareNames = Comparer<string>.Create((a, b) =>
                culture.Compare(a, b, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace));
            var candidates = overview.Licences.Where(sku =>
                (!hideUnassigned || sku.AssignedUsers != 0 || sku.LicenceTypeId == licenceTypeId)
                && (search.Length == 0
                    || culture.IndexOf(name(sku), search, CompareOptions.IgnoreCase) >= 0
                    || culture.IndexOf(sku.SkuId ?? "", search, CompareOptions.IgnoreCase) >= 0));

            var descending = direction == "desc";
            IOrderedEnumerable<LicenceActivitySku> ordered;
            if (sort == "name")
                ordered = descending ? candidates.OrderByDescending(naturalName, compareNames) : candidates.OrderBy(naturalName, compareNames);
            else
            {
                Func<LicenceActivitySku, double?> measure = sku => sort == "score" ? sku.AdoptionScore
                    : sort == "people" ? sku.AssignedUsers
                    : ActiveRate(sku.Workloads.FirstOrDefault(d => d.Workload == sort));
                ordered = candidates.OrderBy(sku => !measure(sku).HasValue)
                    .ThenBy(sku => (descending ? -1 : 1) * measure(sku));
            }
            var ids = ordered.ThenByDescending(sku => sku.AssignedUsers)
                .ThenBy(naturalName, compareNames).ThenBy(sku => sku.LicenceTypeId)
                .Take(MaximumComparisonRows + 1).Select(sku => sku.LicenceTypeId).ToList();
            var truncated = ids.Count > MaximumComparisonRows;
            if (truncated) ids.RemoveAt(ids.Count - 1);

            var selected = overview.Licences.FirstOrDefault(sku => sku.LicenceTypeId == licenceTypeId);
            var held = overview.Licences.Where(sku => sku.AssignedUsers > 0).ToList();
            var scoreRank = selected?.AssignedUsers > 0 ? Rank(held.Select(sku => sku.AdoptionScore), selected.AdoptionScore) : null;
            var workloadRanks = new Dictionary<string, LicenceActivityRank>();
            if (selected != null && selected.AssignedUsers > 0)
            {
                foreach (var workload in LicenceActivityQuery.Workloads)
                {
                    var rank = Rank(held.Select(sku => ActiveRate(DistributionFor(sku, workload))),
                        ActiveRate(DistributionFor(selected, workload)));
                    if (rank != null) workloadRanks.Add(workload, rank);
                }
            }
            return new LicenceActivityView
            {
                OverviewId = overview.SnapshotId, LicenceTypeId = licenceTypeId, CompareWithId = compareWithId,
                Search = search, HideUnassigned = hideUnassigned, Sort = sort, Direction = direction, Language = language,
                VisibleLicenceIds = ids, Truncated = truncated, ScoreRank = scoreRank?.Rank, ScoreRankOf = scoreRank?.Of,
                WorkloadRanks = workloadRanks
            };
        }

        public string CacheKey() =>
            JsonConvert.SerializeObject(new { OverviewId, LicenceTypeId, CompareWithId, Search, HideUnassigned, Sort, Direction, Language });

        internal static string NameOf(LicenceActivitySku sku, PortalCatalog text) =>
            !string.IsNullOrWhiteSpace(sku.Name) ? sku.Name
            : !string.IsNullOrWhiteSpace(sku.SkuId) ? sku.SkuId
            : text.Text("licenceActivity.licenceFallbackName", ("id", sku.LicenceTypeId.ToString(text.Culture)));

        public static double? ActiveRate(LicenceActivityDistribution d)
        {
            if (d?.High == null || d.Withheld) return null;
            var active = d.High.Value + d.Moderate.GetValueOrDefault() + d.Low.GetValueOrDefault();
            var measured = active + d.Zero.GetValueOrDefault();
            return measured == 0 ? (double?)null : 100d * active / measured;
        }

        private static LicenceActivityDistribution DistributionFor(LicenceActivitySku sku, string workload) =>
            sku.Workloads.FirstOrDefault(d => d.Workload == workload);

        private static LicenceActivityRank Rank(IEnumerable<double?> values, double? value)
        {
            if (!value.HasValue) return null;
            var measured = values.Where(v => v.HasValue).Select(v => v.Value).ToList();
            return new LicenceActivityRank { Rank = 1 + measured.Count(v => v > value.Value), Of = measured.Count };
        }

        private static bool ContainsLicence(LicenceActivityOverview overview, int? id) =>
            !id.HasValue || overview.Licences.Any(sku => sku.LicenceTypeId == id.Value);
    }

    [JsonObject(NamingStrategyType = typeof(CamelCaseNamingStrategy))]
    public sealed class LicenceActivityRank
    {
        public int Rank { get; set; }
        public int Of { get; set; }
    }
}

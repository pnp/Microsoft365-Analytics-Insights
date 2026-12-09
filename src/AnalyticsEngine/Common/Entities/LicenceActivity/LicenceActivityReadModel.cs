using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Common.Entities.LicenceActivity
{
    public sealed class LicenceActivityDirectoryUser
    {
        public int UserId { get; set; }
        public string UserPrincipalName { get; set; }
        public string Mail { get; set; }
        public int DepartmentId { get; set; }
        public int CountryId { get; set; }
        public string Department { get; set; }
        public string Country { get; set; }
        public bool? AccountEnabled { get; set; }
    }

    public readonly struct LicenceActivityMembership
    {
        public LicenceActivityMembership(int userId, int licenceTypeId)
        {
            UserId = userId;
            LicenceTypeId = licenceTypeId;
        }

        public int UserId { get; }
        public int LicenceTypeId { get; }
    }

    public readonly struct LicenceActivityScore
    {
        public LicenceActivityScore(
            int activeSamples, int observedSamples, bool frequencyKnown,
            double? averageActions, DateTime? lastActivityUtc)
        {
            ActiveSamples = activeSamples;
            ObservedSamples = observedSamples;
            FrequencyKnown = frequencyKnown;
            AverageActions = averageActions;
            LastActivityUtc = lastActivityUtc;
        }

        public int ActiveSamples { get; }
        public int ObservedSamples { get; }
        public bool FrequencyKnown { get; }
        public double? AverageActions { get; }
        public DateTime? LastActivityUtc { get; }
    }

    /// <summary>
    /// Immutable, unique-user projection shared by every filter and licence drill-down for one exact date range.
    /// Ranking always uses ordinal-ignore-case UPN ordering followed by user ID, so equal names are deterministic.
    /// </summary>
    public sealed class LicenceActivityReadModel
    {
        private const sbyte UnknownBand = -1;
        private readonly string _from;
        private readonly string _to;
        private readonly DirectoryEntry[] _users;
        private readonly bool[] _eligible;
        private readonly SkuEntry[] _licences;
        private readonly Dictionary<int, int[]> _membersByLicence;
        private readonly Dictionary<int, int> _licenceSlotById;
        private readonly int[] _licenceOffsetsByUser;
        private readonly int[] _licenceSlotsByUser;
        private readonly LicenceActivityCoverage[] _coverage;
        private readonly IReadOnlyDictionary<int, LicenceActivityScore>[] _scores;
        private readonly sbyte[][] _bands;
        private readonly RankValue[][] _rankValues;
        private readonly bool _usageReportsGroupFiltered;
        private readonly object _rankingGate = new object();
        private readonly ConcurrentDictionary<string, RankingIndex> _rankings =
            new ConcurrentDictionary<string, RankingIndex>(StringComparer.Ordinal);

        public LicenceActivityReadModel(
            LicenceActivityQuery range,
            IReadOnlyList<LicenceActivitySku> licences,
            IReadOnlyList<LicenceActivityDirectoryUser> users,
            IReadOnlyList<LicenceActivityMembership> memberships,
            IReadOnlyList<LicenceActivityCoverage> coverage,
            IReadOnlyDictionary<string, IReadOnlyDictionary<int, LicenceActivityScore>> scores,
            bool usageReportsGroupFiltered = false)
        {
            if (range == null) throw new ArgumentNullException(nameof(range));
            if (licences == null) throw new ArgumentNullException(nameof(licences));
            if (users == null) throw new ArgumentNullException(nameof(users));
            if (memberships == null) throw new ArgumentNullException(nameof(memberships));
            if (coverage == null) throw new ArgumentNullException(nameof(coverage));
            if (scores == null) throw new ArgumentNullException(nameof(scores));
            if (range.DepartmentId.HasValue || range.CountryId.HasValue || range.LicenceTypeId.HasValue)
                throw new ArgumentException("A licence activity read model must cover an unfiltered date range.", nameof(range));

            _usageReportsGroupFiltered = usageReportsGroupFiltered;
            _from = range.From;
            _to = range.To;
            Id = Guid.NewGuid().ToString("N");

            var userIndexes = new Dictionary<int, int>(users.Count);
            _users = new DirectoryEntry[users.Count];
            for (var index = 0; index < users.Count; index++)
            {
                var user = users[index] ?? throw new ArgumentException("Directory users cannot contain null.", nameof(users));
                if (userIndexes.ContainsKey(user.UserId))
                    throw new ArgumentException("Directory user IDs must be unique.", nameof(users));
                userIndexes.Add(user.UserId, index);
                _users[index] = new DirectoryEntry(user);
            }

            var licenceIds = new HashSet<int>();
            _licences = licences.Select(licence =>
            {
                if (licence == null) throw new ArgumentException("Licences cannot contain null.", nameof(licences));
                if (!licenceIds.Add(licence.LicenceTypeId))
                    throw new ArgumentException("Licence type IDs must be unique.", nameof(licences));
                return new SkuEntry(licence);
            }).OrderBy(licence => licence.Name, NullFirstOrdinalIgnoreCaseComparer.Instance)
              .ThenBy(licence => licence.LicenceTypeId)
              .ToArray();
            _licenceSlotById = _licences
                .Select((licence, slot) => new { licence.LicenceTypeId, Slot = slot })
                .ToDictionary(item => item.LicenceTypeId, item => item.Slot);

            var membershipLists = _licences.ToDictionary(
                licence => licence.LicenceTypeId, licence => new List<int>());
            _eligible = new bool[_users.Length];
            foreach (var membership in memberships)
            {
                int userIndex;
                if (!userIndexes.TryGetValue(membership.UserId, out userIndex)) continue;
                _eligible[userIndex] = true;
                List<int> list;
                if (membershipLists.TryGetValue(membership.LicenceTypeId, out list))
                    list.Add(userIndex);
            }

            _membersByLicence = new Dictionary<int, int[]>(membershipLists.Count);
            foreach (var pair in membershipLists)
            {
                pair.Value.Sort();
                var write = 0;
                for (var read = 0; read < pair.Value.Count; read++)
                {
                    if (write == 0 || pair.Value[read] != pair.Value[write - 1])
                        pair.Value[write++] = pair.Value[read];
                }
                if (write < pair.Value.Count)
                    pair.Value.RemoveRange(write, pair.Value.Count - write);
                _membersByLicence.Add(pair.Key, pair.Value.ToArray());
            }
            _licenceOffsetsByUser = new int[_users.Length + 1];
            foreach (var pair in _membersByLicence)
                foreach (var user in pair.Value)
                    _licenceOffsetsByUser[user + 1]++;
            for (var user = 1; user < _licenceOffsetsByUser.Length; user++)
                _licenceOffsetsByUser[user] += _licenceOffsetsByUser[user - 1];
            _licenceSlotsByUser = new int[_licenceOffsetsByUser[_users.Length]];
            var nextLicence = (int[])_licenceOffsetsByUser.Clone();
            foreach (var pair in _membersByLicence)
            {
                var slot = _licenceSlotById[pair.Key];
                foreach (var user in pair.Value)
                    _licenceSlotsByUser[nextLicence[user]++] = slot;
            }

            _coverage = new LicenceActivityCoverage[LicenceActivityQuery.Workloads.Length];
            var suppliedCoverage = new Dictionary<string, LicenceActivityCoverage>(StringComparer.Ordinal);
            foreach (var item in coverage)
            {
                if (item == null || !LicenceActivityQuery.Workloads.Contains(item.Workload, StringComparer.Ordinal))
                    continue;
                if (suppliedCoverage.ContainsKey(item.Workload))
                    throw new ArgumentException("Coverage workloads must be unique.", nameof(coverage));
                suppliedCoverage.Add(item.Workload, item);
            }

            _scores = new IReadOnlyDictionary<int, LicenceActivityScore>[LicenceActivityQuery.Workloads.Length];
            _bands = new sbyte[LicenceActivityQuery.Workloads.Length][];
            _rankValues = new RankValue[LicenceActivityQuery.Workloads.Length][];
            for (var workload = 0; workload < LicenceActivityQuery.Workloads.Length; workload++)
            {
                var name = LicenceActivityQuery.Workloads[workload];
                LicenceActivityCoverage item;
                _coverage[workload] = suppliedCoverage.TryGetValue(name, out item)
                    ? CloneCoverage(item)
                    : MissingCoverage(name);
                IReadOnlyDictionary<int, LicenceActivityScore> workloadScores;
                _scores[workload] = scores.TryGetValue(name, out workloadScores) && workloadScores != null
                    ? workloadScores
                    : EmptyScores.Instance;
                _bands[workload] = new sbyte[_users.Length];
                _rankValues[workload] = new RankValue[_users.Length];
                for (var user = 0; user < _users.Length; user++)
                {
                    if (!_eligible[user])
                    {
                        _bands[workload][user] = UnknownBand;
                        continue;
                    }
                    var evidence = Evidence(workload, user);
                    _bands[workload][user] = BandCode(evidence);
                    _rankValues[workload][user] = new RankValue(evidence);
                }
            }
        }

        public string Id { get; }

        /// <summary>
        /// The overview for both the screen and its downloads. For a reader without See PII, withhold
        /// small groups and their complements across all breakdowns before serving any part of the view.
        /// </summary>
        public LicenceActivityOverview BuildOverview(
            LicenceActivityQuery query, CancellationToken cancellationToken)
        {
            ValidateRange(query);
            cancellationToken.ThrowIfCancellationRequested();

            var minimum = query.MinimumGroupSize;
            var included = new bool[_users.Length];
            var population = minimum.HasValue ? new List<int>() : null;
            var includedCount = 0;
            for (var index = 0; index < _users.Length; index++)
            {
                if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (_eligible[index] && InCohort(_users[index], query))
                {
                    included[index] = true;
                    includedCount++;
                    population?.Add(index);
                }
            }

            var suppressed = IsSmall(includedCount, minimum);
            var overview = new LicenceActivityOverview
            {
                ReadModelId = Id,
                Query = query,
                DistinctAssignedUsers = suppressed ? (int?)null : includedCount,
                Suppressed = suppressed,
                Coverage = _coverage.Select(CloneCoverage).ToList()
            };
            foreach (var source in overview.Coverage)
            {
                // An unmatched source identity cannot be attributed to any filtered cohort, or
                // reliably counted as a distinct person for a reader without See PII.
                if (query.PeopleScopeKey == null && !query.DepartmentId.HasValue && !query.CountryId.HasValue
                    && (!minimum.HasValue || source.UnmatchedUsers == 0)) continue;
                source.UnmatchedUsersWithheld = source.UnmatchedUsers.HasValue;
                source.UnmatchedUsers = null;
            }

            // The baseline every licence is compared with: each person holding any licence, counted once.
            var everyone = NewDistributions();
            var everyoneScore = new ScoreAccumulator();
            for (var index = 0; !suppressed && index < _users.Length; index++)
            {
                if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (!included[index]) continue;
                AddBands(everyone, index);
                if (!minimum.HasValue) AddScore(ref everyoneScore, index);
            }
            overview.AllLicences = new LicenceActivityAllLicences
            {
                AssignedUsers = overview.DistinctAssignedUsers,
                AdoptionScore = everyoneScore.Score,
                Workloads = suppressed
                    ? new List<LicenceActivityDistribution>()
                    : ToDistributions(everyone, includedCount)
            };

            var candidates = minimum.HasValue && !suppressed ? new List<FloorRow>() : null;
            foreach (var licence in suppressed ? Enumerable.Empty<SkuEntry>() : _licences)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = new LicenceActivitySku
                {
                    LicenceTypeId = licence.LicenceTypeId,
                    Name = licence.Name,
                    SkuId = licence.SkuId
                };
                var distributions = NewDistributions();
                var score = new ScoreAccumulator();
                var count = 0;
                var scopedMembers = candidates != null ? new List<int>() : null;
                int[] members;
                if (_membersByLicence.TryGetValue(licence.LicenceTypeId, out members))
                {
                    for (var index = 0; index < members.Length; index++)
                    {
                        if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                        var user = members[index];
                        if (!included[user]) continue;
                        count++;
                        scopedMembers?.Add(user);
                        AddBands(distributions, user);
                        if (!minimum.HasValue) AddScore(ref score, user);
                    }
                }
                if (IsSmall(count, minimum))
                {
                    result.Withheld = true;
                    result.WithheldReason = LicenceActivityWithheldReasons.FewHolders;
                }
                else
                {
                    result.AssignedUsers = count;
                    result.AdoptionScore = score.Score;
                    result.Workloads = ToDistributions(distributions, count);
                    if (count > 0) candidates?.Add(new FloorRow(scopedMembers, result, null));
                }
                overview.Licences.Add(result);
            }

            if (!suppressed)
            {
                var departments = BuildDemographics(included, true, minimum.HasValue, cancellationToken);
                var countries = BuildDemographics(included, false, minimum.HasValue, cancellationToken);
                if (minimum.HasValue)
                {
                    bool departmentsCapped, countriesCapped;
                    int otherDepartments, otherCountries;
                    overview.Departments = ProjectWithoutSmallGroups(
                        departments, minimum.Value, candidates, out otherDepartments, out departmentsCapped, cancellationToken);
                    overview.Countries = ProjectWithoutSmallGroups(
                        countries, minimum.Value, candidates, out otherCountries, out countriesCapped, cancellationToken);
                    overview.OtherDepartments = otherDepartments;
                    overview.OtherCountries = otherCountries;
                    overview.DemographicsTruncated = departmentsCapped || countriesCapped;
                    ApplyPrivacyFloor(overview.AllLicences, population, candidates, minimum.Value, cancellationToken);
                    SortPublishedDemographics(overview.Departments);
                    SortPublishedDemographics(overview.Countries);
                }
                else
                {
                    overview.DemographicsTruncated = departments.Count > MaximumDemographicRows || countries.Count > MaximumDemographicRows;
                    overview.Departments = ProjectDemographics(departments, cancellationToken);
                    overview.Countries = ProjectDemographics(countries, cancellationToken);
                }
            }

            if (_licences.Length == 0)
                overview.Messages.Add(LicenceActivityRules.Notes.NoLicences);
            else if (overview.DistinctAssignedUsers == 0)
                overview.Messages.Add(LicenceActivityRules.Notes.NobodyHoldsALicence);
            overview.Messages.Add(LicenceActivityRules.Notes.NoDisplayNames);
            if (_usageReportsGroupFiltered)
                overview.Messages.Add(LicenceActivityRules.Notes.UsageReportsGroupFiltered);
            foreach (var item in overview.Coverage.Where(item => item.Status != LicenceActivitySql.Available))
            {
                if (!string.IsNullOrWhiteSpace(item.Message))
                    overview.Messages.Add(LicenceActivityRules.Notes.ForService(item.Workload, item.Message));
            }
            if (overview.DemographicsTruncated)
                overview.Messages.Add(LicenceActivityRules.Notes.DemographicsCapped);
            cancellationToken.ThrowIfCancellationRequested();
            return overview;
        }

        public LicenceActivityUsers BuildUsers(
            LicenceActivityOverview overview,
            LicenceActivityQuery query,
            CancellationToken cancellationToken)
        {
            if (overview == null) throw new ArgumentNullException(nameof(overview));
            ValidateRange(query);
            ValidateOverviewScope(overview, query);
            cancellationToken.ThrowIfCancellationRequested();

            var result = new LicenceActivityUsers
            {
                OverviewId = overview.SnapshotId,
                Query = query
            };

            // No licence means everyone holding any licence: the champions and the least active across the
            // whole licensed population, whichever licence they hold.
            int[] members = null;
            var licenceSlot = -1;
            if (query.LicenceTypeId.HasValue)
            {
                if (!overview.Licences.Any(licence => licence.LicenceTypeId == query.LicenceTypeId.Value))
                    throw new ArgumentException("The selected licence is not present in this overview.", nameof(query));
                if (!_membersByLicence.TryGetValue(query.LicenceTypeId.Value, out members)
                    || !_licenceSlotById.TryGetValue(query.LicenceTypeId.Value, out licenceSlot))
                    throw new ArgumentException("The selected licence is not present in this read model.", nameof(query));
            }

            var workload = WorkloadIndex(query.Workload);
            var visited = 0;
            var candidates = members ?? AllEligible();
            foreach (var index in candidates)
            {
                if ((visited++ & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                var user = _users[index];
                if (!InCohort(user, query) || !MatchesSearch(user, query.Search)) continue;
                result.TotalUsers++;
                if (_rankValues[workload][index].CanRankMost) result.RankedUsers++;
            }
            if (result.TotalUsers == 0)
            {
                AddUserMessages(result, query.Workload);
                return result;
            }

            var most = Pick(
                GetRanking(workload, RankingKind.Most, null, null, cancellationToken).For(licenceSlot),
                query, 0, query.Top, cancellationToken);
            var least = Pick(
                GetRanking(workload, RankingKind.Least, null, null, cancellationToken).For(licenceSlot),
                query, 0, query.Top, cancellationToken);
            var offset = (query.Page - 1) * query.PageSize;
            var page = Pick(
                GetRanking(workload, RankingKind.Page, query.Sort, query.Direction, cancellationToken).For(licenceSlot),
                query, offset, query.PageSize, cancellationToken);

            result.MostActive = most.Select(MaterializeUser).ToList();
            result.LeastActive = least.Select(MaterializeUser).ToList();
            result.Users = page.Select(MaterializeUser).ToList();
            AddUserMessages(result, query.Workload);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }

        private void ValidateRange(LicenceActivityQuery query)
        {
            if (query == null) throw new ArgumentNullException(nameof(query));
            if (query.From != _from || query.To != _to)
                throw new ArgumentException("The query date range does not match this licence activity read model.", nameof(query));
        }

        private void ValidateOverviewScope(LicenceActivityOverview overview, LicenceActivityQuery query)
        {
            if (!string.IsNullOrEmpty(overview.ReadModelId) && overview.ReadModelId != Id)
                throw new ArgumentException("The overview belongs to a different licence activity read model.", nameof(overview));
            if (overview.Query == null || overview.Query.From != _from || overview.Query.To != _to)
                throw new ArgumentException("The overview date range does not match this licence activity read model.", nameof(overview));
            if (overview.Query.DepartmentId != query.DepartmentId || overview.Query.CountryId != query.CountryId)
                throw new ArgumentException("The user query must use the overview's exact demographic scope.", nameof(query));
            if (!string.Equals(overview.Query.PeopleScopeKey, query.PeopleScopeKey, StringComparison.Ordinal))
                throw new ArgumentException("The user query must use the overview's exact people scope.", nameof(query));
        }

        private List<DemographicAccumulator> BuildDemographics(
            bool[] included, bool department, bool trackMembers, CancellationToken cancellationToken)
        {
            var values = new Dictionary<int, DemographicAccumulator>();
            for (var index = 0; index < _users.Length; index++)
            {
                if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (!included[index]) continue;
                var user = _users[index];
                var id = department ? user.DepartmentId : user.CountryId;
                var name = department ? user.Department : user.Country;
                if (id == 0) name = "Unknown";
                DemographicAccumulator value;
                if (!values.TryGetValue(id, out value))
                {
                    value = new DemographicAccumulator(id, string.IsNullOrEmpty(name) ? "Unknown" : name, trackMembers);
                    values.Add(id, value);
                }
                value.AssignedUsers++;
                value.Members?.Add(index);
                AddBands(value.Distributions, index);
            }
            return values.Values
                .OrderByDescending(value => value.AssignedUsers)
                .ThenBy(value => value.Name, NullFirstOrdinalIgnoreCaseComparer.Instance)
                .ThenBy(value => value.Id)
                .ToList();
        }

        private static List<LicenceActivityDemographic> ProjectDemographics(
            List<DemographicAccumulator> values, CancellationToken cancellationToken)
        {
            var count = Math.Min(MaximumDemographicRows, values.Count);
            var result = new List<LicenceActivityDemographic>(count);
            for (var index = 0; index < count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                result.Add(Project(values[index]));
            }
            return result;
        }

        private static LicenceActivityDemographic Project(DemographicAccumulator value) =>
            new LicenceActivityDemographic
            {
                Id = value.Id,
                Name = value.Name,
                AssignedUsers = value.AssignedUsers,
                Workloads = ToDistributions(value.Distributions, value.AssignedUsers)
            };

        /// <summary>
        /// The departments or countries for a reader without See PII: every group of fewer than
        /// <paramref name="minimum"/> people is folded into one unnamed row, so no row is a handful of
        /// individuals' activity. At most <see cref="MaximumDemographicRows"/> rows, the folded one included;
        /// larger groups past that are left out, as they are for every reader.
        /// </summary>
        /// <param name="values">Every group, largest first.</param>
        private static List<LicenceActivityDemographic> ProjectWithoutSmallGroups(
            List<DemographicAccumulator> values, int minimum, List<FloorRow> candidates,
            out int otherGroups, out bool capped,
            CancellationToken cancellationToken)
        {
            var named = new List<DemographicAccumulator>(values.Count);
            var folded = new List<DemographicAccumulator>();
            var foldedPeople = 0;
            foreach (var value in values)
            {
                if (value.AssignedUsers < minimum)
                {
                    folded.Add(value);
                    foldedPeople += value.AssignedUsers;
                }
                else named.Add(value);
            }

            // The total is on the page as well, so the folded row is always the total less the named rows. When the
            // small groups come to 1-4 people that row is those few people, so fold the smallest named group into it
            // too - as Activity analysis does (ActivityAnalysisEvaluation.AlsoFold). One is always enough: it adds at
            // least the minimum. Values are largest first, so the smallest named group is the last.
            if (foldedPeople > 0 && foldedPeople < minimum && named.Count > 0)
            {
                var smallest = named[named.Count - 1];
                named.RemoveAt(named.Count - 1);
                folded.Add(smallest);
                foldedPeople += smallest.AssignedUsers;
            }

            var limit = folded.Count > 0 ? MaximumDemographicRows - 1 : MaximumDemographicRows;
            capped = named.Count > limit;
            var result = new List<LicenceActivityDemographic>(Math.Min(limit, named.Count) + 1);
            for (var index = 0; index < named.Count && index < limit; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var group = Project(named[index]);
                result.Add(group);
                candidates.Add(new FloorRow(named[index].Members, null, group));
            }

            otherGroups = folded.Count;
            if (folded.Count > 0)
            {
                var distributions = NewDistributions();
                foreach (var value in folded)
                    for (var workload = 0; workload < distributions.Length; workload++)
                        distributions[workload].Add(value.Distributions[workload]);
                var group = new LicenceActivityDemographic
                {
                    Id = LicenceActivityDemographic.OtherId,
                    Name = null,
                    Other = true,
                    AssignedUsers = foldedPeople,
                    Workloads = ToDistributions(distributions, foldedPeople)
                };
                result.Add(group);
                candidates.Add(new FloorRow(folded.SelectMany(value => value.Members).ToList(), null, group));
            }
            return result;
        }

        /// <summary>
        /// A group a reader without See PII may not see the activity of: some people, but fewer than the minimum.
        /// Nobody at all is not small - there is nobody's activity to see. Always false without a minimum.
        /// </summary>
        private static bool IsSmall(int people, int? minimum) =>
            minimum.HasValue && people > 0 && people < minimum.Value;

        private static void SortPublishedDemographics(List<LicenceActivityDemographic> groups)
        {
            groups.Sort((a, b) =>
            {
                var folded = a.Other.CompareTo(b.Other);
                if (folded != 0) return folded;
                var people = Nullable.Compare(b.AssignedUsers, a.AssignedUsers);
                if (people != 0) return people;
                var name = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
                return name != 0 ? name : a.Id.CompareTo(b.Id);
            });
        }

        private void ApplyPrivacyFloor(LicenceActivityAllLicences all, List<int> population,
            List<FloorRow> candidates, int minimum, CancellationToken token)
        {
            var floor = new LicenceActivityComplements(_users.Length, population.Count, minimum);
            var shown = new List<FloorRow>(candidates.Count);
            foreach (var row in candidates.OrderByDescending(row => row.Members.Count))
            {
                if (floor.TryInclude(row.Members, token))
                {
                    shown.Add(row);
                    continue;
                }
                if (row.Licence != null)
                {
                    row.Licence.Withheld = true;
                    row.Licence.WithheldReason = LicenceActivityWithheldReasons.RevealsFewPeople;
                    row.Licence.AssignedUsers = null;
                    row.Licence.AdoptionScore = null;
                    row.Licence.Workloads.Clear();
                }
                else
                {
                    row.Group.Withheld = true;
                    row.Group.AssignedUsers = null;
                    row.Group.Workloads.Clear();
                }
            }

            var exactShares = _coverage.Select(source => SharesPerBand(source.ExpectedSamples)).ToArray();
            FloorDistributions(floor, population, all.Workloads, token);
            (all.AdoptionScore, all.AdoptionScoreWithheld) = PublishedScore(all.Workloads, exactShares);
            foreach (var row in shown)
            {
                var distributions = row.Licence?.Workloads ?? row.Group.Workloads;
                FloorDistributions(floor, row.Members, distributions, token);
                if (row.Licence != null)
                    (row.Licence.AdoptionScore, row.Licence.AdoptionScoreWithheld) = PublishedScore(distributions, exactShares);
            }
        }

        private void FloorDistributions(LicenceActivityComplements floor, List<int> people,
            List<LicenceActivityDistribution> distributions, CancellationToken token)
        {
            for (var workload = 0; workload < distributions.Count; workload++)
            {
                var d = distributions[workload];
                // A single band shared by the whole row introduces no split beyond its membership.
                var count = people.Count;
                if (d.High == count || d.Moderate == count || d.Low == count || d.Zero == count || d.Unknown == count
                    || floor.TryInclude(people, token, _bands[workload])) continue;
                distributions[workload] = new LicenceActivityDistribution { Workload = d.Workload, Withheld = true };
            }
        }

        // A score can disclose differences even between people in the same band. For readers without
        // See PII, publish it only if the already-visible band counts fully determine it.
        private static (double? Score, bool Withheld) PublishedScore(
            IReadOnlyList<LicenceActivityDistribution> distributions, double?[][] shares)
        {
            var score = new ScoreAccumulator();
            for (var workload = 0; workload < distributions.Count; workload++)
            {
                var d = distributions[workload];
                if (d.Withheld) return (null, true);
                if (!AddPublishedScore(ref score, d.Zero, 0)
                    || !AddPublishedScore(ref score, d.Low, shares[workload][0])
                    || !AddPublishedScore(ref score, d.Moderate, shares[workload][1])
                    || !AddPublishedScore(ref score, d.High, shares[workload][2]))
                    return (null, true);
            }
            return (score.Score, false);
        }

        private static bool AddPublishedScore(ref ScoreAccumulator score, int? count, double? share)
        {
            if (count.GetValueOrDefault() == 0) return true;
            if (!share.HasValue) return false;
            score.MeasuredServices += count.Value;
            score.ActiveShare += count.Value * share.Value;
            return true;
        }

        private static double?[] SharesPerBand(int expected)
        {
            var shares = new double?[3];
            if (expected <= 0 || expected > LicenceActivityQuery.MaximumDays) return shares;
            var possible = new int[3];
            for (var active = 1; active <= expected; active++)
            {
                var band = LicenceActivityRules.Band(active, expected, expected);
                var slot = band == "low" ? 0 : band == "moderate" ? 1 : 2;
                possible[slot]++;
                shares[slot] = possible[slot] == 1 ? (double?)active / expected : null;
            }
            return shares;
        }

        private sealed class FloorRow
        {
            internal FloorRow(List<int> members, LicenceActivitySku licence, LicenceActivityDemographic group)
            {
                Members = members;
                Licence = licence;
                Group = group;
            }

            internal List<int> Members { get; }
            internal LicenceActivitySku Licence { get; }
            internal LicenceActivityDemographic Group { get; }
        }

        /// <summary>The most department or country rows an overview lists.</summary>
        private const int MaximumDemographicRows = 50;

        private RankingIndex GetRanking(
            int workload, RankingKind kind, string sort, string direction,
            CancellationToken cancellationToken)
        {
            var key = kind == RankingKind.Page && sort == "upn"
                ? "page|upn|" + direction
                : workload + "|" + kind + "|" + sort + "|" + direction;
            RankingIndex cached;
            if (_rankings.TryGetValue(key, out cached)) return cached;
            lock (_rankingGate)
            {
                if (_rankings.TryGetValue(key, out cached)) return cached;
                cancellationToken.ThrowIfCancellationRequested();
                cached = BuildRanking(workload, kind, sort, direction, cancellationToken);
                _rankings.TryAdd(key, cached);
                return cached;
            }
        }

        private RankingIndex BuildRanking(
            int workload, RankingKind kind, string sort, string direction,
            CancellationToken cancellationToken)
        {
            var indexes = new List<int>();
            for (var index = 0; index < _users.Length; index++)
            {
                if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (!_eligible[index]) continue;
                var rank = _rankValues[workload][index];
                if (kind == RankingKind.Most && !rank.CanRankMost) continue;
                if (kind == RankingKind.Least && !rank.Available) continue;
                indexes.Add(index);
            }
            var built = indexes.ToArray();
            Array.Sort(built, new RankingComparer(this, workload, kind, sort, direction));
            cancellationToken.ThrowIfCancellationRequested();

            // Build every SKU intersection in one pass over the shared ordering. Subsequent
            // licence, search, cohort and page requests scan compact ID arrays without re-sorting.
            var counts = new int[_licences.Length];
            var visited = 0;
            foreach (var user in built)
            {
                if ((visited++ & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                for (var offset = _licenceOffsetsByUser[user];
                    offset < _licenceOffsetsByUser[user + 1];
                    offset++)
                {
                    counts[_licenceSlotsByUser[offset]]++;
                }
            }
            var byLicence = new int[_licences.Length][];
            for (var slot = 0; slot < byLicence.Length; slot++)
                byLicence[slot] = new int[counts[slot]];
            Array.Clear(counts, 0, counts.Length);
            visited = 0;
            foreach (var user in built)
            {
                if ((visited++ & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                for (var offset = _licenceOffsetsByUser[user];
                    offset < _licenceOffsetsByUser[user + 1];
                    offset++)
                {
                    var slot = _licenceSlotsByUser[offset];
                    byLicence[slot][counts[slot]++] = user;
                }
            }
            return new RankingIndex(byLicence, built);
        }

        /// <summary>Every person holding any licence, as read-model indexes in ascending order.</summary>
        private IEnumerable<int> AllEligible()
        {
            for (var index = 0; index < _users.Length; index++)
                if (_eligible[index]) yield return index;
        }

        private List<int> Pick(
            int[] ordered, LicenceActivityQuery query, int skip, int take,
            CancellationToken cancellationToken)
        {
            var result = new List<int>(take);
            var seen = 0;
            for (var index = 0; index < ordered.Length && result.Count < take; index++)
            {
                if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                var user = ordered[index];
                if (!InCohort(_users[user], query)
                    || !MatchesSearch(_users[user], query.Search))
                {
                    continue;
                }
                if (seen++ < skip) continue;
                result.Add(user);
            }
            return result;
        }

        private LicenceActivityUser MaterializeUser(int index)
        {
            var source = _users[index];
            var result = new LicenceActivityUser
            {
                UserId = source.UserId,
                UserPrincipalName = source.UserPrincipalName,
                Department = source.Department,
                Country = source.Country,
                AccountEnabled = source.AccountEnabled
            };
            for (var workload = 0; workload < LicenceActivityQuery.Workloads.Length; workload++)
            {
                var evidence = Evidence(workload, index);
                result.Workloads.Add(new LicenceActivityEvidence
                {
                    Workload = LicenceActivityQuery.Workloads[workload],
                    Status = evidence.Status,
                    Band = evidence.Available
                        ? LicenceActivityRules.Band(
                            evidence.ActiveSamples, evidence.ObservedSamples, _coverage[workload].ExpectedSamples)
                        : "unknown",
                    Source = _coverage[workload].Source,
                    Measure = _coverage[workload].Measure,
                    ActiveSamples = evidence.ActiveSamples,
                    ObservedSamples = evidence.ObservedSamples,
                    ExpectedSamples = _coverage[workload].ExpectedSamples,
                    AverageActions = evidence.AverageActions,
                    LastActivityUtc = evidence.LastActivityUtc
                });
            }
            return result;
        }

        private void AddUserMessages(LicenceActivityUsers result, string workload)
        {
            result.Messages.Add(LicenceActivityRules.Notes.RankingMethod);
            var selected = _coverage[WorkloadIndex(workload)];
            if (selected.Status != LicenceActivitySql.Available && !string.IsNullOrWhiteSpace(selected.Message))
                result.Messages.Add(selected.Message);
            if (result.TotalUsers > 0 && result.RankedUsers == 0)
                result.Messages.Add(LicenceActivityRules.Notes.NobodyRankable);
        }

        private EvidenceState Evidence(int workload, int userIndex)
        {
            var coverage = _coverage[workload];
            LicenceActivityScore score;
            var present = _scores[workload].TryGetValue(_users[userIndex].UserId, out score);
            var status = coverage.Status ?? LicenceActivitySql.MissingCoverage;
            var active = present ? score.ActiveSamples : 0;
            var observed = coverage.ObservedSamples;

            // Sources where being absent proves nothing, so only the people we actually have rows for
            // can be banded at all:
            //  - the Copilot usage report, a rolling per-person report that only ever lists people who
            //    hold a Copilot licence, so absence means "not licensed" rather than "did nothing";
            //  - the Microsoft 365 usage reports WHEN a group filter scopes their import, because the users
            //    table can still hold people imported before the filter was set, and for them absence
            //    means "never looked at".
            var presenceGated = coverage.Source == LicenceActivitySql.CopilotReportSource
                || (coverage.Source == LicenceActivitySql.M365ReportSource && _usageReportsGroupFiltered);
            if (presenceGated)
            {
                observed = present ? score.ObservedSamples : 0;
                if (status == LicenceActivitySql.Available)
                {
                    if (!present)
                        status = LicenceActivitySql.MissingCoverage;
                    else if (!score.FrequencyKnown || observed != coverage.ExpectedSamples)
                        status = LicenceActivitySql.Partial;
                }
            }
            else if (coverage.Source == LicenceActivitySql.M365ReportSource && present)
            {
                // Absence is now meaningful, but a person whose own reading count falls short of the
                // period still has incomplete evidence and must say so rather than be banded.
                observed = score.ObservedSamples;
                if (status == LicenceActivitySql.Available
                    && (!score.FrequencyKnown || observed != coverage.ExpectedSamples))
                {
                    status = LicenceActivitySql.Partial;
                }
            }

            // Otherwise the M365 daily reports are positive-only, so across a week that was imported in
            // full an absent person is measured evidence of NO activity - not absent evidence. That is
            // why the scores dictionary holds only the people with activity: everyone else resolves
            // here to a complete, zero reading rather than to Unknown.
            var measuredZero = !present && status == LicenceActivitySql.Available && !presenceGated;
            return new EvidenceState(
                status, active, observed, coverage.ExpectedSamples,
                measuredZero ? 0d : present ? score.AverageActions : null,
                present ? score.LastActivityUtc : null,
                measuredZero ? 0d : present ? score.AverageActions : null);
        }

        private static sbyte BandCode(EvidenceState evidence)
        {
            if (!evidence.Available) return UnknownBand;
            switch (LicenceActivityRules.Band(
                evidence.ActiveSamples, evidence.ObservedSamples, evidence.ExpectedSamples))
            {
                case "zero": return 0;
                case "low": return 1;
                case "moderate": return 2;
                case "high": return 3;
                default: return UnknownBand;
            }
        }

        private void AddBands(DistributionAccumulator[] distributions, int user)
        {
            for (var workload = 0; workload < distributions.Length; workload++)
                distributions[workload].Add(_bands[workload][user]);
        }

        /// <summary>
        /// Adds one person's measured services to an adoption score. Only services whose activity level is known
        /// count: a level is known exactly when the whole period was measured, so the person's measured samples
        /// for that service are the coverage's expected samples. Unknown services are left out rather than
        /// counted as unused - the same rule as the distributions.
        ///
        /// Each measured service adds the SHARE of its samples the person was active in, and counts once, so
        /// every service carries the same weight whatever its unit or sample count. Adding raw samples used to
        /// let a source with more samples outweigh the rest: Copilot measured from Microsoft's 28-day report
        /// added 28 day-samples against 4 week-samples per Microsoft 365 service, about 7:1. For services
        /// measured over the same weeks the share and the old sum give the same score.
        /// </summary>
        private void AddScore(ref ScoreAccumulator score, int user)
        {
            for (var workload = 0; workload < _bands.Length; workload++)
            {
                if (_bands[workload][user] == UnknownBand) continue;
                var expected = _coverage[workload].ExpectedSamples;
                if (expected <= 0) continue;
                score.ActiveShare += Math.Min(1d, (double)_rankValues[workload][user].ActiveSamples / expected);
                score.MeasuredServices++;
            }
        }

        private struct ScoreAccumulator
        {
            internal double ActiveShare;
            internal long MeasuredServices;
            internal double? Score => LicenceActivityRules.Score(ActiveShare, MeasuredServices);
        }

        private static DistributionAccumulator[] NewDistributions()
        {
            var result = new DistributionAccumulator[LicenceActivityQuery.Workloads.Length];
            for (var index = 0; index < result.Length; index++)
                result[index] = new DistributionAccumulator();
            return result;
        }

        private static List<LicenceActivityDistribution> ToDistributions(
            DistributionAccumulator[] source, int assignedUsers)
        {
            var result = new List<LicenceActivityDistribution>(LicenceActivityQuery.Workloads.Length);
            for (var workload = 0; workload < LicenceActivityQuery.Workloads.Length; workload++)
            {
                var counts = source[workload];
                result.Add(new LicenceActivityDistribution
                {
                    Workload = LicenceActivityQuery.Workloads[workload],
                    High = counts.Known == 0 ? (int?)null : counts.High,
                    Moderate = counts.Known == 0 ? (int?)null : counts.Moderate,
                    Low = counts.Known == 0 ? (int?)null : counts.Low,
                    Zero = counts.Known == 0 ? (int?)null : counts.Zero,
                    Unknown = assignedUsers - counts.Known
                });
            }
            return result;
        }

        private static bool InCohort(DirectoryEntry user, LicenceActivityQuery query) =>
            (!query.DepartmentId.HasValue || user.DepartmentId == query.DepartmentId.Value)
            && (!query.CountryId.HasValue || user.CountryId == query.CountryId.Value)
            && (query.PeopleScope == null || query.PeopleScope(user.UserId));

        private static bool MatchesSearch(DirectoryEntry user, string search)
        {
            if (string.IsNullOrEmpty(search)) return true;
            return user.UserPrincipalName.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0
                || (!string.IsNullOrEmpty(user.Mail)
                    && user.Mail.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static int WorkloadIndex(string workload)
        {
            for (var index = 0; index < LicenceActivityQuery.Workloads.Length; index++)
                if (LicenceActivityQuery.Workloads[index] == workload) return index;
            throw new ArgumentException("Unknown licence activity workload.", nameof(workload));
        }

        private static LicenceActivityCoverage MissingCoverage(string workload) =>
            new LicenceActivityCoverage
            {
                Workload = workload,
                Status = LicenceActivitySql.MissingCoverage,
                Source = string.Empty,
                Measure = string.Empty
            };

        private static LicenceActivityCoverage CloneCoverage(LicenceActivityCoverage source) =>
            new LicenceActivityCoverage
            {
                Workload = source.Workload,
                Status = source.Status,
                Source = source.Source,
                Measure = source.Measure,
                Granularity = source.Granularity,
                Message = source.Message,
                EffectiveFromUtc = source.EffectiveFromUtc,
                EffectiveToUtc = source.EffectiveToUtc,
                LatestImportUtc = source.LatestImportUtc,
                LagDays = source.LagDays,
                ReportPeriodDays = source.ReportPeriodDays,
                ExpectedSamples = source.ExpectedSamples,
                ObservedSamples = source.ObservedSamples,
                UnmatchedUsers = source.UnmatchedUsers,
                UnmatchedUsersWithheld = source.UnmatchedUsersWithheld,
                SnapshotDates = source.SnapshotDates == null
                    ? new List<DateTime>()
                    : new List<DateTime>(source.SnapshotDates)
            };

        private sealed class DirectoryEntry
        {
            internal DirectoryEntry(LicenceActivityDirectoryUser source)
            {
                UserId = source.UserId;
                UserPrincipalName = source.UserPrincipalName ?? string.Empty;
                Mail = source.Mail;
                DepartmentId = source.DepartmentId;
                CountryId = source.CountryId;
                Department = source.Department;
                Country = source.Country;
                AccountEnabled = source.AccountEnabled;
            }

            internal int UserId { get; }
            internal string UserPrincipalName { get; }
            internal string Mail { get; }
            internal int DepartmentId { get; }
            internal int CountryId { get; }
            internal string Department { get; }
            internal string Country { get; }
            internal bool? AccountEnabled { get; }
        }

        private sealed class SkuEntry
        {
            internal SkuEntry(LicenceActivitySku source)
            {
                LicenceTypeId = source.LicenceTypeId;
                Name = source.Name;
                SkuId = source.SkuId;
            }

            internal int LicenceTypeId { get; }
            internal string Name { get; }
            internal string SkuId { get; }
        }

        private sealed class DemographicAccumulator
        {
            internal DemographicAccumulator(int id, string name, bool trackMembers)
            {
                Id = id;
                Name = name;
                Distributions = NewDistributions();
                Members = trackMembers ? new List<int>() : null;
            }

            internal int Id { get; }
            internal string Name { get; }
            internal int AssignedUsers { get; set; }
            internal DistributionAccumulator[] Distributions { get; }
            internal List<int> Members { get; }
        }

        private sealed class DistributionAccumulator
        {
            internal int High;
            internal int Moderate;
            internal int Low;
            internal int Zero;
            internal int Known => High + Moderate + Low + Zero;

            internal void Add(sbyte band)
            {
                switch (band)
                {
                    case 3: High++; break;
                    case 2: Moderate++; break;
                    case 1: Low++; break;
                    case 0: Zero++; break;
                }
            }

            internal void Add(DistributionAccumulator other)
            {
                High += other.High;
                Moderate += other.Moderate;
                Low += other.Low;
                Zero += other.Zero;
            }
        }

        private readonly struct EvidenceState
        {
            internal EvidenceState(
                string status, int activeSamples, int observedSamples, int expectedSamples,
                double? averageActions, DateTime? lastActivityUtc, double? rankAverageActions)
            {
                Status = status;
                ActiveSamples = activeSamples;
                ObservedSamples = observedSamples;
                ExpectedSamples = expectedSamples;
                AverageActions = averageActions;
                LastActivityUtc = lastActivityUtc;
                RankAverageActions = rankAverageActions;
            }

            internal string Status { get; }
            internal bool Available => Status == LicenceActivitySql.Available;
            internal int ActiveSamples { get; }
            internal int ObservedSamples { get; }
            internal double? AverageActions { get; }
            internal DateTime? LastActivityUtc { get; }
            internal double? RankAverageActions { get; }
            internal int ExpectedSamples { get; }
        }

        private readonly struct RankValue
        {
            internal RankValue(EvidenceState evidence)
            {
                ActiveSamples = evidence.ActiveSamples;
                AverageActions = evidence.RankAverageActions;
                LastActivityUtc = evidence.LastActivityUtc;
                Available = evidence.Available;
                CanRankMost = evidence.Available || evidence.ActiveSamples > 0;
                Category = evidence.Available
                    ? evidence.ActiveSamples > 0 ? (byte)0 : (byte)2
                    : evidence.ActiveSamples > 0 ? (byte)1 : (byte)3;
            }

            internal int ActiveSamples { get; }
            internal double? AverageActions { get; }
            internal DateTime? LastActivityUtc { get; }
            internal bool Available { get; }
            internal bool CanRankMost { get; }
            internal byte Category { get; }
        }

        private enum RankingKind
        {
            Most,
            Least,
            Page
        }

        private sealed class RankingIndex
        {
            internal RankingIndex(int[][] byLicence, int[] all)
            {
                ByLicence = byLicence;
                All = all;
            }

            internal int[][] ByLicence { get; }

            /// <summary>The same ordering over everyone holding any licence.</summary>
            internal int[] All { get; }

            /// <summary>The ordering for one licence slot, or for everyone when the slot is negative.</summary>
            internal int[] For(int licenceSlot) => licenceSlot < 0 ? All : ByLicence[licenceSlot];
        }

        private sealed class RankingComparer : IComparer<int>
        {
            private readonly LicenceActivityReadModel _owner;
            private readonly int _workload;
            private readonly RankingKind _kind;
            private readonly string _sort;
            private readonly int _direction;

            internal RankingComparer(
                LicenceActivityReadModel owner, int workload, RankingKind kind,
                string sort, string direction)
            {
                _owner = owner;
                _workload = workload;
                _kind = kind;
                _sort = sort;
                _direction = direction == "desc" ? -1 : 1;
            }

            public int Compare(int left, int right)
            {
                var leftEvidence = _owner._rankValues[_workload][left];
                var rightEvidence = _owner._rankValues[_workload][right];
                int compared;

                if (_kind == RankingKind.Most)
                {
                    compared = leftEvidence.Category.CompareTo(rightEvidence.Category);
                    if (compared != 0) return compared;
                    compared = rightEvidence.ActiveSamples.CompareTo(leftEvidence.ActiveSamples);
                    if (compared != 0) return compared;
                    compared = CompareNullable(rightEvidence.AverageActions, leftEvidence.AverageActions);
                    if (compared != 0) return compared;
                    compared = CompareNullable(rightEvidence.LastActivityUtc, leftEvidence.LastActivityUtc);
                    if (compared != 0) return compared;
                }
                else if (_kind == RankingKind.Least)
                {
                    compared = leftEvidence.ActiveSamples.CompareTo(rightEvidence.ActiveSamples);
                    if (compared != 0) return compared;
                    compared = CompareNullable(leftEvidence.AverageActions, rightEvidence.AverageActions);
                    if (compared != 0) return compared;
                    compared = CompareNullable(leftEvidence.LastActivityUtc, rightEvidence.LastActivityUtc);
                    if (compared != 0) return compared;
                }
                else if (_sort == "activity")
                {
                    compared = leftEvidence.Category.CompareTo(rightEvidence.Category);
                    if (compared != 0) return compared;
                    compared = _direction * leftEvidence.ActiveSamples.CompareTo(rightEvidence.ActiveSamples);
                    if (compared != 0) return compared;
                    compared = _direction * CompareNullable(
                        leftEvidence.AverageActions, rightEvidence.AverageActions);
                    if (compared != 0) return compared;
                    compared = _direction * CompareNullable(
                        leftEvidence.LastActivityUtc, rightEvidence.LastActivityUtc);
                    if (compared != 0) return compared;
                }
                else if (_sort == "lastActivity")
                {
                    compared = leftEvidence.Category.CompareTo(rightEvidence.Category);
                    if (compared != 0) return compared;
                    compared = _direction * CompareNullable(
                        leftEvidence.LastActivityUtc, rightEvidence.LastActivityUtc);
                    if (compared != 0) return compared;
                    compared = _direction * leftEvidence.ActiveSamples.CompareTo(rightEvidence.ActiveSamples);
                    if (compared != 0) return compared;
                    compared = _direction * CompareNullable(
                        leftEvidence.AverageActions, rightEvidence.AverageActions);
                    if (compared != 0) return compared;
                }
                else
                {
                    compared = _direction * StringComparer.OrdinalIgnoreCase.Compare(
                        _owner._users[left].UserPrincipalName, _owner._users[right].UserPrincipalName);
                    if (compared != 0) return compared;
                    return _owner._users[left].UserId.CompareTo(_owner._users[right].UserId);
                }

                compared = StringComparer.OrdinalIgnoreCase.Compare(
                    _owner._users[left].UserPrincipalName, _owner._users[right].UserPrincipalName);
                return compared != 0
                    ? compared
                    : _owner._users[left].UserId.CompareTo(_owner._users[right].UserId);
            }

            private static int CompareNullable<T>(T? left, T? right) where T : struct, IComparable<T>
            {
                if (!left.HasValue) return right.HasValue ? -1 : 0;
                return right.HasValue ? left.Value.CompareTo(right.Value) : 1;
            }
        }

        private sealed class NullFirstOrdinalIgnoreCaseComparer : IComparer<string>
        {
            internal static readonly NullFirstOrdinalIgnoreCaseComparer Instance =
                new NullFirstOrdinalIgnoreCaseComparer();

            public int Compare(string left, string right)
            {
                if (left == null) return right == null ? 0 : -1;
                return right == null ? 1 : StringComparer.OrdinalIgnoreCase.Compare(left, right);
            }
        }

        private sealed class EmptyScores : IReadOnlyDictionary<int, LicenceActivityScore>
        {
            internal static readonly EmptyScores Instance = new EmptyScores();
            public int Count => 0;
            public IEnumerable<int> Keys => Enumerable.Empty<int>();
            public IEnumerable<LicenceActivityScore> Values => Enumerable.Empty<LicenceActivityScore>();
            public LicenceActivityScore this[int key] => throw new KeyNotFoundException();
            public bool ContainsKey(int key) => false;
            public IEnumerator<KeyValuePair<int, LicenceActivityScore>> GetEnumerator() =>
                Enumerable.Empty<KeyValuePair<int, LicenceActivityScore>>().GetEnumerator();
            public bool TryGetValue(int key, out LicenceActivityScore value)
            {
                value = default(LicenceActivityScore);
                return false;
            }
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }
    }
}

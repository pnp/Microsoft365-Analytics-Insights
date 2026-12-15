// Types for the Licence activity report (api/LicenceActivity), issues #436 / #437.
//
// These mirror the backend DTOs in Common/Entities/LicenceActivity/LicenceActivityModels.cs and
// LicenceActivityQuery.cs (serialised camelCase). Two rules are baked into the model itself:
//   1. UNKNOWN IS NOT ZERO. Every activity distribution carries `zero` (measured: no activity) and
//      `unknown` (not measured) as SEPARATE counts, and each user's per-workload evidence has a
//      `status`/`band` that can be "unknown". The UI must keep them visually distinct.
//   2. NO DISPLAY NAMES. The backend does not import display names, so `LicenceActivityUser` has only
//      a userPrincipalName. Nothing in the UI may synthesise a name.

/** The five workloads whose activity is distributed separately. Matches LicenceActivityQuery.Workloads. */
export type WorkloadKey = 'teams' | 'outlook' | 'onedrive' | 'sharepoint' | 'copilot';

export const WORKLOADS: { key: WorkloadKey; label: string }[] = [
  { key: 'teams', label: 'Teams' },
  { key: 'outlook', label: 'Outlook' },
  { key: 'onedrive', label: 'OneDrive' },
  { key: 'sharepoint', label: 'SharePoint' },
  { key: 'copilot', label: 'Copilot' },
];

/** Sort keys accepted by the users endpoint. Note: no "name" - there are no display names to sort by. */
export type UsersSortKey = 'upn' | 'activity' | 'lastActivity';

export type SortDirection = 'asc' | 'desc';
export type LicenceActivityTab = 'licences' | 'people' | 'byDemographic';
export type LicenceSortKey = 'name' | 'people' | 'score' | WorkloadKey;

/** An inclusive UTC date range as `YYYY-MM-DD` strings (the overview `from`/`to` params). */
export interface DateRange {
  from: string;
  to: string;
}

/** The query the backend actually applied, echoed back on each snapshot. */
export interface LicenceActivityQueryEcho {
  from: string;
  to: string;
  departmentId: number | null;
  countryId: number | null;
  licenceTypeId: number | null;
  workload: WorkloadKey;
  search: string;
  sort: UsersSortKey;
  direction: SortDirection;
  top: number;
  page: number;
  pageSize: number;
  /**
   * For a reader without See PII, the fewest people a figure describes: licences held by fewer have their activity
   * withheld, smaller departments and countries are combined, and a smaller selection has every figure withheld.
   * Null (or absent) for a reader with See PII, who sees every group.
   */
  minimumGroupSize?: number | null;
}

/**
 * A per-workload activity distribution: how many assigned users fall in each engagement band.
 *
 * `zero` (measured inactivity) and `unknown` (no measurement for this user/workload) are deliberately
 * separate, so the UI can render "not measured" differently from "measured, and it was zero".
 */
export interface LicenceActivityDistribution {
  workload: WorkloadKey | string;
  high: number | null;
  moderate: number | null;
  low: number | null;
  zero: number | null;
  unknown: number | null;
  withheld?: boolean;
}

/** One licence SKU with how many hold it and its five workload distributions. */
export interface LicenceActivitySku {
  licenceTypeId: number;
  name: string | null;
  skuId: string | null;
  assignedUsers: number | null;
  /**
   * The share of its holders' measured service-weeks that had activity, 0-100 (one decimal). Null when
   * nothing could be measured for any holder. Absent from older servers.
   */
  adoptionScore?: number | null;
  adoptionScoreWithheld?: boolean;
  /**
   * True when a reader without See PII may not see this licence's activity (`query.minimumGroupSize`):
   * `assignedUsers` and `adoptionScore` are null and `workloads` is empty. `withheldReason` says why.
   */
  withheld?: boolean;
  /**
   * Why `withheld` is set: `fewHolders` (fewer than the minimum hold it) or `revealsFewPeople` (with everyone holding a
   * licence and the other licences, its figures would give back fewer than the minimum's activity). A stable key the page
   * words; absent from older servers, where a withheld licence always meant `fewHolders`. Null when shown.
   */
  withheldReason?: LicenceWithheldReason | null;
  workloads: LicenceActivityDistribution[];
}

/** Why a licence's activity is withheld from a reader without See PII. A newer server may send a key this build lacks. */
export type LicenceWithheldReason = 'fewHolders' | 'revealsFewPeople' | (string & {});

/** Everyone holding any licence, each person counted once: the baseline every licence is compared with. */
export interface LicenceActivityAllLicences {
  assignedUsers: number | null;
  adoptionScore: number | null;
  adoptionScoreWithheld?: boolean;
  workloads: LicenceActivityDistribution[];
}

/** A demographic slice (department or country): a filter option that also carries its distributions. */
export interface LicenceActivityDemographic {
  /** The directory id; 0 for "Unknown", and -1 for the combined `other` row. */
  id: number;
  /** Tenant data, never translated. Null for the combined `other` row. */
  name: string | null;
  /**
   * True for the single row a reader without See PII gets in place of every group too small to name. Never a
   * filter option.
   */
  other?: boolean;
  assignedUsers: number | null;
  withheld?: boolean;
  workloads: LicenceActivityDistribution[];
}

/**
 * How a single workload's data was sourced for this snapshot, surfaced verbatim so no figure is quoted
 * without its provenance and freshness. `status` is a backend string (rendered by value); the
 * sample/user counts say how completely the source covered the scope.
 */
export interface LicenceActivityCoverage {
  workload: WorkloadKey | string;
  status: string;
  source: string | null;
  measure: string | null;
  /** Stable key for `measure` (see `sources.ts`); null or absent when the server does not recognise the measure. */
  measureKey?: string | null;
  granularity: string | null;
  message: string | null;
  /** Stable key for `message` (see `sources.ts`); null or absent when the server does not recognise the message. */
  messageKey?: string | null;
  effectiveFromUtc: string | null;
  effectiveToUtc: string | null;
  latestImportUtc: string | null;
  lagDays: number;
  reportPeriodDays: number | null;
  expectedSamples: number;
  observedSamples: number;
  unmatchedUsers: number | null;
  unmatchedUsersWithheld?: boolean;
  snapshotDates: string[];
}

/** Fields on every snapshot: its id (used for the exact-snapshot export) and its lifetime. */
export interface SnapshotEnvelope {
  snapshotId: string;
  generatedUtc: string;
  /** When the cached snapshot expires; after this the export/users endpoints answer 410. */
  expiresUtc: string;
}

/** Which parts of the tool this deployment can show. */
export interface LicenceActivityAvailability {
  /** False when the user details import is switched off - the tab stays, the report can't run. */
  available: boolean;
  /** Smallest allowed custom window, in days (backend LicenceActivityQuery.MinimumDays). */
  minimumDays: number;
  /** Largest allowed custom window, in days (backend LicenceActivityQuery.MaximumDays). */
  maximumDays: number;
  messages: string[];
}

/** The executive overview: SKU assignments, five workload distributions and per-workload coverage. */
export interface LicenceActivityOverview extends SnapshotEnvelope {
  query: LicenceActivityQueryEcho;
  distinctAssignedUsers: number | null;
  /** Everyone holding a licence, counted once. Null/absent from a server that predates it. */
  allLicences?: LicenceActivityAllLicences | null;
  licences: LicenceActivitySku[];
  coverage: LicenceActivityCoverage[];
  departments: LicenceActivityDemographic[];
  countries: LicenceActivityDemographic[];
  /** True when the department/country option lists were capped and are not exhaustive. */
  demographicsTruncated: boolean;
  /**
   * True when a reader without See PII asked about so few people that every figure would be a handful of
   * individuals' records: the count, distributions, score and department or country rows are withheld.
   */
  suppressed?: boolean;
  /** How many departments were combined into the `other` row (0 when none). */
  otherDepartments?: number;
  /** How many countries were combined into the `other` row (0 when none). */
  otherCountries?: number;
  messages: string[];
}

/** One user's activity evidence for a single workload. */
export interface LicenceActivityEvidence {
  workload: WorkloadKey | string;
  /** Backend status string; "unknown" means not measured (distinct from a measured "zero" band). */
  status: string;
  /** Engagement band: high | moderate | low | zero | unknown. */
  band: string;
  source: string | null;
  measure: string | null;
  /** Stable key for `measure` (see `sources.ts`); null when the server does not recognise the measure. */
  measureKey?: string | null;
  activeSamples: number;
  observedSamples: number;
  expectedSamples: number;
  /** Average actions per observed sample, or null when unknown - never treated as 0. */
  averageActions: number | null;
  lastActivityUtc: string | null;
}

/** One user in the drill-down. There is no display name in the schema or import path - identify by
 * UPN only, and never synthesise a name from it. */
export interface LicenceActivityUser {
  userId: number;
  userPrincipalName: string;
  department: string | null;
  country: string | null;
  accountEnabled: boolean | null;
  workloads: LicenceActivityEvidence[];
}

/**
 * The users snapshot for one licence. A single request returns the bounded most/least active lists
 * AND the current browse page together, so the Excel export (which references this snapshot id) is
 * exactly what is on screen.
 */
export interface LicenceActivityUsers extends SnapshotEnvelope {
  overviewId: string;
  query: LicenceActivityQueryEcho;
  totalUsers: number;
  rankedUsers: number;
  mostActive: LicenceActivityUser[];
  leastActive: LicenceActivityUser[];
  users: LicenceActivityUser[];
  messages: string[];
}

export interface LicenceActivityView extends SnapshotEnvelope {
  overviewId: string;
  visibleLicenceIds: number[];
  truncated: boolean;
  scoreRank: number | null;
  scoreRankOf: number | null;
  workloadRanks: Record<string, { rank: number; of: number }>;
}

export interface LicenceViewParams {
  overviewId: string;
  licenceTypeId: number | null;
  compareWithId: number | null;
  search: string;
  hideUnassigned: boolean;
  sort: LicenceSortKey;
  direction: SortDirection;
  language: import('../i18n/languages').Language;
}

/** Parameters for the overview request. */
export interface OverviewParams {
  from: string;
  to: string;
  /** A demographic id, or 0 for the "unknown" bucket. Undefined/null means "all". */
  departmentId?: number | null;
  countryId?: number | null;
}

/** Parameters for the users request (one call returns most/least/browse). */
export interface UsersParams {
  overviewId: string;
  /** The licence to list, or null for everyone holding any licence. */
  licenceTypeId: number | null;
  workload: WorkloadKey;
  /** Bounds the most/least active lists (1..100). */
  top: number;
  search?: string;
  sort: UsersSortKey;
  direction: SortDirection;
  /** 1-based page of the browse list. */
  page: number;
  pageSize: number;
}

// Mirrors Common/Entities/SpoWebActivity/*.cs (returned by api/WebActivity).
//
// The server serialises these with a CamelCaseNamingStrategy, so every field here is camelCase.
// The Web project has no global camelCase resolver - each model opts in with
// [JsonObject(NamingStrategyType = typeof(CamelCaseNamingStrategy))] - so if a new server property
// ever renders PascalCase, this file is where the mismatch will show up as `undefined`.

/** One executed query, so a section can show its SQL and report its own failure. */
export interface WebActivityQueryInfo {
  key: string;
  sql: string;
  /** Present when the section failed: the reason and an error reference in English, never the exception's text. */
  error: string | null;
  /** The failure's stable reason (`ReportQueryFailure.Reason`), worded by `reportQueryFailureText`. */
  errorReason?: string | null;
  /** The error reference the server log carries for this failure. */
  errorReference?: string | null;
  elapsedMs: number;
}

/** The reporting window every tab is built from. */
export interface WebActivityWindow {
  days: number;
  fromUtc: string;
  toUtc: string;
  workingDays: number;
  top: number;
  minimumViews: number;
  /** False when the window is too short for every engagement band to be reachable. */
  segmentsFullyReachable: boolean;
  /**
   * Distinct viewed pages needed before a "busiest 10%" share means anything. Comes from the
   * server so the Overview judgement and the Page views chart are suppressed together.
   */
  minimumPagesForDecile: number;
}

/**
 * A verdict on one headline figure.
 *
 * The portal words it from `headlineKey`/`detailKey` and the unformatted `values`, so the sentence
 * and its numbers follow the reader's language. `headline`/`detail` are the server's English, shown
 * only for a key this build does not recognise.
 */
export interface WebActivityJudgement {
  key: string;
  tone: 'good' | 'neutral' | 'warning' | 'critical';
  /** `{key}.headline` or `{key}.headline.{variant}`; absent from a server older than this build. */
  headlineKey?: string;
  /** `{key}.detail` or `{key}.detail.{variant}`; absent from a server older than this build. */
  detailKey?: string;
  /** The figures the sentences quote, by placeholder name. */
  values?: Record<string, number | string>;
  headline: string;
  detail: string;
}

/** A named value in a ranked list. */
export interface WebActivityNamedCount {
  name: string;
  count: number;
  sharePct: number | null;
}

/** One bucket of a distribution. */
export interface WebActivityBucket {
  key: string;
  label: string;
  count: number;
  sharePct: number;
}

/** One point of a weekly series. A figure the server withholds is null, never zero; it leaves out one its tab does not chart. */
export interface WebActivityTrendPoint {
  weekStart: string;
  pageViews: number | null;
  visits: number | null;
  visitors: number | null;
  bounces?: number | null;
  searches: number | null;
  /** For a reader without See PII: too few people are behind the week, or it would give the figures of one that has too few. */
  withheld?: boolean;
}

/** A weekly value for one named series, for the stacked charts. */
export interface WebActivityStackPoint {
  weekStart: string;
  name: string;
  /** Null when `withheld`. */
  count: number | null;
  /** For a reader without See PII: the whole week is withheld, for every name. */
  withheld?: boolean;
}

/** One cell of the day-of-week x hour-of-day grid (UTC). */
export interface WebActivityHeatCell {
  day: number;
  hour: number;
  pageViews: number;
}

/** Fields every section carries. */
export interface WebActivitySection {
  /** Sent, as true, only when every figure is rounded: a reader without See PII, in any period but the default one. */
  rounded?: boolean;
  window: WebActivityWindow;
  queries: WebActivityQueryInfo[];
  /** For a reader without See PII, the fewest people a figure may describe; null (or absent) when nothing is held back. */
  minimumGroupSize?: number | null;
  /**
   * For a reader without See PII: fewer than `minimumGroupSize` people are behind the whole tab, or they could not be
   * counted. Every list is then empty and `kpis` is null, so the page shows `WithheldSection` and never the panel.
   */
  withheld?: boolean;
}

/** What this deployment can report on, and why anything missing is missing. */
export interface WebActivityAvailability {
  webTrafficAvailable: boolean;
  userMetadataAvailable: boolean;
  appInsightsConfigured: boolean;
  hasAnyHits: boolean;
  lastHitUtc: string | null;
  searchAvailable: boolean;
  clickTrackingAvailable: boolean;
  /**
   * False when the check against the page-hit table FAILED, so hasAnyHits and lastHitUtc mean
   * "could not tell" rather than "nothing collected". The two need completely different advice.
   */
  collectionStatusKnown: boolean;
  available: boolean;
  reasons: string[];
}

export interface WebActivityOverviewKpis {
  pageViews: number;
  uniquePageViews: number;
  visits: number;
  visitors: number;
  knownUsers: number;
  /** Null when there is no directory to measure against, rather than 0%. */
  reachPct: number | null;
  directoryImported: boolean;
  uniquePages: number;
  sites: number;
  pagesPerVisit: number;
  /** Null when withheld, with the one-page band of `visitDepth`. */
  bouncePct: number | null;
  /** Null when the tracker never reported a dwell time - not zero seconds. */
  averageSecondsOnPage: number | null;
  /** Null when the browser never reported a load time - not an instant page. */
  averageLoadSeconds: number | null;
  /** Both null when withheld: either is about too few people, or would give a figure that is. */
  newVisitors: number | null;
  returningVisitors: number | null;
  /** Mobile share of page views with a KNOWN device; null when none had one. */
  mobilePageViewPct: number | null;
}

export interface WebActivityOverview extends WebActivitySection {
  kpis: WebActivityOverviewKpis;
  trend: WebActivityTrendPoint[];
  visitorSegments: WebActivityBucket[];
  visitDepth: WebActivityBucket[];
  heatmap: WebActivityHeatCell[];
  topSites: WebActivityNamedCount[];
  judgements: WebActivityJudgement[];
  /** Sites left out of `topSites` for a reader without See PII. */
  withheldSites?: number;
  /** Engagement segments left out of `visitorSegments` for a reader without See PII. */
  withheldSegments?: number;
  /** Weeks, visit-depth bands and heatmap cells of too few people, with the smallest shown beside them. */
  withheldWeeks?: number;
  withheldDepths?: number;
  withheldCells?: number;
}

export interface WebActivityVisitKpis {
  visits: number;
  visitors: number;
  uniquePages: number;
  visitsPerVisitor: number;
  /** Null when there were no visits, or when the hour is one of those withheld. */
  earliestVisitHour: number | null;
  latestVisitHour: number | null;
  /** Both null when withheld. */
  outOfHoursVisits: number | null;
  outOfHoursPct: number | null;
}

export interface WebActivityVisits extends WebActivitySection {
  kpis: WebActivityVisitKpis;
  trend: WebActivityTrendPoint[];
  bySite: WebActivityNamedCount[];
  byPage: WebActivityNamedCount[];
  byDevice: WebActivityNamedCount[];
  byBrowser: WebActivityNamedCount[];
  byDay: WebActivityBucket[];
  byPeriodOfDay: WebActivityBucket[];
  byHour: WebActivityBucket[];
  siteOverTime: WebActivityStackPoint[];
  withheldSites?: number;
  withheldDevices?: number;
  withheldBrowsers?: number;
  /** Pages left out of `byPage` for a reader without See PII. */
  withheldPages?: number;
  /** Weeks, days, periods of the day and hours of too few people, with the smallest shown beside them. */
  withheldWeeks?: number;
  withheldDays?: number;
  withheldPeriods?: number;
  withheldHours?: number;
}

/** A page and everything the report knows about how it performed. */
export interface WebActivityPageRow {
  title: string;
  url: string;
  site: string | null;
  pageViews: number;
  /**
   * With the four endpoint figures below, the figures counted in visits. Absent from a Pages-tab row sent to a reader
   * without See PII (`WebActivityPages.visitFiguresWithheld`), whose tables then do not show those columns.
   */
  uniquePageViews: number;
  visitors: number;
  averageSecondsOnPage: number | null;
  averageLoadSeconds: number | null;
  entries: number;
  exits: number;
  bounces: number;
  bouncePct: number | null;
}

export interface WebActivitySiteRow {
  name: string;
  url: string | null;
  pageViews: number;
  /** Page views belonging to a visit - the correct numerator for a per-visit ratio. */
  visitPageViews: number;
  uniquePageViews: number;
  visits: number;
  visitors: number;
}

export interface WebActivityPageKpis {
  pageViews: number;
  uniquePageViews: number;
  uniqueSharePct: number;
  pagesPerVisit: number;
  averageSecondsOnPage: number | null;
  averageLoadSeconds: number | null;
  uniquePages: number;
  quietPages: number;
  topDecilePagePct: number;
}

export interface WebActivityPages extends WebActivitySection {
  kpis: WebActivityPageKpis;
  topPages: WebActivityPageRow[];
  slowestPages: WebActivityPageRow[];
  quietPages: WebActivityPageRow[];
  bySite: WebActivitySiteRow[];
  periodOverTime: WebActivityStackPoint[];
  withheldWeeks?: number;
  withheldSites?: number;
  /** Pages left out of `topPages`, `slowestPages` and `quietPages` for a reader without See PII. */
  withheldTopPages?: number;
  withheldSlowestPages?: number;
  /** Every quiet page has fewer people than the minimum, so for that reader every row is left out. */
  withheldQuietPages?: number;
  /**
   * For a reader without See PII: no page row on this tab carries a figure counted in visits - `uniquePageViews`, `entries`,
   * `exits`, `bounces` or `bouncePct`. The server omits them, because they are the Visits tab's visits by page and the
   * Journeys tab's entries, exits and bounces, which those tabs floor on their own. Absent for a See PII reader.
   */
  visitFiguresWithheld?: boolean;
}

export interface WebActivityTransitionRow {
  fromTitle: string;
  fromUrl: string;
  toTitle: string;
  toUrl: string;
  count: number;
  /** Share of all steps taken out of the "from" page, 0-100. */
  sharePct: number;
}

export interface WebActivityFlowRow {
  startTitle: string;
  startUrl: string;
  endTitle: string;
  endUrl: string;
  visits: number;
  singlePageVisits: number;
  averagePages: number | null;
  /** Share of ALL paired visits, 0-100 - not of the truncated top N. */
  sharePct: number;
  /** True when the visit ended on the page it began on. */
  endedWhereItStarted: boolean;
}

export interface WebActivityJourneyKpis {
  visits: number;
  /** Both null when withheld, with the one-page band of `depth`. */
  bounces: number | null;
  bouncePct: number | null;
  pagesPerVisit: number;
  medianPagesPerVisit: number;
  /** Null when no visit reported a dwell time - not a zero-second visit. */
  averageVisitSeconds: number | null;
  /** The visits the average is over: those in which at least one page reported a dwell time. */
  measuredVisits: number;
  /** Null when withheld: no clicked element is known to have enough people. */
  clicks: number | null;
}

export interface WebActivityJourneys extends WebActivitySection {
  kpis: WebActivityJourneyKpis;
  entryPages: WebActivityPageRow[];
  exitPages: WebActivityPageRow[];
  bouncePages: WebActivityPageRow[];
  transitions: WebActivityTransitionRow[];
  flows: WebActivityFlowRow[];
  /** Share of all paired visits the truncated flow list covers, 0-100. */
  flowsCoveragePct: number;
  depth: WebActivityBucket[];
  clickedElements: WebActivityNamedCount[];
  withheldDepths?: number;
  /** Rows left out of each list for a reader without See PII. */
  withheldEntryPages?: number;
  withheldExitPages?: number;
  withheldBouncePages?: number;
  withheldTransitions?: number;
  withheldFlows?: number;
  withheldClickedElements?: number;
}

export interface WebActivityGeographyKpis {
  visits: number;
  visitors: number;
  countries: number;
  /** Distinct (city, country) pairs - the city lookup is keyed on name alone. */
  cities: number;
  provinces: number;
  unknownLocationPageViews: number;
  unknownLocationPct: number;
  /** Page views that DID resolve to a place - the denominator every place share is against. */
  locatedPageViews: number;
  /** Page views that resolved to a COUNTRY - the country chart's denominator. */
  countryPageViews: number;
  cityPageViews: number;
  provincePageViews: number;
}

export interface WebActivityPlaceRow {
  name: string;
  country: string | null;
  pageViews: number;
  visits: number;
  visitors: number;
  sharePct: number;
}

export interface WebActivityGeography extends WebActivitySection {
  kpis: WebActivityGeographyKpis;
  countries: WebActivityPlaceRow[];
  cities: WebActivityPlaceRow[];
  provinces: WebActivityPlaceRow[];
  countryOverTime: WebActivityStackPoint[];
  withheldWeeks?: number;
  withheldCountries?: number;
  withheldCities?: number;
  withheldProvinces?: number;
}

export interface WebActivitySearchKpis {
  searches: number;
  terms: number;
  searchers: number;
  sessionsWithSearch: number;
  searchReliancePct: number;
  searchesPerSearchingVisit: number;
  strugglingVisits: number;
  deadEndSearches: number;
  deadEndPct: number;
  /** The grace window the dead-end measure uses, so the UI never states a stale number. */
  deadEndGraceSeconds: number;
}

export interface WebActivitySearchTermRow {
  term: string;
  searches: number;
  searchers: number;
  deadEnds: number;
  deadEndPct: number;
}

export interface WebActivitySearch extends WebActivitySection {
  kpis: WebActivitySearchKpis;
  topTerms: WebActivitySearchTermRow[];
  deadEndTerms: WebActivitySearchTermRow[];
  trend: WebActivityTrendPoint[];
  byDay: WebActivityBucket[];
  byPeriodOfDay: WebActivityBucket[];
  bySite: WebActivityNamedCount[];
  withheldWeeks?: number;
  withheldDays?: number;
  withheldPeriods?: number;
  /** For a reader without See PII, the search and dead-end terms are empty: they are text people typed. */
  termsWithheld?: boolean;
  /** For a reader without See PII, `bySite` is empty: nothing counts the people who searched on a site. */
  sitesWithheld?: boolean;
}

export interface WebActivityTechnologyKpis {
  browsers: number;
  operatingSystems: number;
  devices: number;
  mobilePct: number | null;
  averageLoadSeconds: number | null;
  p95LoadSeconds: number | null;
  /** True when the p95 fell in the histogram's overflow bucket, so it is a floor not an estimate. */
  p95AtCeiling: boolean;
  loadCeilingSeconds: number;
  unknownBrowserPageViews: number;
  /** All page views in the window - the denominator of every platform share. */
  pageViews: number;
  /** Page views whose device is known - the denominator of the mobile share. */
  knownDevicePageViews: number;
}

export interface WebActivityPlatformRow {
  name: string;
  pageViews: number;
  visits: number;
  visitors: number;
  sharePct: number;
  averageLoadSeconds: number | null;
  averageSecondsOnPage: number | null;
}

export interface WebActivityTechnologyDetailRow {
  browser: string;
  device: string;
  operatingSystem: string;
  city: string;
  visits: number;
  visitors: number;
  pageViews: number;
  pageViewsPerVisit: number | null;
  averageSecondsOnPage: number | null;
  averageLoadSeconds: number | null;
}

export interface WebActivityTechnology extends WebActivitySection {
  kpis: WebActivityTechnologyKpis;
  browsers: WebActivityPlatformRow[];
  operatingSystems: WebActivityPlatformRow[];
  devices: WebActivityPlatformRow[];
  deviceOverTime: WebActivityStackPoint[];
  detail: WebActivityTechnologyDetailRow[];
  withheldWeeks?: number;
  withheldBrowsers?: number;
  withheldOperatingSystems?: number;
  withheldDevices?: number;
  withheldDetailRows?: number;
}

/** The CSV exports the API offers. Must match `WebActivityExports.Sections` on the server. */
export type WebActivityExportSection =
  | 'pages'
  | 'quiet-pages'
  | 'slow-pages'
  | 'entry-pages'
  | 'exit-pages'
  | 'transitions'
  | 'flows'
  | 'search-terms'
  | 'technology';

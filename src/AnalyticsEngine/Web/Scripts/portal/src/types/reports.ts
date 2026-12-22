// Mirrors Web/Models/ReportsModels.cs (returned by api/Reports).

/** Which report areas are available, based on the enabled imports. */
export interface ReportAreas {
  copilot: boolean;
  /** Interaction-history import, independent of the Copilot audit feed. */
  copilotInteractionHistory: boolean;
  usage: boolean;
  spoAudit: boolean;
  webTraffic: boolean;
  calls: boolean;
  emails: boolean;
  /**
   * Microsoft 365 apps (Word/Excel/PowerPoint/Outlook/OneNote/Teams) and their platforms.
   * Gated by the same Graph usage-report import as `usage`.
   */
  officeApps: boolean;
}

/** One point of a weekly series: the (Monday) week start (ISO date) and its value. A null value
 * means the week's figure is unknown (e.g. its usage report never arrived) rather than zero, and is
 * drawn as a gap in the line. `incomplete` (sent only when true) means at least one daily report
 * is missing, partial or unverified, so the observed value is a lower bound. */
export interface ReportTimePoint {
  weekStart: string;
  value: number | null;
  incomplete?: boolean;
  /**
   * For a reader without See PII: one to four people are behind the week, or it would give such a week away, so `value`
   * is null. Never a gap in the data, and never zero.
   */
  withheld?: boolean;
}

/** A named line in a time-series chart. */
export interface ReportSeries {
  name: string;
  points: ReportTimePoint[];
}

export type ReportSeriesWarningReason =
  | 'loadFailed'
  | 'notAttempted'
  | 'noSettledData'
  | 'noSettledDataForWeek'
  | 'incompleteWeeks';

/** Structured reason for a workload series that could not be fully charted. */
export interface ReportSeriesWarning {
  series: string;
  reason: ReportSeriesWarningReason | string;
  week: string | null;
  /** How many weeks an `incompleteWeeks` warning covers; absent otherwise. */
  count?: number | null;
  error: string | null;
  /** For `loadFailed`: the failure's stable reason, worded by `reportQueryFailureText`. */
  errorReason?: string | null;
  /** For `loadFailed`: the error reference the server log carries. */
  errorReference?: string | null;
}

/** One bar of a categorical chart. */
export interface ReportCategory {
  label: string;
  value: number;
}

export type ReportChartType = 'timeseries' | 'bar' | 'wordcloud' | 'matrix';

/** One cell of a `matrix` chart. */
export interface ReportMatrixCell {
  row: string;
  column: string;
  /** Null when `withheld`. */
  value: number | null;
  /** For a reader without See PII: one to four people are behind the cell, so it is withheld - never shown as zero. */
  withheld?: boolean;
}

/**
 * A two-dimensional categorical grid, e.g. app x department.
 *
 * `rows` and `columns` are sent explicitly rather than inferred from `cells` so the grid keeps the
 * server's deliberate ordering and so an all-zero row still renders - an app nobody in a department
 * uses is usually the point of looking.
 */
export interface ReportMatrix {
  rowLabel: string;
  columnLabel: string;
  rows: string[];
  columns: string[];
  /** Populated cells only; an absent intersection is zero. */
  cells: ReportMatrixCell[];
  /** Shade each cell against its own row's maximum rather than the whole grid. */
  shadeByRow: boolean;
}

/** A single chart: a weekly `timeseries` (series set), a `bar` / `wordcloud` (categories set), or a `matrix`. */
export interface ReportChart {
  key: string;
  title: string;
  description: string;
  type: ReportChartType;
  valueLabel: string;
  series: ReportSeries[] | null;
  categories: ReportCategory[] | null;
  matrix: ReportMatrix | null;
  /** Show each bar's share of the total. Only meaningful when the bars are parts of one whole. */
  showShare: boolean;
  /** Unit appended to rendered values, e.g. '%'. Null for a plain count. */
  valueSuffix: string | null;
  sql: string;
  error: string | null;
  errorKey?: string | null;
  /** For `errorKey` `queryFailed`: the failure's stable reason, worded by `reportQueryFailureText`. */
  errorReason?: string | null;
  /** For `errorKey` `queryFailed`: the error reference the server log carries. */
  errorReference?: string | null;
  warning: string | null;
  /**
   * Which sentence a `seriesWarnings`-based warning is: `seriesUnavailable`, `incompleteWeeks` (every
   * series is charted, some weeks have incomplete or unverified reports) or `seriesUnavailableAndIncompleteWeeks`.
   */
  warningKey?: string | null;
  seriesWarnings?: ReportSeriesWarning[] | null;
  /**
   * For a reader without See PII, the fewest people a bar, word, or matrix column and cell describes; absent when nothing
   * is held back for the reader.
   */
  minimumGroupSize?: number | null;
  /** Bars or words (for a matrix, columns) left out for a reader without See PII. Absent when none were. */
  withheldItems?: number;
  /** For a reader without See PII: too few people are behind the whole period, so its bars or `coverage` are not sent. */
  periodWithheld?: boolean;
  /** The people behind the withheld figures could not be counted this time, so whether they are few is not known. */
  peopleUnchecked?: boolean;
  /**
   * For a chart of a score not every record carries (Copilot prompt sentiment): how many of the period's records have
   * one, out of all of them. Absent for every other chart, and from an API too old to send it.
   */
  coverage?: ReportChartCoverage | null;
}

/** How many of a period's records carry the score a chart averages. Counts of records, not of people. */
export interface ReportChartCoverage {
  scored: number;
  total: number;
}

/** The set of charts for one report area over the requested window. */
export interface ReportAreaData {
  /** Sent, as true, only when every figure is rounded: a reader without See PII, in any period but the default one. */
  rounded?: boolean;
  area: string;
  months: number;
  fromWeek: string;
  charts: ReportChart[];
  /**
   * Whether Azure AI Language (cognitive services) is configured. Only meaningful on the "copilot"
   * area: when false the API omits the three prompt-insight charts, and the page explains why
   * rather than letting them disappear without a word.
   */
  cognitiveConfigured?: boolean;
  /** The server withheld both phrase and language rankings for this reader, regardless of the data. */
  promptBreakdownsWithheld?: boolean;
}

/** A report area key, as used in the api/Reports/{area} route. */
export type ReportAreaKey =
  | 'copilot'
  | 'copilot-agents'
  | 'usage'
  | 'office-apps'
  | 'spo-audit'
  | 'web-traffic'
  | 'calls'
  | 'emails';

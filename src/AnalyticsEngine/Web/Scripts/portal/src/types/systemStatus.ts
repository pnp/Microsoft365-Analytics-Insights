// Mirrors Web/Models/SystemStatusApiModel.cs (returned by api/SystemStatus).

/**
 * What a figure counts. Mirrors `DataFigureKinds` in SystemStatusApiModel.cs - stable keys, not display
 * text: the catalog writes the sentence for each (`overview.figureKind.*`).
 * - `inventory`: things that exist now (people, sites, teams).
 * - `retainedActivity`: every activity record still held, since the earliest one retained.
 * - `window`: activity in the last `windowDays` days only.
 */
export type DataFigureKind = 'inventory' | 'retainedActivity' | 'window';

export interface NamedCount {
  /** Stable identifier for the figure (e.g. "auditEvents"); drives the icon, independent of the label. */
  key: string;
  name: string;
  /** Null when the figure couldn't be counted just now; the key still arrives so the tile keeps its place. */
  count: number | null;
  /** One short line saying where the number comes from. */
  hint: string | null;
  /**
   * What the number counts. A string, not `DataFigureKind`, because a newer API can send a kind this
   * build does not know - which is then shown without a kind line rather than a wrong one.
   */
  kind?: string;
  /** For a `window` figure, how many days back it counts. */
  windowDays?: number;
  /** For activity, the earliest record still held (UTC). Absent when it could not be read cheaply. */
  earliestUtc?: string;
  /** For activity, the newest record held (UTC) - a date in the data, not when an import last ran. */
  newestUtc?: string;
  /** When the import that keeps this figure current last completed (UTC). Only for imports that record it. */
  lastRefreshUtc?: string;
}

/**
 * The part of api/SystemStatus every signed-in reader gets - the Insights overview's figures. Mirrors
 * SystemStatusInsightsModel. A reader without the Administration permission receives only these.
 */
export interface SystemStatusInsights {
  buildLabel: string | null;
  /** Record counts, limited to the figures whose import is switched on for this deployment. */
  dataCounts: NamedCount[];
  /** Friendly names of the imports switched on for this deployment. */
  enabledImports: string[];
  /** False when the import settings couldn't be read, in which case every figure is shown. */
  importSettingsKnown: boolean;
}

/**
 * The whole reply, for a reader holding the Administration permission. Everything beyond
 * `SystemStatusInsights` is absent - not false or null - for anyone else, so only the Administration
 * area may read it.
 */
export interface SystemStatus extends SystemStatusInsights {
  hasValidConfig: boolean;
  webhookEndpointUrl: string | null;
  callsImportEnabled: boolean;
  /** Disabled | Active | Missing | Error | MissingRuntimeSecret */
  callWebhookState: string;
  callWebhookExpiry: string | null;
  callWebhookStatusDetail: string | null;
  webAppConfigSQL: string | null;
  /** The storage account holding the runtime state table (account name only); null when not configured. */
  webAppConfigStorage: string | null;
  webAppConfigCognitive: string | null;
  cognitiveServiceEnabled: boolean;
  webAppConfigServiceBus: string | null;
}

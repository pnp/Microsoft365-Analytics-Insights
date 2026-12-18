import { translateActive } from '../i18n/runtime';
import { withExcelCsvLocale } from './reportCsvExport';
import type { TranslationKey } from '../i18n/catalog';
import type { TranslationValues } from '../i18n/translate';
import {
  apiFetch,
  PortalPermissionError,
  REPORT_SCOPE_ERROR_KEYS,
  ReportScopeError,
  SessionExpiredError,
  UnexpectedServerError,
} from './http';
import type {
  AdoptionFilterOptions,
  CopilotAdoptionAvailability,
  CopilotAdoptionSummary,
  AdoptionProgress,
  CoworkFilters,
  CoworkReadinessPage,
  LicenceOpportunityPage,
  LicensedUserFilters,
  LicensedUserPage,
  OpportunityFilters,
} from '../types/copilotAdoption';
import type { DateRange } from '../types/licenceActivity';

const baseUrl = (): string =>
  window.o365AnalyticsCopilotAdoptionAPI ?? `${window.location.origin}/api/CopilotAdoption`;

/**
 * HTTP 202 from any adoption endpoint means "the analysis is still running, poll me".
 *
 * The analysis is a single shared, cached computation on the server, and on a large tenant it can
 * legitimately take longer than the ~230s at which Azure App Service kills a request - so the server
 * answers 202 rather than holding the connection open until the platform drops it. See issue #360.
 */
const STILL_BUILDING = 202;

/** Fallback poll interval when the server doesn't say. The server normally supplies one. */
const DEFAULT_RETRY_SECONDS = 5;

/**
 * How long the client keeps polling before giving up. Generous, because the first analysis on a large
 * tenant is genuinely slow, but bounded so a permanently broken backend cannot spin for ever.
 */
const POLL_CEILING_MS = 10 * 60 * 1000;

export interface AdoptionLoadOptions {
  onProgress?: (progress: AdoptionProgress) => void;
  after?: string;
  generationId?: string;
}

/** The catalog key, and its values, that a failure is worded from. */
export interface AdoptionWording {
  key: TranslationKey;
  values?: TranslationValues;
}

/**
 * A failure as a page keeps it in state: its wording, or the text of an error the portal did not word
 * (the browser's own network error). Never the translated sentence - that stays in the language the
 * request failed in, and a reader who then switches language would read it in the old one.
 */
export type AdoptionFailure = AdoptionWording | { text: string };

export class AdoptionRequestError extends Error {
  /** What the message was worded from, so it can be worded again in the language being read. */
  readonly wording?: AdoptionWording;

  constructor(message: string | AdoptionWording, readonly status?: number, readonly retryAfterSeconds = 0) {
    super(typeof message === 'string' ? message : translateActive(message.key, message.values));
    this.name = 'AdoptionRequestError';
    if (typeof message !== 'string') this.wording = message;
  }
}

const GENERATION_CHANGED: AdoptionWording = { key: 'copilotAdoption.error.generationChanged' };

export class AdoptionGenerationChangedError extends Error {
  readonly wording = GENERATION_CHANGED;

  constructor() {
    super(translateActive(GENERATION_CHANGED.key));
    this.name = 'AdoptionGenerationChangedError';
  }
}

/**
 * What a page keeps when a Copilot Adoption request fails.
 *
 * Every error the portal words itself is kept as its catalog key: this module's own, and those
 * `apiFetch` throws for an expired session, a missing permission, a report filter that cannot be
 * applied and a server fault. Anything else that is an `Error` keeps its own text; anything that is
 * not gets `fallbackKey`.
 */
export function adoptionFailure(error: unknown, fallbackKey: TranslationKey): AdoptionFailure {
  if ((error instanceof AdoptionRequestError || error instanceof AdoptionGenerationChangedError) && error.wording) {
    return error.wording;
  }
  if (error instanceof SessionExpiredError) return { key: 'errors.http.sessionExpired' };
  if (error instanceof PortalPermissionError) {
    return {
      key: error.permission === 'administration'
        ? 'access.permissionRequired.administration'
        : 'access.permissionRequired.seePii',
    };
  }
  if (error instanceof ReportScopeError) {
    const key = REPORT_SCOPE_ERROR_KEYS.get(error.code);
    if (key) return { key };
  }
  if (error instanceof UnexpectedServerError) return { key: 'errors.http.unexpected', values: { errorId: error.errorId } };
  if (error instanceof Error && error.message) return { text: error.message };
  return { key: fallbackKey };
}

/** A kept failure, in the language the reader is reading now. */
export function adoptionFailureText(
  t: (key: TranslationKey, values?: TranslationValues) => string,
  failure: AdoptionFailure,
): string {
  return 'key' in failure ? t(failure.key, failure.values) : failure.text;
}

export function canRetryAdoptionRequest(error: unknown): boolean {
  if (error instanceof PortalPermissionError || error instanceof SessionExpiredError || error instanceof ReportScopeError) return false;
  return !(error instanceof AdoptionRequestError) || error.status === undefined || error.status === 429 || error.status >= 500;
}

const delay = (ms: number, signal?: AbortSignal): Promise<void> =>
  new Promise((resolve, reject) => {
    if (signal?.aborted) {
      reject(new DOMException('Aborted', 'AbortError'));
      return;
    }

    const timer = setTimeout(() => {
      signal?.removeEventListener('abort', onAbort);
      resolve();
    }, ms);

    const onAbort = (): void => {
      clearTimeout(timer);
      reject(new DOMException('Aborted', 'AbortError'));
    };

    signal?.addEventListener('abort', onAbort, { once: true });
  });

async function getJson<T>(
  path: string, failureKey: TranslationKey, signal?: AbortSignal, options?: AdoptionLoadOptions,
): Promise<T> {
  const giveUpAt = Date.now() + POLL_CEILING_MS;

  // The server names the analysis run each 202 is waiting on. Quoted in the give-up message, it lets a
  // screenshot identify that exact run in Application Insights instead of leaving the operator to guess
  // from timestamps. Kept from the LATEST 202, because a later poll can be waiting on a newer run.
  let runId: string | undefined;

  for (;;) {
    const response = await apiFetch(`${baseUrl()}${path}`, {
      method: 'GET',
      headers: { Accept: 'application/json' },
      signal,
    });

    if (response.status === STILL_BUILDING) {
      // Deliberately NOT treated as success: 202 is 2xx, so `response.ok` is true and parsing it as the
      // model would hand the page a "building" envelope where it expected data.
      const body = (await response.json().catch(() => null)) as {
        retryAfterSeconds?: number;
        runId?: string;
        progress?: AdoptionProgress;
      } | null;
      if (typeof body?.runId === 'string' && body.runId.length > 0) runId = body.runId;
      if (body?.progress) options?.onProgress?.(body.progress);
      const waitMs = (body?.retryAfterSeconds ?? DEFAULT_RETRY_SECONDS) * 1000;

      if (Date.now() + waitMs >= giveUpAt) {
        throw new AdoptionRequestError(
          runId
            ? { key: 'errors.copilotAdoption.analysisStillRunningWithReference', values: { runId } }
            : { key: 'errors.copilotAdoption.analysisStillRunning' },
        );
      }

      // Abortable, so unmounting the page or changing the period actually STOPS the loop. A plain
      // `cancelled` flag would only suppress the state update and leave this polling for ten minutes.
      await delay(waitMs, signal);
      continue;
    }

    if (!response.ok) {
      const body = (await response.clone().json().catch(() => null)) as { code?: unknown; retryAfterSeconds?: number } | null;
      if (typeof body?.code === 'string' && body.code.startsWith('copilotAdoption.error.')) {
        throw new AdoptionRequestError({ key: body.code as TranslationKey }, response.status, body.retryAfterSeconds);
      }
      throw new AdoptionRequestError({ key: failureKey, values: { status: response.status } }, response.status);
    }

    const generationId = response.headers.get('X-CopilotAdoption-GenerationId');
    if (options?.generationId && generationId && generationId !== options.generationId)
      throw new AdoptionGenerationChangedError();
    // Asked for the replacement of `after`, and handed `after` itself: the replacement ended without being published
    // and the server kept the previous report, as it does once a replacement is no longer running.
    if (options?.after && generationId === options.after)
      throw new AdoptionRequestError({ key: 'copilotAdoption.error.rebuildNotCompleted' });
    return response.json() as Promise<T>;
  }
}

/** Common query parameters: every endpoint is scoped by the window and the seat-licence selection. */
function scopeParams(windowDays: number, seatLicenceTypeIds?: number[], dateRange?: DateRange | null): URLSearchParams {
  const params = new URLSearchParams({ windowDays: String(windowDays) });
  if (dateRange) {
    params.set('from', dateRange.from);
    params.set('to', dateRange.to);
  }
  if (seatLicenceTypeIds && seatLicenceTypeIds.length > 0) {
    params.set('seatLicenceTypeIds', seatLicenceTypeIds.join(','));
  }
  return params;
}

/** Adds the licensed-user filter state to a parameter set. */
function applyLicensedUserFilters(params: URLSearchParams, filters: LicensedUserFilters): URLSearchParams {
  if (filters.search.trim()) params.set('search', filters.search.trim());
  if (filters.bands.length > 0) params.set('bands', filters.bands.join(','));
  if (filters.actions.length > 0) params.set('actions', filters.actions.join(','));
  if (filters.userFilter) params.set('userFilter', filters.userFilter);
  if (filters.reclaimEligibility) params.set('reclaimEligibility', filters.reclaimEligibility);
  if (filters.coworkOnly) params.set('coworkOnly', 'true');
  if (filters.disabledOnly) params.set('disabledOnly', 'true');
  params.set('sortBy', filters.sortBy);
  params.set('sortDesc', String(filters.sortDesc));
  return params;
}

/** Adds the licence-opportunity filter state to a parameter set. */
function applyOpportunityFilters(params: URLSearchParams, filters: OpportunityFilters): URLSearchParams {
  if (filters.search.trim()) params.set('search', filters.search.trim());
  if (filters.userFilter) params.set('userFilter', filters.userFilter);
  if (filters.recommendedOnly) params.set('recommendedOnly', 'true');
  if (filters.existingCopilotUsersOnly) params.set('existingCopilotUsersOnly', 'true');
  params.set('sortBy', filters.sortBy);
  params.set('sortDesc', String(filters.sortDesc));
  return params;
}

/** Adds the Cowork readiness filter state to a parameter set. */
function applyCoworkFilters(params: URLSearchParams, filters: CoworkFilters): URLSearchParams {
  if (filters.search.trim()) params.set('search', filters.search.trim());
  if (filters.tiers.length > 0) params.set('tiers', filters.tiers.join(','));
  if (filters.userFilter) params.set('userFilter', filters.userFilter);
  if (filters.recommendedOnly) params.set('recommendedOnly', 'true');
  if (filters.coworkUsersOnly) params.set('coworkUsersOnly', 'true');
  if (filters.prospectiveOnly) params.set('prospectiveOnly', 'true');
  params.set('sortBy', filters.sortBy);
  params.set('sortDesc', String(filters.sortDesc));
  return params;
}

export function fetchAdoptionAvailability(signal?: AbortSignal): Promise<CopilotAdoptionAvailability> {
  return getJson<CopilotAdoptionAvailability>('/availability', 'errors.copilotAdoption.availabilityFailed', signal);
}

/**
 * The summary, narrowed by the page-wide scope.
 *
 * `userFilter` is the serialised user filter (`serializeUserFilter`) - Entra ID attributes and custom
 * organisations. The server re-scores the cached analysis for the people it matches, so the figures
 * are recomputed rather than merely hidden, and echoes back the filter it applied.
 */
export function fetchAdoptionSummary(
  windowDays: number,
  seatLicenceTypeIds?: number[],
  signal?: AbortSignal,
  emailDomain?: string | null,
  userFilter?: string | null,
  dateRange?: DateRange | null,
  options?: AdoptionLoadOptions,
): Promise<CopilotAdoptionSummary> {
  const params = scopeParams(windowDays, seatLicenceTypeIds, dateRange);
  if (emailDomain) params.set('emailDomain', emailDomain);
  if (userFilter) params.set('userFilter', userFilter);
  if (options?.onProgress) params.set('includeProgress', 'true');
  if (options?.after) params.set('after', options.after);
  return getJson<CopilotAdoptionSummary>(
    `/summary?${params}`,
    'errors.copilotAdoption.summaryFailed',
    signal,
    options,
  );
}

/**
 * The filter drop-down options.
 *
 * Deliberately NOT narrowed by the current email-domain filter: this is the list that filter is
 * chosen from, so narrowing it would leave the selected domain as the only option and make the
 * filter impossible to change.
 */
export function fetchAdoptionFilters(
  windowDays: number,
  seatLicenceTypeIds?: number[],
  signal?: AbortSignal,
  dateRange?: DateRange | null,
  options?: AdoptionLoadOptions,
): Promise<AdoptionFilterOptions> {
  return getJson<AdoptionFilterOptions>(
    `/filters?${scopeParams(windowDays, seatLicenceTypeIds, dateRange)}`,
    'errors.copilotAdoption.filtersFailed',
    signal,
    options,
  );
}

export function fetchLicensedUsers(
  windowDays: number,
  filters: LicensedUserFilters,
  skip: number,
  take: number,
  seatLicenceTypeIds?: number[],
  signal?: AbortSignal,
  dateRange?: DateRange | null,
  options?: AdoptionLoadOptions,
): Promise<LicensedUserPage> {
  const params = applyLicensedUserFilters(scopeParams(windowDays, seatLicenceTypeIds, dateRange), filters);
  params.set('skip', String(skip));
  params.set('take', String(take));

  return getJson<LicensedUserPage>(`/licensed-users?${params}`, 'errors.copilotAdoption.licensedUsersFailed', signal, options);
}

export function fetchOpportunities(
  windowDays: number,
  filters: OpportunityFilters,
  skip: number,
  take: number,
  seatLicenceTypeIds?: number[],
  signal?: AbortSignal,
  dateRange?: DateRange | null,
  options?: AdoptionLoadOptions,
): Promise<LicenceOpportunityPage> {
  const params = applyOpportunityFilters(scopeParams(windowDays, seatLicenceTypeIds, dateRange), filters);
  params.set('skip', String(skip));
  params.set('take', String(take));

  return getJson<LicenceOpportunityPage>(`/opportunities?${params}`, 'errors.copilotAdoption.opportunitiesFailed', signal, options);
}

export function fetchCowork(
  windowDays: number,
  filters: CoworkFilters,
  skip: number,
  take: number,
  seatLicenceTypeIds?: number[],
  signal?: AbortSignal,
  dateRange?: DateRange | null,
  options?: AdoptionLoadOptions,
): Promise<CoworkReadinessPage> {
  const params = applyCoworkFilters(scopeParams(windowDays, seatLicenceTypeIds, dateRange), filters);
  params.set('skip', String(skip));
  params.set('take', String(take));

  return getJson<CoworkReadinessPage>(`/cowork?${params}`, 'errors.copilotAdoption.coworkFailed', signal, options);
}

export function fetchAdoptionSql(
  windowDays: number,
  seatLicenceTypeIds?: number[],
  signal?: AbortSignal,
  dateRange?: DateRange | null,
  options?: AdoptionLoadOptions,
): Promise<Record<string, string>> {
  return getJson<Record<string, string>>(
    `/sql?${scopeParams(windowDays, seatLicenceTypeIds, dateRange)}`,
    'errors.copilotAdoption.queriesFailed',
    signal,
    options,
  );
}

export async function rebuildAdoption(
  windowDays: number, expectedGenerationId: string, signal?: AbortSignal,
  userFilter?: string | null, dateRange?: DateRange | null,
): Promise<{ generationId: string; progress?: AdoptionProgress }> {
  const params = scopeParams(windowDays, undefined, dateRange);
  if (userFilter) params.set('userFilter', userFilter);
  const response = await apiFetch(`${baseUrl()}/rebuild?${params}`, {
    method: 'POST',
    headers: { Accept: 'application/json', 'Content-Type': 'application/json' },
    body: JSON.stringify({ expectedGenerationId }),
    signal,
  });
  const body = await response.json().catch(() => null) as {
    generationId: string; progress?: AdoptionProgress; code?: string; retryAfterSeconds?: number;
  } | null;
  if (!response.ok) {
    const key = typeof body?.code === 'string' && body.code.startsWith('copilotAdoption.error.')
      ? body.code as TranslationKey : 'copilotAdoption.error.rebuildFailed';
    throw new AdoptionRequestError({ key }, response.status, body?.retryAfterSeconds);
  }
  if (!body || typeof body.generationId !== 'string')
    throw new AdoptionRequestError({ key: 'copilotAdoption.error.rebuildFailed' });
  return body;
}

/**
 * URL of the CSV export for the current filters.
 *
 * Returned as a URL for a plain link rather than fetched and turned into a blob, so the browser's
 * own download UI handles it and the session cookie is sent automatically. The export takes the
 * same filter parameters as the list, so the file always matches what is on screen.
 */
export function licensedUsersExportUrl(
  windowDays: number,
  filters: LicensedUserFilters,
  seatLicenceTypeIds?: number[],
  dateRange?: DateRange | null,
  excelLocale?: string,
): string {
  const params = applyLicensedUserFilters(scopeParams(windowDays, seatLicenceTypeIds, dateRange), filters);
  return `${baseUrl()}/licensed-users/export?${withExcelCsvLocale(params, excelLocale)}`;
}

export function opportunitiesExportUrl(
  windowDays: number,
  filters: OpportunityFilters,
  seatLicenceTypeIds?: number[],
  dateRange?: DateRange | null,
  excelLocale?: string,
): string {
  const params = applyOpportunityFilters(scopeParams(windowDays, seatLicenceTypeIds, dateRange), filters);
  return `${baseUrl()}/opportunities/export?${withExcelCsvLocale(params, excelLocale)}`;
}

/**
 * URL of the Cowork candidate CSV export.
 *
 * This file is a spending-policy scoping list: Cowork access is granted by a spending policy scoped
 * to users or groups, so the useful artefact is a list of UPNs with each one's justification next to
 * it. Takes the same filters as the list, so the file always matches what is on screen.
 */
export function coworkExportUrl(
  windowDays: number,
  filters: CoworkFilters,
  seatLicenceTypeIds?: number[],
  dateRange?: DateRange | null,
  excelLocale?: string,
): string {
  const params = applyCoworkFilters(scopeParams(windowDays, seatLicenceTypeIds, dateRange), filters);
  return `${baseUrl()}/cowork/export?${withExcelCsvLocale(params, excelLocale)}`;
}

/**
 * URL of the full Excel workbook export.
 *
 * The whole report - every figure, table and chart on the page - in one .xlsx, built from the same
 * cached analysis the screen is rendered from. Its purpose is the point-in-time snapshot: run it
 * before an enablement programme starts and again afterwards, and the two files are directly
 * comparable in a way a screenshot never is.
 *
 * The file records the period, every threshold and the product build that produced it, and carries
 * a machine-readable "Snapshot facts" sheet so the two can be diffed with a formula rather than by
 * eye.
 *
 * `timeSaved` carries the reader's own Cowork time-saved assumptions (see
 * `timeSavedExportParams`). They live in the browser only, so without them a customised page would
 * download a workbook modelling different hours from the ones on screen.
 */
export function workbookExportUrl(
  windowDays: number,
  seatLicenceTypeIds?: number[],
  emailDomain?: string | null,
  timeSaved?: Record<string, string>,
  userFilter?: string | null,
  dateRange?: DateRange | null,
): string {
  const params = scopeParams(windowDays, seatLicenceTypeIds, dateRange);
  if (emailDomain) params.set('emailDomain', emailDomain);
  if (userFilter) params.set('userFilter', userFilter);
  for (const [name, value] of Object.entries(timeSaved ?? {})) params.set(name, value);
  return `${baseUrl()}/export/workbook?${params}`;
}

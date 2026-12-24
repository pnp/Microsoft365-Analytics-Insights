import { translateActive } from '../i18n/runtime';
import type { TranslationKey } from '../i18n/catalog';
import type { Language } from '../i18n/languages';
import { apiFetch } from './http';
import { filenameFromResponse, saveBlob } from './download';
import type {
  LicenceActivityAvailability,
  LicenceActivityOverview,
  LicenceActivityUsers,
  LicenceActivityView,
  LicenceViewParams,
  OverviewParams,
  UsersParams,
} from '../types/licenceActivity';

const baseUrl = (): string =>
  window.o365AnalyticsLicenceActivityAPI ?? `${window.location.origin}/api/LicenceActivity`;

/**
 * How a Licence-activity request failed, so callers can react to the case rather than a raw status.
 *   - `busy`       503: reporting capacity is busy or a report load failed. This tool does NOT poll;
 *                       the UI offers a manual "Try again".
 *   - `expired`    410/409/404: the cached figures the request referenced are gone, superseded, or no
 *                       longer contain that licence. The caller must NOT silently re-query - it must
 *                       tell the user to refresh so the exported file always matches the screen.
 *   - `forbidden`  403: sign-in was rejected for this request (e.g. by the site's own access rules).
 *                       The report itself imposes no extra permission of its own.
 *   - `precondition` 412: the user details import is switched off on this deployment.
 *   - `badRequest` 400: an invalid parameter (e.g. a range outside 7..180 days).
 *   - `http`       anything else.
 */
export type LicenceActivityErrorKind =
  | 'busy'
  | 'expired'
  | 'forbidden'
  | 'precondition'
  | 'badRequest'
  | 'http';

/** A typed failure from the Licence-activity API, carrying the server's own message when it sent one. */
export class LicenceActivityApiError extends Error {
  readonly kind: LicenceActivityErrorKind;
  readonly status: number;

  constructor(kind: LicenceActivityErrorKind, status: number, message: string) {
    super(message);
    this.name = 'LicenceActivityApiError';
    this.kind = kind;
    this.status = status;
  }
}

type LicenceActivityFailureKeys = {
  busy: TranslationKey;
  forbidden: TranslationKey;
  http: TranslationKey;
};

const AVAILABILITY_FAILURE_KEYS: LicenceActivityFailureKeys = {
  busy: 'errors.licenceActivity.availabilityBusy',
  forbidden: 'errors.licenceActivity.availabilityForbidden',
  http: 'errors.licenceActivity.availabilityFailed',
};

const OVERVIEW_FAILURE_KEYS: LicenceActivityFailureKeys = {
  busy: 'errors.licenceActivity.overviewBusy',
  forbidden: 'errors.licenceActivity.overviewForbidden',
  http: 'errors.licenceActivity.overviewFailed',
};

const USERS_FAILURE_KEYS: LicenceActivityFailureKeys = {
  busy: 'errors.licenceActivity.usersBusy',
  forbidden: 'errors.licenceActivity.usersForbidden',
  http: 'errors.licenceActivity.usersFailed',
};

const EXPORT_FAILURE_KEYS: LicenceActivityFailureKeys = {
  busy: 'errors.licenceActivity.excelExportBusy',
  forbidden: 'errors.licenceActivity.excelExportForbidden',
  http: 'errors.licenceActivity.excelExportFailed',
};

function kindForStatus(status: number): LicenceActivityErrorKind {
  switch (status) {
    case 503:
      return 'busy';
    case 410:
    case 409:
    case 404:
      return 'expired';
    case 403:
      return 'forbidden';
    case 412:
      return 'precondition';
    case 400:
      return 'badRequest';
    default:
      return 'http';
  }
}

function fallbackMessage(kind: LicenceActivityErrorKind, status: number, keys: LicenceActivityFailureKeys): string {
  switch (kind) {
    case 'busy':
      return translateActive(keys.busy);
    case 'expired':
      return translateActive('errors.licenceActivity.figuresExpired');
    case 'forbidden':
      return translateActive(keys.forbidden);
    case 'precondition':
      return translateActive('errors.licenceActivity.userDetailsImportOff');
    case 'badRequest':
      return translateActive('errors.licenceActivity.badRequest');
    default:
      return translateActive(keys.http, { status });
  }
}

export const ERROR_CODE_KEYS: Record<string, TranslationKey> = {
  licenceNotOnScreen: 'errors.licenceActivity.licenceNotOnScreen',
  summaryUsersMismatch: 'errors.licenceActivity.summaryUsersMismatch',
  figuresExpiredForAction: 'errors.licenceActivity.figuresExpiredForAction',
  figuresExpired: 'errors.licenceActivity.figuresExpired',
  anotherReportPreparing: 'errors.licenceActivity.anotherReportPreparing',
  licenceReportingBusy: 'errors.licenceActivity.licenceReportingBusy',
  userDetailsImportOff: 'errors.licenceActivity.userDetailsImportOffSpecific',
  invalidRequest: 'errors.licenceActivity.invalidRequest',
  supplyBothDates: 'errors.licenceActivity.validation.supplyBothDates',
  dateRange: 'errors.licenceActivity.validation.dateRange',
  earliestDate: 'errors.licenceActivity.validation.earliestDate',
  invalidIds: 'errors.licenceActivity.validation.invalidIds',
  invalidWorkload: 'errors.licenceActivity.validation.invalidWorkload',
  invalidSort: 'errors.licenceActivity.validation.invalidSort',
  invalidPaging: 'errors.licenceActivity.validation.invalidPaging',
  invalidSearch: 'errors.licenceActivity.validation.invalidSearch',
  dateFormat: 'errors.licenceActivity.validation.dateFormat',
  loadFailed: 'errors.licenceActivity.loadFailed',
};

/** Reads the server's error body without consuming the original response. */
async function readServerError(response: Response): Promise<{ code?: string; message?: string; reference?: string } | null> {
  try {
    const body = (await response.clone().json()) as { code?: unknown; message?: unknown; reference?: unknown } | null;
    if (!body) return null;
    return {
      code: typeof body.code === 'string' ? body.code : undefined,
      message: typeof body.message === 'string' ? body.message : undefined,
      reference: typeof body.reference === 'string' ? body.reference : undefined,
    };
  } catch {
    return null;
  }
}

/** Turns a non-OK response into a typed error, preferring catalogued text for known states. */
async function errorFor(response: Response, keys: LicenceActivityFailureKeys): Promise<LicenceActivityApiError> {
  const kind = kindForStatus(response.status);
  const serverError = await readServerError(response);
  const codeKey = serverError?.code ? ERROR_CODE_KEYS[serverError.code] : undefined;
  const message = codeKey
    // `reference` is the failed run's id (loadFailed): a fact the admin quotes when reporting the failure.
    ? translateActive(codeKey, { reference: serverError?.reference ?? '' })
    : kind === 'http'
      ? serverError?.message ?? fallbackMessage(kind, response.status, keys)
      : fallbackMessage(kind, response.status, keys);
  return new LicenceActivityApiError(kind, response.status, message);
}

async function getJson<T>(path: string, failureKeys: LicenceActivityFailureKeys, signal?: AbortSignal): Promise<T> {
  const response = await apiFetch(`${baseUrl()}${path}`, {
    method: 'GET',
    headers: { Accept: 'application/json' },
    signal,
  });

  if (!response.ok) {
    throw await errorFor(response, failureKeys);
  }

  return response.json() as Promise<T>;
}

/** Which parts of the tool this deployment can show, and the allowed window bounds. */
export function fetchAvailability(signal?: AbortSignal): Promise<LicenceActivityAvailability> {
  return getJson<LicenceActivityAvailability>('/availability', AVAILABILITY_FAILURE_KEYS, signal);
}

function overviewQuery(params: OverviewParams): URLSearchParams {
  const qs = new URLSearchParams({ from: params.from, to: params.to });
  // == null covers null and undefined; 0 is a valid demographic id ("unknown" bucket) and must survive.
  if (params.departmentId != null) qs.set('departmentId', String(params.departmentId));
  if (params.countryId != null) qs.set('countryId', String(params.countryId));
  return qs;
}

/** The executive overview: licence assignments, five workload distributions and per-workload coverage. */
export function fetchOverview(params: OverviewParams, signal?: AbortSignal): Promise<LicenceActivityOverview> {
  return getJson<LicenceActivityOverview>(
    `/overview?${overviewQuery(params)}`,
    OVERVIEW_FAILURE_KEYS,
    signal,
  );
}

function usersQuery(params: UsersParams): URLSearchParams {
  const qs = new URLSearchParams({ overviewId: params.overviewId });
  // No licence = everyone holding any licence; the server ranks across the whole licensed population.
  if (params.licenceTypeId != null) qs.set('licenceTypeId', String(params.licenceTypeId));
  qs.set('workload', params.workload);
  qs.set('top', String(params.top));
  qs.set('sort', params.sort);
  qs.set('direction', params.direction);
  qs.set('page', String(params.page));
  qs.set('pageSize', String(params.pageSize));
  if (params.search && params.search.trim()) qs.set('search', params.search.trim());
  return qs;
}

/**
 * The users list for the selected licence (or everyone holding a licence): one request returns the
 * bounded most/least active lists and the current browse page together.
 */
export function fetchUsers(params: UsersParams, signal?: AbortSignal): Promise<LicenceActivityUsers> {
  return getJson<LicenceActivityUsers>(`/users?${usersQuery(params)}`, USERS_FAILURE_KEYS, signal);
}

export function fetchLicenceView(params: LicenceViewParams, signal?: AbortSignal): Promise<LicenceActivityView> {
  const qs = new URLSearchParams({
    overviewId: params.overviewId,
    hideUnassigned: String(params.hideUnassigned),
    sort: params.sort,
    direction: params.direction,
    language: params.language,
  });
  if (params.search && params.search.trim()) qs.set('search', params.search.trim());
  if (params.licenceTypeId != null) qs.set('licenceTypeId', String(params.licenceTypeId));
  if (params.compareWithId != null) qs.set('compareWithId', String(params.compareWithId));
  return getJson<LicenceActivityView>(`/view?${qs}`, OVERVIEW_FAILURE_KEYS, signal);
}

export type ExportParams = {
  overviewId: string;
  language: Language;
} & (
  | { tab: 'licences'; viewId?: string }
  | { tab: 'people'; usersId: string }
  | { tab: 'byDemographic' }
);

/**
 * Downloads the Excel snapshot of the current report.
 *
 * Fetched and saved as a blob rather than pointed at with a plain `<a href>` DELIBERATELY: the server
 * answers 410 when a referenced snapshot has expired and 409 when the users and overview snapshots no
 * longer match, and we must surface that as "refresh the page" instead of letting the browser show a
 * raw error. The backend uses the exact cached view of the selected tab and does not re-run analysis.
 */
export async function downloadExport(params: ExportParams, signal?: AbortSignal): Promise<void> {
  const qs = new URLSearchParams({ overviewId: params.overviewId, tab: params.tab, language: params.language });
  if (params.tab === 'people') qs.set('usersId', params.usersId);
  if (params.tab === 'licences' && params.viewId) qs.set('viewId', params.viewId);

  const response = await apiFetch(`${baseUrl()}/export?${qs}`, {
    method: 'GET',
    headers: { Accept: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet' },
    signal,
  });

  if (!response.ok) {
    throw await errorFor(response, EXPORT_FAILURE_KEYS);
  }

  // Belt and braces: never save a JSON error body as an .xlsx. The server returns the spreadsheet
  // content type on success; anything JSON here is an error that leaked as 200, so surface it
  // visibly rather than handing the user a "workbook" that is really an error document.
  const contentType = response.headers.get('Content-Type') ?? '';
  if (contentType.includes('application/json')) {
    throw await errorFor(response, EXPORT_FAILURE_KEYS);
  }

  const blob = await response.blob();
  saveBlob(blob, filenameFromResponse(response) ?? 'licence-activity.xlsx');
}

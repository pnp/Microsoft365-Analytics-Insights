import { translateActive } from '../i18n/runtime';
import type { TranslationKey } from '../i18n/catalog';
import type { Language } from '../i18n/languages';
import { apiFetch } from './http';
import { filenameFromResponse, saveBlob } from './download';
import { reportCsvQuery, type ReportCsvExportOptions } from './reportCsvExport';
import type {
  TeamsAdoption,
  TeamsAvailability,
  TeamsCollaboration,
  TeamsConversations,
  TeamsExportSection,
  TeamsGrouping,
  TeamsMeetings,
  TeamsOverview,
  TeamsPeople,
  TeamsTab,
} from '../types/teamsExplorer';

const baseUrl = (): string => `${window.location.origin}/api/TeamsExplorer`;

const TEAMS_EXPORT_FAILURE_KEYS: Record<TeamsExportSection, TranslationKey> = {
  people: 'errors.teamsExplorer.exportPeopleFailed',
  dormant: 'errors.teamsExplorer.exportDormantFailed',
  teams: 'errors.teamsExplorer.exportTeamsFailed',
  channels: 'errors.teamsExplorer.exportChannelsFailed',
  adoption: 'errors.teamsExplorer.exportAdoptionFailed',
};

async function getJson<T>(path: string, failureKey: TranslationKey, signal?: AbortSignal): Promise<T> {
  const response = await apiFetch(`${baseUrl()}/${path}`, {
    method: 'GET',
    headers: { Accept: 'application/json' },
    signal,
  });

  if (!response.ok) {
    throw new Error(translateActive(failureKey, { status: response.status }));
  }

  return response.json() as Promise<T>;
}

/** Which Teams data sources are switched on, and what to tell the admin about the ones that are not. */
export function fetchTeamsAvailability(signal?: AbortSignal): Promise<TeamsAvailability> {
  return getJson<TeamsAvailability>('availability', 'errors.teamsExplorer.dataSourcesFailed', signal);
}

export function fetchTeamsOverview(days: number, signal?: AbortSignal): Promise<TeamsOverview> {
  return getJson<TeamsOverview>(`overview?days=${days}`, 'errors.teamsExplorer.overviewFailed', signal);
}

export function fetchTeamsAdoption(
  days: number,
  groupBy: TeamsGrouping,
  signal?: AbortSignal,
): Promise<TeamsAdoption> {
  const qs = new URLSearchParams({ days: String(days), groupBy });
  return getJson<TeamsAdoption>(`adoption?${qs}`, 'errors.teamsExplorer.adoptionFailed', signal);
}

export function fetchTeamsMeetings(days: number, signal?: AbortSignal): Promise<TeamsMeetings> {
  return getJson<TeamsMeetings>(`meetings?days=${days}`, 'errors.teamsExplorer.meetingsFailed', signal);
}

export function fetchTeamsCollaboration(days: number, signal?: AbortSignal): Promise<TeamsCollaboration> {
  return getJson<TeamsCollaboration>(`collaboration?days=${days}`, 'errors.teamsExplorer.collaborationFailed', signal);
}

export function fetchTeamsConversations(days: number, signal?: AbortSignal): Promise<TeamsConversations> {
  return getJson<TeamsConversations>(`conversations?days=${days}`, 'errors.teamsExplorer.conversationsFailed', signal);
}

export function fetchTeamsPeople(days: number, signal?: AbortSignal): Promise<TeamsPeople> {
  return getJson<TeamsPeople>(`people?days=${days}`, 'errors.teamsExplorer.peopleFailed', signal);
}

export async function downloadTeamsWorkbook(
  tab: TeamsTab, days: number, groupBy: TeamsGrouping, language: Language, signal: AbortSignal,
): Promise<void> {
  const qs = new URLSearchParams({ days: String(days), language });
  if (tab === 'adoption') qs.set('groupBy', groupBy);
  const mime = 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet';
  const response = await apiFetch(`${baseUrl()}/workbook/${tab}?${qs}`, { headers: { Accept: mime }, signal });
  if (!response.ok || response.headers.get('Content-Type')?.split(';')[0] !== mime) {
    throw new Error(translateActive('teamsExplorer.excel.failed'));
  }
  const blob = await response.blob();
  if (!signal.aborted) saveBlob(blob, filenameFromResponse(response) ?? translateActive('teamsExplorer.excel.fileName'));
}

/**
 * Downloads one section as CSV.
 *
 * Fetched and saved as a blob rather than pointed at with a plain `<a href>`, for the same reason
 * the Licence activity export is: a plain link cannot send the `X-Requested-With` header `apiFetch`
 * uses, so an expired session would answer with a redirect to the sign-in page and the browser
 * would helpfully save that HTML as a `.csv`.
 */
export async function downloadTeamsExport(
  section: TeamsExportSection,
  days: number,
  groupBy: TeamsGrouping,
  options: ReportCsvExportOptions = {},
): Promise<void> {
  const qs = reportCsvQuery({ days: String(days), groupBy }, options);

  const response = await apiFetch(`${baseUrl()}/export/${section}?${qs}`, {
    method: 'GET',
    headers: { Accept: 'text/csv' },
    signal: options.signal,
  });

  if (!response.ok) {
    throw new Error(translateActive(TEAMS_EXPORT_FAILURE_KEYS[section], { status: response.status }));
  }

  const blob = await response.blob();
  saveBlob(blob, filenameFromResponse(response) ?? `teams-${section}.csv`);
}

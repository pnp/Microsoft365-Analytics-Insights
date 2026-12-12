import { translateActive } from '../i18n/runtime';
import type { TranslationKey } from '../i18n/catalog';
import { apiFetch } from './http';
import {
  AGENT_PROFILE_WINDOWS,
  type AgentProfileCosts,
  type AgentProfilePeople,
  type AgentProfileSummary,
  type AgentProfileWindowDays,
} from '../types/agentProfile';

const baseUrl = (): string => `${window.location.origin}/api/AgentProfile`;

/** Where one agent's profile lives. Routed, but not in the nav: it is opened from a list that names the agent. */
export const AGENT_PROFILE_PATH = '/insights/agent-profile';

/**
 * The offered window nearest a number of days, the shorter on a tie - as the server snaps one (`SnapWindow`), so a list
 * of another period opens the profile on the window that matches it best: Agent costs' 30 days is the profile's 28.
 */
export function snapAgentProfileWindow(days: number): AgentProfileWindowDays {
  let snapped: AgentProfileWindowDays = AGENT_PROFILE_WINDOWS[0];
  let best = Number.POSITIVE_INFINITY;
  for (const allowed of AGENT_PROFILE_WINDOWS) {
    const distance = Math.abs(allowed - days);
    if (distance < best) {
      best = distance;
      snapped = allowed;
    }
  }
  return snapped;
}

/**
 * The link to an agent's profile. The agent is named by its stable key - the agent id the agent lists show - never by
 * its display name, which can change and which two agents can share. `days` is the period of the list it is opened
 * from, snapped to the nearest window the profile offers.
 */
export function agentProfileHref(agentKey: string, days?: number): string {
  const query = new URLSearchParams({ agentKey });
  if (days !== undefined && Number.isFinite(days) && days > 0) query.set('days', String(snapAgentProfileWindow(days)));
  return `#${AGENT_PROFILE_PATH}?${query}`;
}

/** A failure from the agent profile API, worded for the reader. */
export class AgentProfileApiError extends Error {
  readonly status: number;
  readonly code?: string;

  constructor(status: number, message: string, code?: string) {
    super(message);
    this.name = 'AgentProfileApiError';
    this.status = status;
    this.code = code;
  }
}

/**
 * The codes `AgentProfileAPIController` answers a failure with, each worded in the catalog. `invalidRequest` carries the
 * server's own English, which varies, so it is given one sentence of ours instead. `agentProfileServerCodes.test.ts`
 * reads the controller and fails when the two drift apart.
 */
export const AGENT_PROFILE_ERROR_CODE_KEYS: Record<string, TranslationKey> = {
  agentNotFound: 'errors.agentProfile.agentNotFound',
  agentProfileLoadFailed: 'errors.agentProfile.loadFailed',
  invalidRequest: 'errors.agentProfile.invalidRequest',
};

/** Reads the server's error body without consuming the original response. */
async function readServerError(response: Response): Promise<{ code?: string } | null> {
  try {
    const body = (await response.clone().json()) as { code?: unknown } | null;
    return body && typeof body.code === 'string' ? { code: body.code } : null;
  } catch {
    return null;
  }
}

async function getJson<T>(path: string, failureKey: TranslationKey, signal?: AbortSignal): Promise<T> {
  const response = await apiFetch(`${baseUrl()}${path}`, {
    method: 'GET',
    headers: { Accept: 'application/json' },
    signal,
  });

  if (!response.ok) {
    const code = (await readServerError(response))?.code;
    const codeKey = code && Object.prototype.hasOwnProperty.call(AGENT_PROFILE_ERROR_CODE_KEYS, code) ? AGENT_PROFILE_ERROR_CODE_KEYS[code] : undefined;
    // Never the server's English: a code this build doesn't know reads as the section's own failure, with its status.
    const message = codeKey ? translateActive(codeKey) : translateActive(failureKey, { status: response.status });
    throw new AgentProfileApiError(response.status, message, code);
  }

  return response.json() as Promise<T>;
}

function query(agentKey: string, days: number): URLSearchParams {
  return new URLSearchParams({ agentKey, days: String(days) });
}

/** True when the agent profile API said no Copilot interaction record has named the agent. */
export function isAgentNotFound(error: unknown): boolean {
  return error instanceof AgentProfileApiError && error.status === 404 && error.code === 'agentNotFound';
}

/** Usage in the window: counted turns, people, active dates, the trend and departments. Open to every reader. */
export function fetchAgentProfileSummary(agentKey: string, days: number, signal?: AbortSignal): Promise<AgentProfileSummary> {
  return getJson<AgentProfileSummary>(`/summary?${query(agentKey, days)}`, 'errors.agentProfile.summaryFailed', signal);
}

/** The people who used the agent most. See PII only: the server refuses everyone else before it runs. */
export function fetchAgentProfilePeople(agentKey: string, days: number, signal?: AbortSignal): Promise<AgentProfilePeople> {
  return getJson<AgentProfilePeople>(`/people?${query(agentKey, days)}`, 'errors.agentProfile.peopleFailed', signal);
}

/** What the agent was billed where a source names it. Never per person. */
export function fetchAgentProfileCosts(agentKey: string, days: number, signal?: AbortSignal): Promise<AgentProfileCosts> {
  return getJson<AgentProfileCosts>(`/costs?${query(agentKey, days)}`, 'errors.agentProfile.costsFailed', signal);
}

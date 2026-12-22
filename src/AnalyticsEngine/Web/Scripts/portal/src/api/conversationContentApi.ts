import { apiFetch } from './http';
import { translateActive } from '../i18n/runtime';
import type { TranslationKey } from '../i18n/catalog';

/**
 * Client for `api/ConversationContent`: the governed read of Copilot prompts, responses and response summaries.
 *
 * Every read is a POST - search terms and person filters travel in the body, never in a URL that a request log
 * records. Nothing here caches: every call
 * asks the browser not to store the answer, and the server says `no-store` too.
 */

const BASE = 'api/ConversationContent';

export type ConversationReadReason = 'investigation' | 'legal' | 'compliance' | 'userRequest' | 'other';

/** The reasons a reader can give, in the order the form offers them. Keep in step with C# `ConversationReadReasons`. */
export const CONVERSATION_READ_REASON_KEYS: Readonly<Record<ConversationReadReason, TranslationKey>> = {
  investigation: 'conversationContent.reason.investigation',
  legal: 'conversationContent.reason.legal',
  compliance: 'conversationContent.reason.compliance',
  userRequest: 'conversationContent.reason.userRequest',
  other: 'conversationContent.reason.other',
};

export const CONVERSATION_READ_REASONS = Object.keys(CONVERSATION_READ_REASON_KEYS) as ConversationReadReason[];

/** Why a period's content is incomplete or missing. Keep in step with C# `ConversationCoverageReasons`. */
export const COVERAGE_REASON_KEYS: ReadonlyMap<string, TranslationKey> = new Map<string, TranslationKey>([
  ['notInstalled', 'conversationContent.coverage.notInstalled'],
  ['serviceRoleMissing', 'conversationContent.coverage.serviceRoleMissing'],
  ['notRecorded', 'conversationContent.coverage.notRecorded'],
  ['fullCaptureOff', 'conversationContent.coverage.fullCaptureOff'],
  ['beforeFullCapture', 'conversationContent.coverage.beforeFullCapture'],
  ['summariesOff', 'conversationContent.coverage.summariesOff'],
  ['beforeSummaries', 'conversationContent.coverage.beforeSummaries'],
  ['expired', 'conversationContent.coverage.expired'],
  ['captureFailures', 'conversationContent.coverage.captureFailures'],
  ['summaryGaps', 'conversationContent.coverage.summaryGaps'],
  ['captureGapsNotRechecked', 'conversationContent.coverage.captureGapsNotRechecked'],
  ['captureGapsLowerBound', 'conversationContent.coverage.captureGapsLowerBound'],
  ['pendingImport', 'conversationContent.coverage.pendingImport'],
  ['personNotRead', 'conversationContent.coverage.personNotRead'],
  ['beforeRead', 'conversationContent.coverage.beforeRead'],
]);

/** The refusals the API words with a stable code. Keep in step with C# `ConversationContentErrors`. */
export const CONVERSATION_ERROR_KEYS: ReadonlyMap<string, TranslationKey> = new Map<string, TranslationKey>([
  ['conversationRequestInvalid', 'conversationContent.error.conversationRequestInvalid'],
  ['conversationReasonRequired', 'conversationContent.error.conversationReasonRequired'],
  ['conversationCaseReferenceTooLong', 'conversationContent.error.conversationCaseReferenceTooLong'],
  ['conversationRangeInvalid', 'conversationContent.error.conversationRangeInvalid'],
  ['conversationCursorInvalid', 'conversationContent.error.conversationCursorInvalid'],
  ['conversationSearchInvalid', 'conversationContent.error.conversationSearchInvalid'],
  ['conversationThreadNotFound', 'conversationContent.error.conversationThreadNotFound'],
  ['conversationThreadsNotInstalled', 'conversationContent.error.conversationThreadsNotInstalled'],
  ['conversationIdentityUnavailable', 'conversationContent.error.conversationIdentityUnavailable'],
  ['conversationUserNotFound', 'conversationContent.error.conversationUserNotFound'],
  ['conversationContentNotInstalled', 'conversationContent.error.conversationContentNotInstalled'],
  ['conversationServiceRoleMissing', 'conversationContent.error.conversationServiceRoleMissing'],
  ['conversationContentBusy', 'conversationContent.error.conversationContentBusy'],
  ['conversationContentFailed', 'conversationContent.error.conversationContentFailed'],
]);

/** The most characters a case reference may have; the server refuses more. */
export const CASE_REFERENCE_MAX_LENGTH = 100;

export type ConversationCoverageState = 'covered' | 'partial' | 'notCovered';

export interface ConversationCoverage {
  text: ConversationCoverageState;
  summaries: ConversationCoverageState;
  reasons: string[];
}

export interface ConversationPolicy {
  fullCapture: boolean;
  fullCaptureSinceUtc: string | null;
  summaries: boolean;
  summariesSinceUtc: string | null;
  retentionDays: number | null;
  retainedFromUtc: string | null;
  lastImportUtc: string | null;
}

/**
 * Without the Conversation content role the server answers `{ entitled: false }` and nothing else: not whether
 * content is kept, not since when, not how much.
 */
export interface ConversationStatus {
  entitled: boolean;
  namesVisible?: boolean;
  installed?: boolean;
  ready?: boolean;
  policy?: ConversationPolicy;
  apps?: string[];
  coverage?: ConversationCoverage;
}

export type ConversationSummaryOutcome = 'summary' | 'nothingToSummarise' | 'refused' | 'unknown';

export interface ConversationSummary {
  outcome: ConversationSummaryOutcome;
  text: string | null;
}

/** The most characters a search may have once its whitespace is collapsed; the server refuses more. */
export const SEARCH_MAX_LENGTH = 100;

/**
 * A search as the server reads it: runs of whitespace collapsed to one space, trimmed, composed (NFC). Empty means
 * no search. Done here too so the form, the summary and the request all show the same words.
 */
export function normaliseSearch(value: string): string {
  return value.replace(/\s+/gu, ' ').trim().normalize('NFC');
}

export type ConversationMessageKind = 'prompt' | 'response';

/**
 * `content`: threads came back. `noActivity`: an unfiltered read found nothing in a covered period.
 * `unavailable`: the read could not establish absence, including when a keyword search found no candidates.
 * Older servers can return `noMatches`; treat it as a search that found nothing, not proof of absence.
 */
export type ConversationResultState = 'content' | 'noActivity' | 'noMatches' | 'unavailable';

/**
 * A message's ID. It is a 64-bit number, which JavaScript would round above 2^53, so the server sends it as text:
 * compare it, never parse it.
 */
export type ConversationInteractionId = string;

/** The message a thread opens with, as one short line. */
export interface ConversationOpening {
  interactionId: ConversationInteractionId | null;
  kind: ConversationMessageKind | null;
  /** Its first kept prompt with text, else its first kept message: plain text, whitespace collapsed, at most 300 characters. */
  text: string | null;
  /** The text or summary was shortened. */
  clipped: boolean;
  /** The response summary, when that is all that is kept of the message. A model's output: render it as text. */
  summary: string | null;
}

/** Where a thread holds the search text: the newest message that holds it, and the words around it. */
export interface ConversationMatch {
  interactionId: ConversationInteractionId;
  app?: string | null;
  createdUtc: string;
  kind: ConversationMessageKind;
  /** Prompts in the thread up to and including this message; null before the first prompt. */
  turn: number | null;
  /** `summary` when it was the response summary that held the text. */
  foundIn: 'message' | 'summary';
  before: string;
  /** The match as it appears in the message. Empty when the server could not place it; `after` is then the start of the message. */
  text: string;
  after: string;
  /** The message goes on before `before`. */
  clippedStart: boolean;
  /** The message goes on after `after`. */
  clippedEnd: boolean;
}

/** One conversation (a Copilot session) in a list of threads. */
export interface ConversationThread {
  conversationId: number;
  /** A label for the person that means nothing outside this portal; it changes when the web app restarts. */
  personKey: string | null;
  /** Sent only to a reader who holds the See PII role. */
  userPrincipalName?: string;
  /** The app the thread was held in, as Graph names it (`IPM.SkypeTeams.Message.Copilot.Word`); null when unknown. */
  app: string | null;
  /** Apps of retained messages with content; null entries mean an unrecorded app. */
  apps?: (string | null)[];
  /** The actual app of the qualifying message when an app filter was used. */
  matchedApp?: string;
  /** When its first message was sent, kept or not. */
  startedUtc: string | null;
  firstKeptUtc: string | null;
  lastKeptUtc: string | null;
  /** Messages kept, prompts and responses. */
  messageCount: number;
  /** Prompts kept. */
  promptCount: number;
  /** The thread started before the first message it still holds. */
  earlierNotKept: boolean;
  opening: ConversationOpening;
  /** The qualifying message for a keyword or app filter. */
  match?: ConversationMatch;
}

export interface ConversationThreadsRequest {
  /** First UTC day, `yyyy-MM-dd`. */
  from: string;
  /** Last UTC day, `yyyy-MM-dd`, included. */
  to: string;
  userPrincipalName?: string;
  /** Text to find in a prompt, a response or a response summary. */
  search?: string;
  /** Graph app class, as returned by status; omitted searches all apps. */
  app?: string;
  cursor?: string;
}

/** A page of threads, newest activity first. */
export interface ConversationThreadsResult {
  auditId: number | null;
  namesVisible: boolean;
  /** True when the request had a search: every thread then has a `match`. */
  searched: boolean;
  resultState: ConversationResultState;
  coverage: ConversationCoverage;
  moreAvailable: boolean;
  nextCursor: string | null;
  /** Messages this call looked through. */
  scanned: number;
  threads: ConversationThread[];
}

export interface ConversationThreadMessage {
  interactionId: ConversationInteractionId;
  app?: string | null;
  createdUtc: string;
  kind: ConversationMessageKind;
  /**
   * Prompts in the thread up to and including this message, counted over every message the thread ever had - so a jump
   * of more than one between two messages means the ones in between are no longer kept. Null before the first prompt.
   */
  turn: number | null;
  originalFormat: 'text' | 'html' | 'envelope' | null;
  charCount: number | null;
  /** Plain text, converted on the server. Rendered as text, never as markup. */
  text: string | null;
  summary: ConversationSummary | null;
}

export interface ConversationThreadRequest {
  conversationId: number;
  /** The search that led here; changes nothing that is read. */
  search?: string;
  cursor?: string;
}

/** One thread, oldest message first. */
export interface ConversationThreadResult {
  auditId: number | null;
  namesVisible: boolean;
  conversationId: number;
  personKey: string | null;
  userPrincipalName?: string;
  app: string | null;
  startedUtc: string | null;
  earlierNotKept: boolean;
  moreAvailable: boolean;
  nextCursor: string | null;
  /** Empty when every message of the thread has expired. */
  messages: ConversationThreadMessage[];
}

/** A refusal from the conversation content API, already worded in the reader's language. */
export class ConversationContentError extends Error {
  readonly code: string | null;
  readonly status: number;

  constructor(code: string | null, status: number, message: string) {
    super(message);
    this.name = 'ConversationContentError';
    this.code = code;
    this.status = status;
  }
}

async function failure(response: Response): Promise<ConversationContentError> {
  const body = (await response.json().catch(() => null)) as { code?: unknown } | null;
  const code = typeof body?.code === 'string' ? body.code : null;
  const key = code ? CONVERSATION_ERROR_KEYS.get(code) : undefined;
  return new ConversationContentError(
    code,
    response.status,
    key
      ? translateActive(key)
      : translateActive('conversationContent.requestFailed', { status: response.status }),
  );
}

export async function fetchConversationStatus(from?: string, to?: string): Promise<ConversationStatus> {
  const query = from && to ? `?from=${encodeURIComponent(from)}&to=${encodeURIComponent(to)}` : '';
  const response = await apiFetch(`${BASE}/status${query}`, { cache: 'no-store' });
  if (!response.ok) throw await failure(response);
  return response.json() as Promise<ConversationStatus>;
}

async function post<T>(path: string, body: object, signal?: AbortSignal): Promise<T> {
  const response = await apiFetch(`${BASE}/${path}`, {
    method: 'POST',
    cache: 'no-store',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
    signal,
  });
  if (!response.ok) throw await failure(response);
  return response.json() as Promise<T>;
}

/** A page of threads - one per Copilot conversation - newest activity first. Each call writes an access-audit row. */
export function listConversationThreads(request: ConversationThreadsRequest, signal?: AbortSignal): Promise<ConversationThreadsResult> {
  return post<ConversationThreadsResult>('threads', request, signal);
}

/** A page of one thread's messages, oldest first. Each call writes an access-audit row. */
export function readConversationThread(request: ConversationThreadRequest, signal?: AbortSignal): Promise<ConversationThreadResult> {
  return post<ConversationThreadResult>('thread', request, signal);
}

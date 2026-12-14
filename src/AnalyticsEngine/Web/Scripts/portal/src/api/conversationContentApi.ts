import { apiFetch } from './http';
import { translateActive } from '../i18n/runtime';
import type { TranslationKey } from '../i18n/catalog';

/**
 * Client for `api/ConversationContent`: the governed read of Copilot prompts, responses and response summaries.
 *
 * Every read is a POST - the reason and case reference travel in the body, never in a URL that a request log
 * records - and the server writes an access-audit row before it returns any text. Nothing here caches: both calls
 * ask the browser not to store the answer, and the server says `no-store` too.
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

/** The longest period one search may cover, in days, counting both ends. */
export const MAX_PERIOD_DAYS = 92;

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
  coverage?: ConversationCoverage;
}

export type ConversationSummaryOutcome = 'summary' | 'nothingToSummarise' | 'refused' | 'unknown';

export interface ConversationSummary {
  outcome: ConversationSummaryOutcome;
  text: string | null;
}

export interface ConversationMessage {
  interactionId: number;
  createdUtc: string;
  conversationId: number;
  /** A label for the person that means nothing outside this portal; it changes when the web app restarts. */
  personKey: string;
  /** Sent only to a reader who holds the See PII role. */
  userPrincipalName?: string;
  kind: 'prompt' | 'response';
  originalFormat: 'text' | 'html' | 'envelope' | null;
  charCount: number | null;
  /** Plain text, converted on the server. Rendered as text, never as markup. */
  text: string | null;
  summary: ConversationSummary | null;
}

export type ConversationResultState = 'content' | 'noActivity' | 'unavailable';

export interface ConversationReadResult {
  auditId: number | null;
  namesVisible: boolean;
  resultState: ConversationResultState;
  coverage: ConversationCoverage;
  moreAvailable: boolean;
  nextCursor: string | null;
  messages: ConversationMessage[];
}

export interface ConversationReadRequest {
  reason: ConversationReadReason;
  caseReference?: string;
  /** First UTC day, `yyyy-MM-dd`. */
  from: string;
  /** Last UTC day, `yyyy-MM-dd`, included. */
  to: string;
  userPrincipalName?: string;
  cursor?: string;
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

export async function readConversations(request: ConversationReadRequest): Promise<ConversationReadResult> {
  const response = await apiFetch(`${BASE}/read`, {
    method: 'POST',
    cache: 'no-store',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(request),
  });
  if (!response.ok) throw await failure(response);
  return response.json() as Promise<ConversationReadResult>;
}

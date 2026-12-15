import { useCallback, useEffect, useRef, useState } from 'react';
import {
  readConversationThread,
  type ConversationMatch,
  type ConversationReadReason,
  type ConversationThread,
  type ConversationThreadMessage,
  type ConversationThreadRequest,
  type ConversationThreadResult,
} from '../../api/conversationContentApi';
import { parseApiDate } from '../../i18n';

/** How many pages opening a thread from a search reads by itself to reach the message that matched. */
export const MAX_PAGES_TO_MATCH = 10;

export interface ThreadReadContext {
  /** The card the thread was opened from: its counts, its opening and, in a search, its match. */
  thread: ConversationThread;
  reason: ConversationReadReason;
  caseReference?: string;
  /** The search that led here, sent with every page for the access audit. */
  search?: string;
}

export interface ThreadReading {
  context: ThreadReadContext;
  /** The latest page: the thread's own details, whether there is more and its cursor. */
  result: ConversationThreadResult | null;
  /** Every message read so far, oldest first. */
  messages: ConversationThreadMessage[];
  auditIds: number[];
  loading: boolean;
  /** Reading on by itself to reach the message that matched. */
  seeking: boolean;
  error: unknown;
  /** Goes up each time the message that matched has just been reached, for the view to bring it into sight. */
  reveal: number;
}

/**
 * Where the message that matched stands: read, further on, or gone - the thread has been read past the time it was sent
 * without it, or to its end. Expiry can remove it between the list and the thread being opened.
 */
export function matchStanding(
  messages: ConversationThreadMessage[],
  match: ConversationMatch | undefined,
  moreAvailable: boolean,
): 'none' | 'found' | 'later' | 'gone' {
  if (!match) return 'none';
  if (messages.some((message) => message.interactionId === match.interactionId)) return 'found';
  const sent = parseApiDate(match.createdUtc).getTime();
  const passed = messages.some((message) => parseApiDate(message.createdUtc).getTime() > sent);
  return passed || !moreAvailable ? 'gone' : 'later';
}

/**
 * One thread, read a page at a time from a reader's action. Each page writes an access-audit row, so nothing here reads
 * from an effect, and leaving the thread aborts a read in progress.
 */
export function useThreadReader() {
  const [reading, setReading] = useState<ThreadReading | null>(null);
  const readingRef = useRef<ThreadReading | null>(null);
  const abortRef = useRef<AbortController | null>(null);

  useEffect(() => () => abortRef.current?.abort(), []);

  const publish = useCallback((next: ThreadReading | null) => {
    readingRef.current = next;
    setReading(next);
  }, []);

  const load = useCallback(
    async (start: ThreadReading) => {
      abortRef.current?.abort();
      const controller = new AbortController();
      abortRef.current = controller;
      const { context } = start;
      const match = context.thread.match;
      const seek = matchStanding(start.messages, match, true) === 'later';
      let current: ThreadReading = { ...start, loading: true, seeking: seek, error: null };
      publish(current);
      try {
        for (let pages = 1; ; pages++) {
          const request: ConversationThreadRequest = { reason: context.reason, conversationId: context.thread.conversationId };
          if (context.caseReference) request.caseReference = context.caseReference;
          if (context.search) request.search = context.search;
          const cursor = current.result?.nextCursor;
          if (cursor) request.cursor = cursor;

          const page = await readConversationThread(request, controller.signal);
          if (controller.signal.aborted) return;

          const known = new Set(current.messages.map((message) => message.interactionId));
          const messages = [...current.messages, ...page.messages.filter((message) => !known.has(message.interactionId))];
          const more = page.moreAvailable && page.nextCursor != null;
          const standing = matchStanding(messages, match, more);
          const again = seek && standing === 'later' && pages < MAX_PAGES_TO_MATCH;
          current = {
            ...current,
            result: page,
            messages,
            auditIds: page.auditId != null ? [...current.auditIds, page.auditId] : current.auditIds,
            loading: again,
            seeking: again,
            reveal: seek && standing === 'found' ? current.reveal + 1 : current.reveal,
          };
          publish(current);
          if (!again) return;
        }
      } catch (error) {
        if (controller.signal.aborted) return;
        publish({ ...current, loading: false, seeking: false, error });
      } finally {
        if (abortRef.current === controller) abortRef.current = null;
      }
    },
    [publish],
  );

  /** Opens a thread at its first page and, when it was found by a search, reads on to the message that matched. */
  const open = useCallback(
    (context: ThreadReadContext) => {
      void load({ context, result: null, messages: [], auditIds: [], loading: true, seeking: false, error: null, reveal: 0 });
    },
    [load],
  );

  /** Reads the next page - or, while the message that matched is still further on, the pages up to it. */
  const loadLater = useCallback(() => {
    const current = readingRef.current;
    if (current && !current.loading && current.result?.nextCursor) void load(current);
  }, [load]);

  /** Reads again the page that failed: the first, or the one after the last page read. */
  const retry = useCallback(() => {
    const current = readingRef.current;
    if (current && !current.loading) void load(current);
  }, [load]);

  /** Leaves the thread, aborting a read in progress. */
  const close = useCallback(() => {
    abortRef.current?.abort();
    abortRef.current = null;
    publish(null);
  }, [publish]);

  return { reading, open, loadLater, retry, close };
}

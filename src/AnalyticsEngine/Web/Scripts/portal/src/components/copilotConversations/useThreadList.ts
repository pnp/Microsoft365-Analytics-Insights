import { useCallback, useEffect, useRef, useState } from 'react';
import {
  listConversationThreads,
  type ConversationThread,
  type ConversationThreadsRequest,
  type ConversationThreadsResult,
} from '../../api/conversationContentApi';

/**
 * How many further pages one run reads by itself while pages come back with no new thread. A search can return an empty
 * page that still has more to read - the server stops on time or on its scan budget before it finds anything - and every
 * page consumes database work, so after this many the reader decides whether to keep searching.
 */
export const MAX_AUTOMATIC_CONTINUATIONS = 5;

export interface ThreadList {
  /** The search as submitted; later pages repeat it with a cursor, whatever the form says now. */
  request: ConversationThreadsRequest;
  threads: ConversationThread[];
  /** The latest page: whether there is more, its cursor, coverage and result state. */
  last: ConversationThreadsResult;
  /** Messages looked through by every page so far. */
  scanned: number;
  /** The latest page added a thread not already shown. */
  lastAdded: boolean;
}

export interface ThreadListState {
  /** The search being shown, from the moment it is submitted. */
  request: ConversationThreadsRequest | null;
  list: ThreadList | null;
  loading: boolean;
  error: unknown;
}

export type RunOutcome = 'done' | 'failed' | 'stopped';

/** How a run ended, and the list as it ended. */
export interface RunResult {
  outcome: RunOutcome;
  list: ThreadList | null;
}

const IDLE: ThreadListState = { request: null, list: null, loading: false, error: null };

/**
 * The list of threads for one search, read a page at a time. Reads start only from a reader's action - never from an
 * effect; a run that is stopped, replaced or outlives the page is aborted.
 */
export function useThreadList() {
  const [state, setState] = useState<ThreadListState>(IDLE);
  const abortRef = useRef<AbortController | null>(null);

  useEffect(() => () => abortRef.current?.abort(), []);

  /** Stops a run in progress and keeps what it has read. */
  const stop = useCallback(() => {
    abortRef.current?.abort();
    abortRef.current = null;
    setState((current) => (current.loading ? { ...current, loading: false } : current));
  }, []);

  /**
   * Reads a page - the first, or the one after `from` - and keeps reading while pages add nothing new and there is more,
   * at most {@link MAX_AUTOMATIC_CONTINUATIONS} times. A thread already shown is not shown again.
   */
  const run = useCallback(async (request: ConversationThreadsRequest, from: ThreadList | null): Promise<RunResult> => {
    abortRef.current?.abort();
    const controller = new AbortController();
    abortRef.current = controller;
    let list = from;
    setState({ request, list, loading: true, error: null });
    try {
      for (let automatic = 0; ; automatic++) {
        const cursor = list?.last.nextCursor;
        const page = await listConversationThreads(cursor ? { ...request, cursor } : request, controller.signal);
        if (controller.signal.aborted) return { outcome: 'stopped', list };

        const seen = new Set((list?.threads ?? []).map((thread) => thread.conversationId));
        const added = page.threads.filter((thread) => {
          if (seen.has(thread.conversationId)) return false;
          seen.add(thread.conversationId);
          return true;
        });
        const earlierGaps = list?.last.coverage.reasons.filter(
          (reason) => reason === 'captureFailures' || reason === 'summaryGaps' || reason === 'captureGapsLowerBound',
        ) ?? [];
        list = {
          request,
          threads: list ? [...list.threads, ...added] : added,
          last: earlierGaps.length > 0 && page.coverage.reasons.includes('captureGapsNotRechecked')
            ? { ...page, coverage: { ...page.coverage, reasons: [...new Set([...earlierGaps, ...page.coverage.reasons])] } }
            : page,
          scanned: (list?.scanned ?? 0) + (page.scanned ?? 0),
          lastAdded: added.length > 0,
        };
        const again = page.moreAvailable && page.nextCursor != null && added.length === 0 && automatic < MAX_AUTOMATIC_CONTINUATIONS;
        setState({ request, list, loading: again, error: null });
        if (!again) return { outcome: 'done', list };
      }
    } catch (error) {
      if (controller.signal.aborted) return { outcome: 'stopped', list };
      setState({ request, list, loading: false, error });
      return { outcome: 'failed', list };
    } finally {
      if (abortRef.current === controller) abortRef.current = null;
    }
  }, []);

  return { state, run, stop };
}

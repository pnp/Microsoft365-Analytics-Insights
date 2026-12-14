import { useCallback, useEffect, useRef } from 'react';
import { useLocation, useNavigate } from 'react-router-dom';

/**
 * The state of the history entry an open thread adds: a marker holding the conversation's ID, and nothing else. Browsers
 * can keep session history on disk, so no keyword, case reference, reason or text ever goes here, and nothing goes in
 * the URL either.
 */
interface ThreadEntryState {
  copilotConversationThread: number;
}

/** The conversation an entry was added for, or null for any other entry. */
function threadEntryId(state: unknown): number | null {
  const id = typeof state === 'object' && state !== null ? (state as Partial<ThreadEntryState>).copilotConversationThread : null;
  return typeof id === 'number' ? id : null;
}

/**
 * Gives an open thread one entry in the browser's history, at the same URL, so the browser's Back button closes the
 * thread as "Back to results" does instead of leaving the page, and the results with it.
 *
 * Nothing is ever opened from history. Each read writes an access-audit row and must come from a reader's click, so an
 * entry reached any other way - Forward, a refresh, coming back from another page - only loses its marker, and the page
 * stays as it is. The search that led to the thread lives only in memory.
 *
 * `onLeft` runs when the browser moves off the entry while its thread is open, for the page to close the thread.
 */
export function useThreadHistoryEntry(onLeft: (conversationId: number) => void) {
  const navigate = useNavigate();
  const location = useLocation();
  // The entry added for the open thread. `key` is the router's key for it: null until the router has shown it.
  const entryRef = useRef<{ conversationId: number; key: string | null } | null>(null);
  const onLeftRef = useRef(onLeft);
  useEffect(() => {
    onLeftRef.current = onLeft;
  });

  useEffect(() => {
    const entry = entryRef.current;
    const marked = threadEntryId(location.state);
    if (entry) {
      if (entry.key === null && marked === entry.conversationId) {
        entry.key = location.key;
        return;
      }
      if (entry.key === location.key) return;
      // The browser has moved off the entry - Back, nearly always. It is no longer showing, so this closes without a pop.
      entryRef.current = null;
      onLeftRef.current(entry.conversationId);
    }
    if (marked !== null) {
      navigate({ pathname: location.pathname, search: location.search, hash: location.hash }, { replace: true, state: null });
    }
  }, [location, navigate]);

  /** Adds the entry for a thread just opened, replacing its own entry instead should that still be showing. */
  const enter = useCallback(
    (conversationId: number) => {
      const entry = entryRef.current;
      const replace = entry !== null && (entry.key === null || entry.key === location.key);
      entryRef.current = { conversationId, key: null };
      const state: ThreadEntryState = { copilotConversationThread: conversationId };
      // A new object, not the location: the router would reuse the key of a location it is given.
      navigate({ pathname: location.pathname, search: location.search, hash: location.hash }, { replace, state });
    },
    [location, navigate],
  );

  /**
   * Takes the entry away when the reader closes the thread from the page, by going back past it, so the Back button and
   * "Back to results" cannot get out of step. An entry that is no longer showing is left alone.
   */
  const leave = useCallback(() => {
    const entry = entryRef.current;
    entryRef.current = null;
    if (entry && (entry.key === null || entry.key === location.key)) navigate(-1);
  }, [location, navigate]);

  return { enter, leave };
}

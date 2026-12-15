import { CONVERSATION_ERROR_KEYS, ConversationContentError } from '../../api/conversationContentApi';
import { PortalPermissionError, SessionExpiredError, UnexpectedServerError } from '../../api/http';
import type { TFunction } from '../../i18n';

/** How every date and time on the Copilot conversations page is written: always UTC, and saying so. */
export const DATE_TIME: Intl.DateTimeFormatOptions = {
  day: 'numeric',
  month: 'short',
  year: 'numeric',
  hour: '2-digit',
  minute: '2-digit',
  timeZone: 'UTC',
  timeZoneName: 'short',
};

/** The person a thread belongs to: their user principal name for a See PII reader, else the page's pseudonymous label. */
export function personLabel(t: TFunction, userPrincipalName: string | undefined, personKey: string | null): string {
  if (userPrincipalName) return userPrincipalName;
  if (personKey) return t('conversationContent.message.person', { key: personKey });
  return t('conversationContent.thread.personUnknown');
}

/**
 * A failed read, worded when it is shown rather than when it happened, so it follows a language change. A refusal the
 * portal recognises keeps the server's meaning; anything else - a dropped connection, say - reads as unreachable.
 */
export function errorText(t: TFunction, error: unknown): string {
  if (error instanceof ConversationContentError) {
    const key = error.code ? CONVERSATION_ERROR_KEYS.get(error.code) : undefined;
    return key ? t(key) : t('conversationContent.requestFailed', { status: error.status });
  }
  const known = error instanceof PortalPermissionError || error instanceof SessionExpiredError || error instanceof UnexpectedServerError;
  return known && error.message ? error.message : t('conversationContent.unreachable');
}

export interface TextRange {
  start: number;
  end: number;
}

const COMBINING_MARK = /\p{M}/u;
const COMBINING_MARKS = /\p{M}/gu;
const WHITESPACE = /\s/u;

interface Folded {
  text: string;
  /** For each UTF-16 unit of `text`: where the code point it came from starts in the original, and where it ends. */
  starts: number[];
  ends: number[];
}

/**
 * Text folded the way a search compares it - accents dropped, lower case, every run of whitespace one space - with a map
 * from each folded unit back to the original. Folded one code point at a time, so the map stays exact when a letter and
 * its accent are separate code points, or when a character is outside the Basic Multilingual Plane.
 */
function fold(value: string): Folded {
  let text = '';
  const starts: number[] = [];
  const ends: number[] = [];
  let index = 0;
  let inSpace = false;
  for (const ch of value) {
    const end = index + ch.length;
    let piece: string;
    if (WHITESPACE.test(ch)) {
      piece = inSpace ? '' : ' ';
      inSpace = true;
    } else {
      piece = ch.normalize('NFD').replace(COMBINING_MARKS, '').toLowerCase();
      if (piece) inSpace = false;
    }
    for (let k = 0; k < piece.length; k++) {
      starts.push(index);
      ends.push(end);
    }
    text += piece;
    index = end;
  }
  return { text, starts, ends };
}

/**
 * Where `search` occurs in `text`, ignoring case, accents and differences in whitespace, as ranges of the original text.
 * Best effort: the server compares with the database's own rules, which can also treat a ligature or a special letter as
 * equal to its spelling, so a message can match the search and still have nothing highlighted here.
 */
export function findOccurrences(text: string, search: string): TextRange[] {
  const needle = fold(search).text.trim();
  if (!needle || !text) return [];
  const hay = fold(text);
  const ranges: TextRange[] = [];
  let from = 0;
  for (;;) {
    const at = hay.text.indexOf(needle, from);
    if (at < 0) break;
    const start = hay.starts[at];
    let end = hay.ends[at + needle.length - 1];
    // A combining accent after the last letter folded to nothing, but belongs to the letter it sits on.
    while (end < text.length) {
      const next = String.fromCodePoint(text.codePointAt(end)!);
      if (!COMBINING_MARK.test(next)) break;
      end += next.length;
    }
    const previous = ranges[ranges.length - 1];
    if (previous && start <= previous.end) previous.end = Math.max(previous.end, end);
    else ranges.push({ start, end });
    from = at + needle.length;
  }
  return ranges;
}

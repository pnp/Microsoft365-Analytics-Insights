import { Fragment, useEffect, useRef, type ReactNode } from 'react';
import {
  Badge,
  Button,
  MessageBar,
  MessageBarActions,
  MessageBarBody,
  Text,
  makeStyles,
  mergeClasses,
  tokens,
} from '@fluentui/react-components';
import { ArrowDown16Regular, ArrowLeft16Regular, BotSparkle16Regular, Person16Regular, Search16Regular } from '@fluentui/react-icons';
import type { ConversationInteractionId, ConversationThreadMessage } from '../../api/conversationContentApi';
import { formatDateParts, formatNumber, parseApiDate, plural, useT } from '../../i18n';
import Spinner from '../Spinner';
import { copilotAppName } from '../shared/copilotAppName';
import AppBadges from './AppBadges';
import DottedList from './DottedList';
import Highlighted from './Highlighted';
import SummaryBlock from './SummaryBlock';
import { DATE_TIME, errorText, findOccurrences, personLabel } from './conversationText';
import { matchStanding, type ThreadReading } from './useThreadReader';

const useStyles = makeStyles({
  view: { display: 'flex', flexDirection: 'column', gap: '16px', minWidth: 0 },
  back: { alignSelf: 'flex-start' },
  header: {
    display: 'flex',
    flexDirection: 'column',
    gap: '6px',
    paddingBottom: '12px',
    borderBottom: `1px solid ${tokens.colorNeutralStroke2}`,
  },
  titleRow: { display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: '8px 12px' },
  title: {
    margin: 0,
    fontSize: tokens.fontSizeBase500,
    lineHeight: tokens.lineHeightBase500,
    fontWeight: tokens.fontWeightSemibold,
  },
  meta: {
    display: 'flex',
    flexWrap: 'wrap',
    alignItems: 'center',
    columnGap: '8px',
    rowGap: '2px',
    color: tokens.colorNeutralForeground2,
    overflowWrap: 'anywhere',
  },
  transcript: { display: 'flex', flexDirection: 'column', gap: '20px', minWidth: 0 },
  turn: { display: 'flex', flexDirection: 'column', gap: '8px', minWidth: 0 },
  turnHeading: {
    margin: 0,
    fontSize: tokens.fontSizeBase200,
    lineHeight: tokens.lineHeightBase200,
    fontWeight: tokens.fontWeightSemibold,
    color: tokens.colorNeutralForeground3,
  },
  message: {
    display: 'flex',
    flexDirection: 'column',
    gap: '8px',
    padding: '12px 16px',
    minWidth: 0,
    scrollMarginTop: '96px',
    scrollMarginBottom: '96px',
  },
  prompt: {
    borderRadius: tokens.borderRadiusXLarge,
    border: `1px solid ${tokens.colorBrandStroke2}`,
    backgroundColor: tokens.colorBrandBackground2,
  },
  response: {
    marginLeft: '24px',
    borderRadius: tokens.borderRadiusLarge,
    border: `1px solid ${tokens.colorNeutralStroke2}`,
    backgroundColor: tokens.colorNeutralBackground1,
    boxShadow: tokens.shadow2,
    '@media (max-width: 600px)': { marginLeft: '0' },
  },
  matched: {
    outline: `2px solid ${tokens.colorBrandStroke1}`,
    outlineOffset: '2px',
  },
  messageHeader: {
    display: 'flex',
    flexWrap: 'wrap',
    alignItems: 'center',
    gap: '4px 8px',
    color: tokens.colorNeutralForeground2,
    fontSize: tokens.fontSizeBase200,
    lineHeight: tokens.lineHeightBase200,
  },
  kind: { fontWeight: tokens.fontWeightSemibold, color: tokens.colorNeutralForeground1 },
  body: {
    whiteSpace: 'pre-wrap',
    overflowWrap: 'anywhere',
    fontSize: tokens.fontSizeBase300,
    lineHeight: tokens.lineHeightBase300,
    color: tokens.colorNeutralForeground1,
  },
  muted: { color: tokens.colorNeutralForeground3 },
  gap: {
    display: 'flex',
    alignItems: 'center',
    gap: '12px',
    color: tokens.colorNeutralForeground3,
    fontSize: tokens.fontSizeBase200,
    lineHeight: tokens.lineHeightBase200,
    textAlign: 'center',
  },
  gapLine: { flexGrow: 1, minWidth: '24px', borderTop: `1px dashed ${tokens.colorNeutralStroke1}` },
  more: { display: 'flex', flexDirection: 'column', alignItems: 'flex-start', gap: '4px' },
});

function when(value: string): string {
  return formatDateParts(parseApiDate(value), DATE_TIME);
}

interface TurnGroup {
  turn: number | null;
  /** Whole turns between this one and the one before are no longer kept. */
  gapBefore: boolean;
  messages: ConversationThreadMessage[];
}

/**
 * Consecutive messages of one turn - a prompt and the responses to it - grouped together. The turn is counted over every
 * message the thread ever had, so a jump of more than one says whole turns in between are no longer kept.
 */
export function groupByTurn(messages: ConversationThreadMessage[]): TurnGroup[] {
  const groups: TurnGroup[] = [];
  for (const message of messages) {
    const previous = groups[groups.length - 1];
    if (previous && previous.turn === message.turn) {
      previous.messages.push(message);
      continue;
    }
    const gapBefore = previous != null && (message.turn ?? 0) - (previous.turn ?? 0) > 1;
    groups.push({ turn: message.turn, gapBefore, messages: [message] });
  }
  return groups;
}

/** A break in the transcript where messages are missing: a line, said in words. */
function Gap({ children }: { children: ReactNode }) {
  const styles = useStyles();
  return (
    <div className={styles.gap}>
      <span aria-hidden className={styles.gapLine} />
      <span>{children}</span>
      <span aria-hidden className={styles.gapLine} />
    </div>
  );
}

function MessageItem({
  message,
  id,
  isMatch,
  search,
}: {
  message: ConversationThreadMessage;
  id: string;
  isMatch: boolean;
  search?: string;
}) {
  const t = useT();
  const styles = useStyles();
  const prompt = message.kind === 'prompt';
  const headerId = `${id}-header`;
  return (
    <article
      id={id}
      tabIndex={isMatch ? -1 : undefined}
      aria-labelledby={headerId}
      className={mergeClasses(styles.message, prompt ? styles.prompt : styles.response, isMatch && styles.matched)}
    >
      <div id={headerId} className={styles.messageHeader}>
        {prompt ? <Person16Regular aria-hidden /> : <BotSparkle16Regular aria-hidden />}
        <span className={styles.kind}>
          {t(prompt ? 'conversationContent.message.prompt' : 'conversationContent.message.response')}
        </span>
        <time dateTime={parseApiDate(message.createdUtc).toISOString()}>{when(message.createdUtc)}</time>
        <Badge appearance="tint" color="informative" shape="rounded">
          {copilotAppName(t, message.app)}
        </Badge>
        {isMatch && (
          <Badge appearance="filled" color="brand" shape="rounded" icon={<Search16Regular />}>
            {t('conversationContent.view.searchMatch')}
          </Badge>
        )}
      </div>
      {message.text != null ? (
        <>
          <div className={styles.body}>
            <Highlighted text={message.text} search={search} />
          </div>
          {message.originalFormat != null && message.originalFormat !== 'text' && (
            <Text size={200} className={styles.muted}>{t('conversationContent.message.converted')}</Text>
          )}
        </>
      ) : (
        <Text italic className={styles.muted}>{t('conversationContent.message.textNotKept')}</Text>
      )}
      {message.summary && <SummaryBlock summary={message.summary} search={search} />}
    </article>
  );
}

/**
 * One conversation, oldest message first, grouped by turn. Opened from a search, it reads on to the message that matched,
 * marks it and brings it into sight; the search words are marked wherever the transcript holds them.
 */
export default function ThreadView({
  reading,
  idPrefix,
  onBack,
  onLoadLater,
  onRetry,
}: {
  reading: ThreadReading;
  idPrefix: string;
  onBack: () => void;
  onLoadLater: () => void;
  onRetry: () => void;
}) {
  const t = useT();
  const styles = useStyles();
  const headingRef = useRef<HTMLHeadingElement>(null);
  const { context, result, messages } = reading;
  const { thread, search } = context;
  const match = thread.match;
  const more = Boolean(result?.moreAvailable && result.nextCursor);
  const standing = result ? matchStanding(messages, match, more) : 'none';
  const headingId = `${idPrefix}-heading`;
  const messageId = (interactionId: ConversationInteractionId) => `${idPrefix}-message-${interactionId}`;
  const revealMatch = () => {
    if (!match) return;
    const element = document.getElementById(messageId(match.interactionId));
    if (!element) return;
    const reduceMotion = typeof window.matchMedia === 'function' && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
    if (typeof element.scrollIntoView === 'function') element.scrollIntoView({ behavior: reduceMotion ? 'auto' : 'smooth', block: 'center' });
    element.focus({ preventScroll: true });
  };
  const isMatchingMessage = (message: ConversationThreadMessage) => {
    if (message.interactionId === match?.interactionId) return true;
    const filters = context.filters;
    if (!filters || (!filters.app && !search)) return false;
    if (filters.app && message.app?.toLowerCase() !== filters.app.toLowerCase()) return false;
    const sent = parseApiDate(message.createdUtc).getTime();
    if (sent < parseApiDate(filters.from).getTime() || sent >= parseApiDate(filters.to).getTime() + 86400000) return false;
    return !search || [message.text, message.summary?.text].some((text) => text && findOccurrences(text, search).length > 0);
  };

  useEffect(() => {
    headingRef.current?.focus();
  }, []);

  useEffect(() => {
    if (!reading.reveal || !match) return;
    revealMatch();
    // Only a new reveal moves the reader; re-rendering the same transcript must not pull them back.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [reading.reveal]);

  const started = (result ? result.startedUtc : thread.startedUtc) ?? thread.firstKeptUtc;
  const earlierNotKept = result ? result.earlierNotKept : thread.earlierNotKept;
  const person = personLabel(t, result?.userPrincipalName ?? thread.userPrincipalName, result?.personKey ?? thread.personKey);
  const quoted = search ? t('conversationContent.summary.keyword', { search }) : '';
  const groups = groupByTurn(messages);
  const firstTurn = groups[0]?.turn ?? 0;

  let status: ReactNode = null;
  if (reading.loading) {
    status = (
      <Spinner
        label={reading.seeking
          ? search ? t('conversationContent.view.findingMatch', { search: quoted }) : t('conversationContent.view.findingFilteredMatch')
          : t('conversationContent.view.loading')}
      />
    );
  } else if (result && messages.length === 0) {
    status = (
      <MessageBar intent="info">
        <MessageBarBody>{t('conversationContent.view.empty')}</MessageBarBody>
      </MessageBar>
    );
  } else if (standing === 'later' || standing === 'gone') {
    status = (
      <MessageBar intent="info">
        <MessageBarBody>
          {!search
            ? t(standing === 'later' ? 'conversationContent.view.filteredMatchNotLoaded' : 'conversationContent.view.filteredMatchGone')
            : standing === 'later'
            ? t('conversationContent.view.matchNotLoaded', { search: quoted })
            : t('conversationContent.view.matchGone', { search: quoted })}
        </MessageBarBody>
      </MessageBar>
    );
  }

  return (
    <section className={styles.view} aria-labelledby={headingId}>
      <Button className={styles.back} icon={<ArrowLeft16Regular />} onClick={onBack}>
        {t('conversationContent.view.back')}
      </Button>
      <div className={styles.header}>
        <div className={styles.titleRow}>
          <h2 id={headingId} ref={headingRef} tabIndex={-1} className={styles.title}>
            {t('conversationContent.view.heading')}
          </h2>
          <AppBadges thread={thread} />
        </div>
        <DottedList
          className={styles.meta}
          items={[
            <span>{person}</span>,
            started && <span>{t('conversationContent.thread.started', { date: when(started) })}</span>,
            <span>
              {t(plural(thread.promptCount, 'conversationContent.thread.prompts.one', 'conversationContent.thread.prompts.other'), {
                count: formatNumber(thread.promptCount),
              })}
            </span>,
            <span>
              {t(plural(thread.messageCount, 'conversationContent.thread.messages.one', 'conversationContent.thread.messages.other'), {
                count: formatNumber(thread.messageCount),
              })}
            </span>,
          ]}
        />
        {(context.filters?.app || search) && (
          <Text size={200} className={styles.muted}>{t('conversationContent.view.wholeConversation')}</Text>
        )}
        {match && (standing === 'found' || standing === 'later') && reading.error == null && (
          <Button className={styles.back} icon={<Search16Regular />} disabledFocusable={reading.loading}
            onClick={standing === 'found' ? revealMatch : onLoadLater}>
            {t('conversationContent.view.jumpToMatch')}
          </Button>
        )}
      </div>

      {messages.length > 0 && (
        <div className={styles.transcript}>
          {(earlierNotKept || firstTurn > 1) && <Gap>{t('conversationContent.thread.earlierNotKept')}</Gap>}
          {groups.map((group) => {
            const first = group.messages[0].interactionId;
            const turnHeadingId = `${messageId(first)}-turn`;
            return (
              <Fragment key={first}>
                {group.gapBefore && <Gap>{t('conversationContent.view.gap')}</Gap>}
                <section className={styles.turn} aria-labelledby={turnHeadingId}>
                  <h3 id={turnHeadingId} className={styles.turnHeading}>
                    {group.turn != null
                      ? t('conversationContent.view.turn', { turn: formatNumber(group.turn) })
                      : t('conversationContent.view.beforeFirstPrompt')}
                  </h3>
                  {group.messages.map((message) => (
                    <MessageItem
                      key={message.interactionId}
                      message={message}
                      id={messageId(message.interactionId)}
                      isMatch={isMatchingMessage(message)}
                      search={search}
                    />
                  ))}
                </section>
              </Fragment>
            );
          })}
        </div>
      )}

      <div role="status">{status}</div>

      {reading.error != null && (
        <MessageBar intent="error">
          <MessageBarBody>{errorText(t, reading.error)}</MessageBarBody>
          <MessageBarActions>
            <Button onClick={onRetry}>{t('common.action.retry')}</Button>
          </MessageBarActions>
        </MessageBar>
      )}

      {more && reading.error == null && (
        <div className={styles.more}>
          <Button icon={<ArrowDown16Regular />} onClick={onLoadLater} disabledFocusable={reading.loading}>
            {t('conversationContent.view.loadLater')}
          </Button>
          <Text size={200} className={styles.muted}>{t('conversationContent.threads.pagingNote')}</Text>
        </div>
      )}

    </section>
  );
}

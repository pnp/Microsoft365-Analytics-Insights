import { Text, makeStyles, mergeClasses, tokens } from '@fluentui/react-components';
import { History16Regular, Search16Regular } from '@fluentui/react-icons';
import type { ConversationMatch, ConversationThread } from '../../api/conversationContentApi';
import { formatDateParts, formatNumber, parseApiDate, plural, useT, type TFunction } from '../../i18n';
import { copilotAppName } from '../shared/copilotAppName';
import AppBadges from './AppBadges';
import DottedList from './DottedList';
import { useMarkClassName } from './Highlighted';
import { DATE_TIME, personLabel } from './conversationText';

const useStyles = makeStyles({
  card: {
    position: 'relative',
    display: 'flex',
    flexDirection: 'column',
    gap: '8px',
    padding: '14px 16px',
    borderRadius: tokens.borderRadiusLarge,
    border: `1px solid ${tokens.colorNeutralStroke1}`,
    backgroundColor: tokens.colorNeutralBackground1,
    boxShadow: tokens.shadow2,
    minWidth: 0,
    ':hover': {
      backgroundColor: tokens.colorNeutralBackground1Hover,
      border: `1px solid ${tokens.colorNeutralStroke1Hover}`,
      boxShadow: tokens.shadow4,
    },
  },
  top: { display: 'flex', flexWrap: 'wrap', alignItems: 'center', gap: '8px 12px', minWidth: 0 },
  person: { color: tokens.colorNeutralForeground2, overflowWrap: 'anywhere', minWidth: 0 },
  heading: { margin: 0, fontSize: 'inherit', fontWeight: 'inherit', lineHeight: 'inherit' },
  // The whole card is this one button: its ::after covers the card, so every part of it opens the thread.
  open: {
    display: 'flex',
    flexDirection: 'column',
    gap: '2px',
    width: '100%',
    padding: 0,
    margin: 0,
    border: 'none',
    background: 'none',
    color: 'inherit',
    font: 'inherit',
    textAlign: 'start',
    cursor: 'pointer',
    '::after': {
      content: '""',
      position: 'absolute',
      inset: '0',
      borderRadius: tokens.borderRadiusLarge,
    },
    ':focus-visible': { outline: 'none' },
    ':focus-visible::after': {
      outline: `2px solid ${tokens.colorStrokeFocus2}`,
      outlineOffset: '2px',
    },
  },
  label: {
    color: tokens.colorNeutralForeground3,
    fontSize: tokens.fontSizeBase200,
    lineHeight: tokens.lineHeightBase200,
    fontWeight: tokens.fontWeightRegular,
  },
  opening: {
    display: '-webkit-box',
    WebkitLineClamp: '2',
    WebkitBoxOrient: 'vertical',
    overflow: 'hidden',
    overflowWrap: 'anywhere',
    fontSize: tokens.fontSizeBase400,
    lineHeight: tokens.lineHeightBase400,
    fontWeight: tokens.fontWeightSemibold,
    color: tokens.colorNeutralForeground1,
  },
  openingMissing: { display: 'block', fontStyle: 'italic', fontWeight: tokens.fontWeightRegular, color: tokens.colorNeutralForeground2 },
  meta: {
    display: 'flex',
    flexWrap: 'wrap',
    alignItems: 'center',
    columnGap: '8px',
    rowGap: '2px',
    color: tokens.colorNeutralForeground3,
    fontSize: tokens.fontSizeBase200,
    lineHeight: tokens.lineHeightBase200,
  },
  note: { display: 'inline-flex', alignItems: 'center', gap: '4px' },
  icon: { display: 'inline-flex', alignItems: 'center', gap: '6px' },
  match: {
    display: 'flex',
    flexDirection: 'column',
    gap: '4px',
    padding: '8px 12px',
    borderRadius: tokens.borderRadiusMedium,
    borderLeft: `3px solid ${tokens.colorPaletteYellowBorder2}`,
    backgroundColor: tokens.colorNeutralBackground2,
  },
  matchHeader: {
    display: 'flex',
    flexWrap: 'wrap',
    alignItems: 'center',
    columnGap: '8px',
    rowGap: '2px',
    fontSize: tokens.fontSizeBase200,
    lineHeight: tokens.lineHeightBase200,
    color: tokens.colorNeutralForeground2,
  },
  matchTurn: { fontWeight: tokens.fontWeightSemibold, color: tokens.colorNeutralForeground1 },
  snippet: { margin: 0, overflowWrap: 'anywhere', color: tokens.colorNeutralForeground1 },
  muted: { color: tokens.colorNeutralForeground3 },
});

function when(value: string): string {
  return formatDateParts(parseApiDate(value), DATE_TIME);
}

/** The opening line's caption: the thread's first prompt only when nothing earlier is missing. */
function openingLabel(t: TFunction, thread: ConversationThread): string {
  const { opening } = thread;
  if (opening.text == null && opening.summary != null) return t('conversationContent.thread.openingSummary');
  return opening.kind === 'prompt' && !thread.earlierNotKept
    ? t('conversationContent.thread.startedWith')
    : t('conversationContent.thread.earliestKept');
}

function MatchSnippet({ id, match, searched }: { id: string; match: ConversationMatch; searched: boolean }) {
  const t = useT();
  const styles = useStyles();
  const mark = useMarkClassName();
  const where =
    match.foundIn === 'summary'
      ? t('conversationContent.match.inSummary')
      : t(match.kind === 'prompt' ? 'conversationContent.message.prompt' : 'conversationContent.message.response');
  const before = match.before ?? '';
  const after = match.after ?? '';
  return (
    <div id={id} className={styles.match}>
      <DottedList
        className={styles.matchHeader}
        items={[
          match.app && <span>{copilotAppName(t, match.app)}</span>,
          <span className={styles.icon}>
            <Search16Regular aria-hidden />
            <span className={styles.matchTurn}>
              {match.turn != null
                ? t('conversationContent.match.turn', { turn: formatNumber(match.turn) })
                : t('conversationContent.match.beforeFirstPrompt')}
            </span>
          </span>,
          <span>{where}</span>,
          <span>{when(match.createdUtc)}</span>,
        ]}
      />
      {match.text ? (
        <p id={`${id}-text`} className={styles.snippet}>
          {match.clippedStart && '…'}
          {before}
          <mark className={mark}>{match.text}</mark>
          {after}
          {match.clippedEnd && '…'}
        </p>
      ) : searched ? (
        <>
          <Text size={200} className={styles.muted}>{t('conversationContent.match.notPlaced')}</Text>
          <p id={`${id}-text`} className={styles.snippet}>
            {after}
            {match.clippedEnd && '…'}
          </p>
        </>
      ) : (
        <p id={`${id}-text`} className={styles.snippet}>
          {after || t(match.clippedEnd ? 'conversationContent.thread.previewTooLong' : 'conversationContent.message.textNotKept')}
          {after && match.clippedEnd && '…'}
        </p>
      )}
    </div>
  );
}

/**
 * One conversation, led by its qualifying message when filtered, otherwise its opening.
 * The whole card is one button named by that preview; the apps and metadata describe it.
 */
export default function ThreadCard({
  thread,
  buttonId,
  onOpen,
  searched = false,
}: {
  thread: ConversationThread;
  buttonId: string;
  onOpen: (thread: ConversationThread) => void;
  searched?: boolean;
}) {
  const t = useT();
  const styles = useStyles();
  const { opening } = thread;
  const started = thread.startedUtc ?? thread.firstKeptUtc;
  const openingText = opening.text ?? opening.summary;
  const topId = `${buttonId}-top`;
  const metaId = `${buttonId}-meta`;
  const matchId = `${buttonId}-match`;

  return (
    <article className={styles.card}>
      <div id={topId} className={styles.top}>
        <AppBadges thread={thread} />
        <Text size={200} className={styles.person}>
          {personLabel(t, thread.userPrincipalName, thread.personKey)}
        </Text>
      </div>
      <h3 className={styles.heading}>
        <button
          id={buttonId}
          type="button"
          className={styles.open}
          onClick={() => onOpen(thread)}
          aria-describedby={`${topId} ${metaId}`}
          aria-labelledby={thread.match ? `${matchId}-text` : undefined}
        >
          {thread.match ? (
            <span className={styles.label}>{t('conversationContent.thread.matchingMessage')}</span>
          ) : openingText != null ? (
            <>
              <span className={styles.label}>{openingLabel(t, thread)}</span>
              <span className={styles.opening}>
                {openingText}
                {opening.clipped && '…'}
              </span>
            </>
          ) : (
            <span className={mergeClasses(styles.opening, styles.openingMissing)}>
              {t(opening.clipped ? 'conversationContent.thread.previewTooLong' : 'conversationContent.thread.noOpening')}
            </span>
          )}
        </button>
      </h3>
      {thread.match && <MatchSnippet id={matchId} match={thread.match} searched={searched} />}
      <DottedList
        id={metaId}
        className={styles.meta}
        items={[
          started && <span>{t('conversationContent.thread.started', { date: when(started) })}</span>,
          thread.lastKeptUtc && thread.lastKeptUtc !== started && (
            <span>{t('conversationContent.thread.latest', { date: when(thread.lastKeptUtc) })}</span>
          ),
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
          thread.earlierNotKept && (
            <span className={styles.note}>
              <History16Regular aria-hidden />
              {t('conversationContent.thread.earlierNotKept')}
            </span>
          ),
        ]}
      />
    </article>
  );
}

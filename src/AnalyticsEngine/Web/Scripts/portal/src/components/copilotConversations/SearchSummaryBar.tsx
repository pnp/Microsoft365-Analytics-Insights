import { Button, makeStyles, tokens } from '@fluentui/react-components';
import { Edit16Regular, Search16Regular } from '@fluentui/react-icons';
import { CONVERSATION_READ_REASON_KEYS, type ConversationThreadsRequest } from '../../api/conversationContentApi';
import { formatDateRange, parseApiDate, useT } from '../../i18n';
import DottedList from './DottedList';

const PERIOD: Intl.DateTimeFormatOptions = { day: 'numeric', month: 'short', year: 'numeric', timeZone: 'UTC' };

const useStyles = makeStyles({
  bar: {
    display: 'flex',
    flexWrap: 'wrap',
    alignItems: 'center',
    gap: '8px 16px',
    padding: '10px 12px 10px 16px',
    borderRadius: tokens.borderRadiusLarge,
    border: `1px solid ${tokens.colorNeutralStroke2}`,
    backgroundColor: tokens.colorNeutralBackground2,
  },
  icon: { color: tokens.colorNeutralForeground3, flexShrink: 0 },
  facts: {
    display: 'flex',
    flexWrap: 'wrap',
    alignItems: 'baseline',
    columnGap: '8px',
    rowGap: '2px',
    flexGrow: 1,
    flexBasis: '240px',
    minWidth: 0,
    color: tokens.colorNeutralForeground2,
  },
  keyword: { fontWeight: tokens.fontWeightSemibold, color: tokens.colorNeutralForeground1, overflowWrap: 'anywhere' },
  fact: { overflowWrap: 'anywhere' },
  change: { minHeight: '32px' },
  srOnly: {
    position: 'absolute',
    width: '1px',
    height: '1px',
    marginTop: '-1px',
    marginRight: '-1px',
    marginBottom: '-1px',
    marginLeft: '-1px',
    overflow: 'hidden',
    clip: 'rect(0 0 0 0)',
    whiteSpace: 'nowrap',
  },
});

/**
 * The search being shown, folded down to one line once it has run, so the results have the page: the words searched for,
 * the period, the person, the reason and the case reference, and the way back to the form.
 */
export default function SearchSummaryBar({
  request,
  onChange,
  changeButtonId,
}: {
  request: ConversationThreadsRequest;
  onChange: () => void;
  changeButtonId: string;
}) {
  const t = useT();
  const styles = useStyles();
  const labelled = (label: string, value: string, className: string) => (
    <span className={className}>
      <span className={styles.srOnly}>{label} </span>
      {value}
    </span>
  );

  return (
    <section className={styles.bar} aria-label={t('conversationContent.summary.heading')}>
      <Search16Regular aria-hidden className={styles.icon} />
      <DottedList
        className={styles.facts}
        items={[
          request.search
            ? labelled(t('conversationContent.summary.keywordLabel'), t('conversationContent.summary.keyword', { search: request.search }), styles.keyword)
            : <span className={styles.keyword}>{t('conversationContent.summary.allConversations')}</span>,
          labelled(
            t('conversationContent.summary.periodLabel'),
            formatDateRange(parseApiDate(request.from), parseApiDate(request.to), PERIOD),
            styles.fact,
          ),
          request.userPrincipalName && labelled(t('conversationContent.summary.personLabel'), request.userPrincipalName, styles.fact),
          labelled(t('conversationContent.summary.reasonLabel'), t(CONVERSATION_READ_REASON_KEYS[request.reason]), styles.fact),
          request.caseReference && labelled(t('conversationContent.summary.caseLabel'), request.caseReference, styles.fact),
        ]}
      />
      <Button id={changeButtonId} className={styles.change} icon={<Edit16Regular />} onClick={onChange}>
        {t('conversationContent.summary.change')}
      </Button>
    </section>
  );
}

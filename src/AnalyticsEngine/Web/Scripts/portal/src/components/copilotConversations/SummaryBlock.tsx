import { Text, makeStyles, tokens } from '@fluentui/react-components';
import type { ConversationSummary } from '../../api/conversationContentApi';
import { useT, type TranslationKey } from '../../i18n';
import Highlighted from './Highlighted';

const useStyles = makeStyles({
  summary: {
    display: 'flex',
    flexDirection: 'column',
    gap: '4px',
    paddingLeft: '12px',
    borderLeft: `3px solid ${tokens.colorNeutralStroke2}`,
  },
  muted: { color: tokens.colorNeutralForeground3 },
  body: { whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' },
});

/** The model-written summary of one response, said to be a model's, or why the response has none. */
export default function SummaryBlock({ summary, search }: { summary: ConversationSummary; search?: string }) {
  const t = useT();
  const styles = useStyles();
  if (summary.outcome === 'summary') {
    return (
      <div className={styles.summary}>
        <Text weight="semibold">{t('conversationContent.message.summary')}</Text>
        <Text size={200} className={styles.muted}>{t('conversationContent.message.summaryNote')}</Text>
        <Text block className={styles.body}>
          <Highlighted text={summary.text ?? ''} search={search} />
        </Text>
      </div>
    );
  }
  const key: TranslationKey =
    summary.outcome === 'nothingToSummarise'
      ? 'conversationContent.message.summaryNothing'
      : summary.outcome === 'refused'
        ? 'conversationContent.message.summaryRefused'
        : 'conversationContent.message.summaryUnknown';
  return <Text size={200} className={styles.muted}>{t(key)}</Text>;
}

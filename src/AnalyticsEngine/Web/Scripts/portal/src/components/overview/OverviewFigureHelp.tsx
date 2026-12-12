import { Text, makeStyles, tokens } from '@fluentui/react-components';
import { useT } from '../../i18n';
import type { NamedCount } from '../../types/systemStatus';

const useStyles = makeStyles({
  root: {
    display: 'flex',
    flexDirection: 'column',
    gap: '4px',
    marginTop: '12px',
    color: tokens.colorNeutralForeground2,
  },
  summary: {
    cursor: 'pointer',
    fontSize: tokens.fontSizeBase200,
  },
  detail: {
    display: 'flex',
    flexDirection: 'column',
    gap: '6px',
    paddingTop: '6px',
  },
});

/**
 * Says how to read the figures above it: what each kind counts, and how the dates differ.
 *
 * "1,234,567 audit events" reads as a measure of something, and without this a reader cannot tell a
 * register of what exists now from everything still held, or take "all retained activity" for "all
 * activity ever" - which it is not, after a clean-up or for anything before an import was switched on.
 * Only what the figures on screen actually carry is explained, so nothing describes a line that is not
 * there; an API too old to send any of it gets no explainer at all.
 */
export default function OverviewFigureHelp({ counts }: { counts: NamedCount[] }) {
  const styles = useStyles();
  const t = useT();

  const kinds = new Set(counts.map((c) => c.kind).filter((kind): kind is string => !!kind));
  const dated = counts.some((c) => c.earliestUtc || c.newestUtc);
  const refreshed = counts.some((c) => c.lastRefreshUtc);
  if (kinds.size === 0 && !dated && !refreshed) return null;

  return (
    <div className={styles.root}>
      <Text size={200} role="note">
        {t('overview.figureHelp.summary')}
      </Text>
      <details>
        <summary className={styles.summary}>{t('overview.figureHelp.toggle')}</summary>
        <div className={styles.detail}>
          {kinds.has('inventory') && <Text size={200}>{t('overview.figureHelp.inventory')}</Text>}
          {kinds.has('retainedActivity') && <Text size={200}>{t('overview.figureHelp.retainedActivity')}</Text>}
          {kinds.has('window') && <Text size={200}>{t('overview.figureHelp.window')}</Text>}
          {dated && <Text size={200}>{t('overview.figureHelp.dates')}</Text>}
          {refreshed && <Text size={200}>{t('overview.figureHelp.refresh')}</Text>}
        </div>
      </details>
    </div>
  );
}

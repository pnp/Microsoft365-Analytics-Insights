import { Text, makeStyles, tokens } from '@fluentui/react-components';
import { formatNumber, translateActive, useT } from '../i18n';
import type { ReportChartCoverage } from '../types/reports';

const useStyles = makeStyles({
  root: {
    display: 'flex',
    flexDirection: 'column',
    gap: '4px',
    marginTop: '4px',
    color: tokens.colorNeutralForeground3,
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
  list: {
    margin: 0,
    paddingLeft: '20px',
    display: 'flex',
    flexDirection: 'column',
    gap: '2px',
  },
});

/**
 * A share as a whole percentage - except where rounding would say something false: a few scored prompts out of a
 * great many must not read "0%" (or "0.0%"), and all but a few must not read "100%" (or "100.0%"). Past one decimal
 * place it says "less than 0.1%" or "more than 99.9%"; only a share that is exactly none or all reads 0% or 100%.
 * In the active language, like {@link formatNumber}.
 */
export function coveragePercent(scored: number, total: number): string {
  const share = total > 0 ? scored / total : 0;
  const percent = (value: number, digits: number) => formatNumber(value, { style: 'percent', maximumFractionDigits: digits });
  if (share > 0 && share < 0.001) return translateActive('reports.copilotSentiment.percentBelow', { percent: percent(0.001, 1) });
  if (share > 0.999 && share < 1) return translateActive('reports.copilotSentiment.percentAbove', { percent: percent(0.999, 1) });
  const nearlyNoneOrAll = (share > 0 && share < 0.01) || (share > 0.99 && share < 1);
  return percent(share, nearlyNoneOrAll ? 1 : 0);
}

/**
 * What the Copilot prompt-sentiment line is, and how much of the period it stands for.
 *
 * The weekly figure is Azure AI Language's confidence that a prompt is worded positively. Read without that, a weekly
 * mean of 0.12 looks like a workforce that hates Copilot, when a plain instruction ("Summarise the plan") scores near 0
 * and most prompts are instructions. It is not satisfaction and not prompt quality, and the examples say so in a way a
 * reader remembers. The coverage line matters as much: unscored prompts are left out of the mean, and a prompt goes
 * unscored for several ordinary reasons, so a line drawn from a sliver of the period must say it is a sliver.
 */
export default function PromptSentimentLegend({ coverage }: { coverage?: ReportChartCoverage | null }) {
  const styles = useStyles();
  const t = useT();
  const counted = coverage != null && coverage.total > 0;

  return (
    <div className={styles.root}>
      {counted && (
        <Text size={200} block>
          {t('reports.copilotSentiment.coverage', {
            scored: formatNumber(coverage.scored),
            total: formatNumber(coverage.total),
            percent: coveragePercent(coverage.scored, coverage.total),
          })}
        </Text>
      )}
      {/* Open when nothing was scored: the chart is empty, and the reasons are the answer to "why". */}
      <details open={counted && coverage.scored === 0}>
        <summary className={styles.summary}>{t('reports.copilotSentiment.toggle')}</summary>
        <div className={styles.detail}>
          <Text size={200}>{t('reports.copilotSentiment.meaning')}</Text>
          <Text size={200} weight="semibold">{t('reports.copilotSentiment.examplesHeading')}</Text>
          <ul className={styles.list}>
            <li><Text size={200}>{t('reports.copilotSentiment.example.thankful')}</Text></li>
            <li><Text size={200}>{t('reports.copilotSentiment.example.instruction')}</Text></li>
            <li><Text size={200}>{t('reports.copilotSentiment.example.frustrated')}</Text></li>
            <li><Text size={200}>{t('reports.copilotSentiment.example.mixed')}</Text></li>
          </ul>
          <Text size={200} weight="semibold">{t('reports.copilotSentiment.unscoredHeading')}</Text>
          <ul className={styles.list}>
            <li><Text size={200}>{t('reports.copilotSentiment.unscored.off')}</Text></li>
            <li><Text size={200}>{t('reports.copilotSentiment.unscored.short')}</Text></li>
            <li><Text size={200}>{t('reports.copilotSentiment.unscored.old')}</Text></li>
            <li><Text size={200}>{t('reports.copilotSentiment.unscored.language')}</Text></li>
          </ul>
          <Text size={200}>{t('reports.copilotSentiment.responses')}</Text>
          {/* Not a reason for "no score": a spent budget defers the person's whole import, so their prompts are in neither count. */}
          <Text size={200}>{t('reports.copilotSentiment.deferred')}</Text>
        </div>
      </details>
    </div>
  );
}

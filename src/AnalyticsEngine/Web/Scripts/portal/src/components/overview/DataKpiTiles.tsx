import type { ReactElement } from 'react';
import { Card, Text, makeStyles, mergeClasses, tokens } from '@fluentui/react-components';
import {
  Apps20Regular,
  Call20Regular,
  Cloud20Regular,
  Database20Regular,
  DataUsage20Regular,
  DocumentText20Regular,
  Globe20Regular,
  History20Regular,
  Link20Regular,
  Mail20Regular,
  Money20Regular,
  People20Regular,
  PeopleTeam20Regular,
  ShieldProhibited20Regular,
  Sparkle20Regular,
} from '@fluentui/react-icons';
import type { NamedCount, DataFigureKind } from '../../types/systemStatus';
import {
  formatDateParts,
  formatNumber,
  parseApiDate,
  plural,
  useT,
  type TFunction,
  type TranslationKey,
} from '../../i18n';
import { formatCount, howLongAgo } from '../health/healthShared';

/**
 * The catalog entry for a figure the server sends, or null for one this build does not know.
 *
 * `api/SystemStatus` authors its own English `name` and `hint`. Server-authored display text
 * cannot be translated where it is written, so the SPA translates it here instead, keyed on the
 * model's stable `key` - the same one it already uses to choose the icon, and which the API
 * contract documents as independent of the display name.
 *
 * Falling back to the server's text rather than to the key matters: a deployment running a newer
 * API than SPA would otherwise show `overview.dataCount.somethingNew.name` on the home page.
 * English for one unrecognised tile is a far better failure than that.
 */
function tileText(t: TFunction, key: string, field: 'name' | 'hint', fallback: string): string {
  if (!key) return fallback;
  const catalogKey = `overview.dataCount.${key}.${field}` as TranslationKey;
  const translated = t(catalogKey);
  return translated === catalogKey ? fallback : translated;
}

/**
 * Icon per figure, keyed off the server's stable `key` rather than the display label - renaming a
 * label is a copy edit and must not silently drop the icon. Anything unrecognised (a figure added
 * server-side before this map catches up) falls back to a generic database glyph rather than a gap.
 */
const ICONS: Record<string, ReactElement> = {
  users: <People20Regular />,
  auditEvents: <History20Regular />,
  copilotInteractions: <Sparkle20Regular />,
  copilotAiInteractions: <Sparkle20Regular />,
  webHits: <Globe20Regular />,
  trackedUrls: <Link20Regular />,
  sharePointSites: <DocumentText20Regular />,
  sentEmails: <Mail20Regular />,
  teams: <PeopleTeam20Regular />,
  teamsTracked: <PeopleTeam20Regular />,
  teamsCalls: <Call20Regular />,
  powerApps: <Apps20Regular />,
  dlpMatches: <ShieldProhibited20Regular />,
  licenceTypes: <DataUsage20Regular />,
  copilotStudioCreditDays: <Money20Regular />,
  azureCostDays: <Cloud20Regular />,
};

/**
 * Every kind of figure the server can send (`DataFigureKinds` in SystemStatusApiModel.cs). Exported
 * so `serverAuthoredText.test.ts` can prove the two lists agree: a kind added on the server without
 * a label here would show its tiles with no kind line at all, with every other check green.
 */
export const FIGURE_KINDS: readonly DataFigureKind[] = ['inventory', 'retainedActivity', 'window'];

/**
 * What a figure counts, in the reader's language: the sentence for the server's stable `kind`.
 * Null for a kind this build does not know, or a window without its length - no line beats a wrong one.
 */
export function figureKindText(t: TFunction, kind: string | undefined, windowDays: number | undefined): string | null {
  switch (kind) {
    case 'inventory':
      return t('overview.figureKind.inventory');
    case 'retainedActivity':
      return t('overview.figureKind.retainedActivity');
    case 'window':
      if (!windowDays || windowDays < 1) return null;
      return t(plural(windowDays, 'overview.figureKind.window.one', 'overview.figureKind.window.other'), {
        count: formatNumber(windowDays),
      });
    default:
      return null;
  }
}

/** A date the API sends in UTC, as a calendar date in the reader's language. */
export function figureDate(iso: string): string | null {
  const date = parseApiDate(iso);
  if (Number.isNaN(date.getTime())) return null;
  return formatDateParts(date, { day: 'numeric', month: 'short', year: 'numeric', timeZone: 'UTC' });
}

/**
 * The lines under a figure saying what it counts and how old the data behind it is. Each only when the
 * server sent the fact: the dates are read only where that is cheap, and a refresh only where an import
 * records one, so a missing line means "not known", never "never".
 */
export function figureFacts(t: TFunction, figure: NamedCount): { kind: string | null; dates: string[] } {
  const dates: string[] = [];

  const earliest = figure.earliestUtc ? figureDate(figure.earliestUtc) : null;
  if (earliest) dates.push(t('overview.figureDates.earliest', { date: earliest }));

  const newest = figure.newestUtc ? figureDate(figure.newestUtc) : null;
  if (newest) dates.push(t('overview.figureDates.newest', { date: newest }));

  if (figure.lastRefreshUtc) dates.push(t('overview.figureDates.lastRefresh', { ago: howLongAgo(figure.lastRefreshUtc, t) }));

  return { kind: figureKindText(t, figure.kind, figure.windowDays), dates };
}

const useStyles = makeStyles({
  grid: {
    display: 'grid',
    gridTemplateColumns: 'repeat(auto-fill, minmax(200px, 1fr))',
    gap: '12px',
  },
  tile: {
    display: 'flex',
    flexDirection: 'column',
    gap: '2px',
    padding: '14px 16px',
  },
  head: {
    display: 'flex',
    alignItems: 'center',
    gap: '8px',
    color: tokens.colorNeutralForeground3,
  },
  label: {
    textTransform: 'uppercase',
    letterSpacing: '0.04em',
    color: tokens.colorNeutralForeground3,
  },
  value: {
    fontSize: '28px',
    lineHeight: '34px',
    fontWeight: tokens.fontWeightSemibold,
    fontVariantNumeric: 'tabular-nums',
    color: tokens.colorNeutralForeground1,
  },
  /** Nothing imported yet: muted, so a screen of real numbers reads at a glance. */
  valueEmpty: {
    color: tokens.colorNeutralForeground4,
  },
  hint: {
    color: tokens.colorNeutralForeground3,
  },
  /** What the figure counts and how old its data is, set apart from the number's own description. */
  facts: {
    display: 'flex',
    flexDirection: 'column',
    gap: '2px',
    marginTop: '6px',
    paddingTop: '6px',
    borderTop: `1px solid ${tokens.colorNeutralStroke2}`,
    color: tokens.colorNeutralForeground3,
  },
  kind: {
    color: tokens.colorNeutralForeground2,
  },
});

/**
 * The home page's headline figures, one tile per row count.
 *
 * The server decides *which* figures appear - it only returns the ones belonging to an import this
 * deployment actually runs (see SystemStatusAPIController). That matters: a permanent "Teams calls: 0"
 * for a tenant that never switched the calls import on is indistinguishable from a broken import, and
 * it is the first thing an admin sees.
 */
export default function DataKpiTiles({ counts }: { counts: NamedCount[] }) {
  const styles = useStyles();
  const t = useT();

  return (
    <div className={styles.grid}>
      {counts.map((c) => {
        const name = tileText(t, c.key, 'name', c.name);
        const hint = c.hint ? tileText(t, c.key, 'hint', c.hint) : null;
        const facts = figureFacts(t, c);
        return (
          <Card key={c.key || c.name} className={styles.tile}>
            <div className={styles.head}>
              {ICONS[c.key] ?? <Database20Regular />}
              <Text size={200} weight="semibold" className={styles.label}>
                {name}
              </Text>
            </div>
            {/* mergeClasses, not string concatenation: both rules set `color`, and only Griffel's
                merge resolves that deterministically. */}
            <span className={mergeClasses(styles.value, (c.count === null || c.count === 0) && styles.valueEmpty)}>
              {formatCount(c.count)}
            </span>
            {hint && (
              <Text size={200} className={styles.hint}>
                {hint}
              </Text>
            )}
            {(facts.kind || facts.dates.length > 0) && (
              <div className={styles.facts}>
                {facts.kind && (
                  <Text size={200} weight="semibold" className={styles.kind}>
                    {facts.kind}
                  </Text>
                )}
                {facts.dates.map((line) => (
                  <Text key={line} size={200}>
                    {line}
                  </Text>
                ))}
              </div>
            )}
          </Card>
        );
      })}
    </div>
  );
}

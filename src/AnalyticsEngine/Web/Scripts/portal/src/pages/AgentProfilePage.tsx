import { useCallback, useEffect, useState } from 'react';
import { useInRouterContext, useSearchParams } from 'react-router-dom';
import {
  Body1,
  Button,
  Card,
  Link,
  MessageBar,
  MessageBarBody,
  Select,
  Text,
  Title3,
  makeStyles,
  mergeClasses,
  tokens,
} from '@fluentui/react-components';
import { ArrowClockwise16Regular } from '@fluentui/react-icons';

import { formatDateParts, formatList, parseApiDate, plural, useT, useTNode, type TFunction, type TranslationKey } from '../i18n';
import { usePortalAccess } from '../access';
import Spinner from '../components/Spinner';
import GlobalFilterBar from '../components/globalFilter/GlobalFilterBar';
import InfoTip from '../components/shared/InfoTip';
import PiiHiddenNote from '../components/shared/PiiHiddenNote';
import { KpiGrid, type KpiDefinition } from '../components/shared/KpiGrid';
import { serverPlaceholderText } from '../components/shared/serverPlaceholder';
import { agentOriginLabel } from '../components/copilotAdoption/serverText';
import { DASH, formatCount, formatCredits, formatDay } from '../components/agentCosts/agentCostShared';
import { RoundedFiguresNote } from '../components/RoundedFiguresNote';
import {
  fetchAgentProfileCosts,
  fetchAgentProfilePeople,
  fetchAgentProfileSummary,
  isAgentNotFound,
  snapAgentProfileWindow,
} from '../api/agentProfileApi';
import { PortalPermissionError } from '../api/http';
import {
  AGENT_PROFILE_WINDOWS,
  DEFAULT_AGENT_PROFILE_WINDOW,
  type AgentProfileAzureState,
  type AgentProfileCosts,
  type AgentProfileCreditState,
  type AgentProfilePeople,
  type AgentProfileSummary,
  type AgentProfileWindowDays,
} from '../types/agentProfile';

const WINDOW_LABEL_KEYS: Record<AgentProfileWindowDays, TranslationKey> = {
  7: 'agentProfile.window.last7Days',
  28: 'agentProfile.window.last28Days',
  90: 'agentProfile.window.last90Days',
  180: 'agentProfile.window.last180Days',
};

/** The text for each kind of agent the API sends (`CopilotSpendAgentKindKeys`). `agentProfileServerCodes.test.ts` holds the two in step. */
export const AGENT_PROFILE_KIND_KEYS: Record<string, TranslationKey> = {
  customEngine: 'copilotSpend.person.usage.kind.customEngine',
  declarative: 'copilotSpend.person.usage.kind.declarative',
  unknown: 'copilotSpend.person.usage.kind.unknown',
};

/**
 * The sentence for each state of the agent's Copilot Studio credits (`AgentProfileCreditStates`). Each may use `{page}`,
 * the name of the page that sets up the billing import.
 */
export const AGENT_PROFILE_CREDIT_STATE_KEYS: Record<AgentProfileCreditState, TranslationKey> = {
  matched: 'agentProfile.costs.studio.matched',
  noMatchingLines: 'agentProfile.costs.studio.noMatchingLines',
  notImported: 'agentProfile.costs.studio.notImported',
};

/** The sentence for each state of the agent's Azure spend (`AgentProfileAzureStates`). Each may use `{page}`, the Agent costs page. */
export const AGENT_PROFILE_AZURE_STATE_KEYS: Record<AgentProfileAzureState, TranslationKey> = {
  notAttributable: 'agentProfile.costs.azure.notAttributable',
};

const DAY_MS = 86_400_000;

/** A map's entry for a code the server sent, or undefined for a code this build doesn't know - never an inherited member. */
function keyFor(map: Record<string, TranslationKey>, code: string): TranslationKey | undefined {
  return Object.prototype.hasOwnProperty.call(map, code) ? map[code] : undefined;
}

/** The URL parameters the profile is opened with: the agent's stable key and the window. */
export const AGENT_PROFILE_PARAMS = { agentKey: 'agentKey', days: 'days' } as const;

const useStyles = makeStyles({
  header: { display: 'flex', alignItems: 'flex-start', justifyContent: 'space-between', gap: '12px', flexWrap: 'wrap' },
  heading: { display: 'flex', flexDirection: 'column', gap: '4px', minWidth: 0, maxWidth: '960px' },
  eyebrow: { color: tokens.colorNeutralForeground3, textTransform: 'uppercase', letterSpacing: '0.04em' },
  title: { overflowWrap: 'anywhere' },
  controls: { display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' },
  facts: {
    display: 'grid',
    gridTemplateColumns: 'max-content minmax(0, 1fr)',
    gap: '4px 16px',
    alignItems: 'baseline',
    marginTop: '8px',
    marginBottom: 0,
  },
  factLabel: {
    display: 'inline-flex',
    alignItems: 'center',
    gap: '4px',
    color: tokens.colorNeutralForeground3,
    fontSize: tokens.fontSizeBase200,
  },
  factValue: { marginLeft: 0, fontSize: tokens.fontSizeBase200, overflowWrap: 'anywhere' },
  code: { fontFamily: tokens.fontFamilyMonospace, fontSize: tokens.fontSizeBase200, overflowWrap: 'anywhere' },
  cards: { display: 'flex', flexDirection: 'column', gap: '16px', marginTop: '16px' },
  cardHead: { display: 'flex', flexDirection: 'column', gap: '4px' },
  section: { display: 'flex', flexDirection: 'column', gap: '8px', marginTop: '16px' },
  muted: { color: tokens.colorNeutralForeground3 },
  body: { marginTop: '12px' },
  wrap: { overflowX: 'auto' },
  table: { width: '100%', borderCollapse: 'collapse', fontSize: tokens.fontSizeBase200 },
  th: {
    textAlign: 'left',
    padding: '6px 10px',
    borderBottomWidth: '1px',
    borderBottomStyle: 'solid',
    borderBottomColor: tokens.colorNeutralStroke2,
    color: tokens.colorNeutralForeground3,
    fontWeight: tokens.fontWeightSemibold,
    whiteSpace: 'nowrap',
  },
  thNumeric: { textAlign: 'right' },
  td: {
    padding: '6px 10px',
    borderBottomWidth: '1px',
    borderBottomStyle: 'solid',
    borderBottomColor: tokens.colorNeutralStroke3,
    fontSize: tokens.fontSizeBase200,
    verticalAlign: 'top',
    overflowWrap: 'anywhere',
  },
  tdNumeric: { textAlign: 'right', fontVariantNumeric: 'tabular-nums', whiteSpace: 'nowrap' },
  tdMuted: { color: tokens.colorNeutralForeground3 },
  trendRow: { display: 'flex', alignItems: 'flex-end', gap: '2px', height: '120px' },
  trendBar: { flex: '1 1 0', minWidth: '1px', borderRadius: '2px 2px 0 0', backgroundColor: tokens.colorBrandBackground },
  // A withheld date had use the reader may not be told the size of, so it is drawn full height and grey, never as a size.
  trendBarWithheld: { height: '100%', backgroundColor: tokens.colorNeutralBackground5 },
  // A date nobody used the agent on keeps its place in the period as a baseline.
  trendBarNone: { height: '2px', backgroundColor: tokens.colorNeutralStroke2 },
});

/**
 * One section's figures for the request on screen, or undefined while they load. A section never shows the figures of
 * an earlier agent or period under a new one, and a failure costs only its own section.
 */
type Loaded<T> = { key: string; ok: true; value: T } | { key: string; ok: false; error: unknown };

function useSection<T>(key: string | null, load: (signal: AbortSignal) => Promise<T>): Loaded<T> | undefined {
  const [state, setState] = useState<Loaded<T> | null>(null);
  useEffect(() => {
    if (key === null) return undefined;
    const controller = new AbortController();
    load(controller.signal).then(
      (value) => {
        if (!controller.signal.aborted) setState({ key, ok: true, value });
      },
      (error: unknown) => {
        if (!controller.signal.aborted) setState({ key, ok: false, error });
      },
    );
    return () => controller.abort();
    // `key` names everything `load` reads.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key]);
  return key !== null && state !== null && state.key === key ? state : undefined;
}

/** The window a `days` parameter asks for, snapped as the server snaps it; the default when it is absent or not a number. */
export function windowFromParam(raw: string | null | undefined): AgentProfileWindowDays {
  const value = raw ? Number(raw) : Number.NaN;
  return Number.isFinite(value) && value > 0 ? snapAgentProfileWindow(value) : DEFAULT_AGENT_PROFILE_WINDOW;
}

/** Every date of a period, both ends included, as UTC midnights in milliseconds. */
function dateSpine(from: string, to: string): number[] {
  const start = parseApiDate(from).getTime();
  const end = parseApiDate(to).getTime();
  const dates: number[] = [];
  if (Number.isNaN(start) || Number.isNaN(end)) return dates;
  for (let at = start; at <= end && dates.length <= 366; at += DAY_MS) dates.push(at);
  return dates;
}

function dayText(at: number): string {
  return formatDateParts(new Date(at), { day: 'numeric', month: 'short', year: 'numeric', timeZone: 'UTC' });
}

function errorText(error: unknown, t: TFunction): string {
  // The API layer words every failure it recognises in the reader's language.
  return error instanceof Error && error.message ? error.message : t('errors.agentProfile.loadFailed');
}

function departmentText(name: string | null, t: TFunction): string {
  return name ? serverPlaceholderText(t, name) : t('common.serverPlaceholder.noDepartmentCapitalised');
}

/**
 * One agent's profile (milestone 28): how it was used in a period - counted turns, people, active days, the daily trend
 * and departments - who used it most, and what a billing source attributes to it. Opened from an agent list by the
 * agent's stable key, never by its name, which can change.
 *
 * Usage, people and costs load separately, so each waits, shows or fails on its own, and a reader without See PII never
 * asks for the people list. Prompts and responses are deliberately not here: see the agent profile section of the
 * portal README for how they will be shown, and when they can't be.
 */
export default function AgentProfilePage() {
  return useInRouterContext() ? <RoutedAgentProfile /> : <AgentProfileView agentKey={null} />;
}

function RoutedAgentProfile() {
  const [params, setParams] = useSearchParams();
  const raw = params.get(AGENT_PROFILE_PARAMS.agentKey);
  const agentKey = raw && raw.trim() ? raw : null;
  const days = windowFromParam(params.get(AGENT_PROFILE_PARAMS.days));
  const onDaysChange = useCallback(
    (next: AgentProfileWindowDays) => {
      setParams(
        (current) => {
          const updated = new URLSearchParams(current);
          updated.set(AGENT_PROFILE_PARAMS.days, String(next));
          return updated;
        },
        { replace: true },
      );
    },
    [setParams],
  );
  return <AgentProfileView agentKey={agentKey} days={days} onDaysChange={onDaysChange} />;
}

export function AgentProfileView({
  agentKey,
  days: controlledDays,
  onDaysChange,
}: {
  agentKey: string | null;
  days?: AgentProfileWindowDays;
  onDaysChange?: (days: AgentProfileWindowDays) => void;
}) {
  const styles = useStyles();
  const t = useT();
  const canSeePii = usePortalAccess().seePii;

  const [ownDays, setOwnDays] = useState<AgentProfileWindowDays>(DEFAULT_AGENT_PROFILE_WINDOW);
  const days = controlledDays ?? ownDays;
  const setDays = (next: AgentProfileWindowDays) => {
    if (controlledDays === undefined) setOwnDays(next);
    onDaysChange?.(next);
  };
  const [reloadToken, setReloadToken] = useState(0);

  const requestKey = agentKey ? `${agentKey}|${days}|${reloadToken}` : null;
  const key = agentKey ?? '';
  const summary = useSection(requestKey, (signal) => fetchAgentProfileSummary(key, days, signal));
  const people = useSection(canSeePii ? requestKey : null, (signal) => fetchAgentProfilePeople(key, days, signal));
  const costs = useSection(requestKey, (signal) => fetchAgentProfileCosts(key, days, signal));

  if (!agentKey) return <NoAgentChosen />;

  const loading = !summary || !costs || (canSeePii && !people);
  const notFound = summary !== undefined && !summary.ok && isAgentNotFound(summary.error);
  const agent = summary?.ok ? summary.value.agent : null;
  const name = agent?.name ? serverPlaceholderText(t, agent.name) : null;
  const period = summary?.ok ? summary.value : costs?.ok ? costs.value : null;
  const otherNames = (agent?.otherNames ?? []).map((n) => serverPlaceholderText(t, n));

  return (
    <>
      <div className={styles.header}>
        <div className={styles.heading}>
          <Text size={200} className={styles.eyebrow}>
            {t('agentProfile.title')}
          </Text>
          <Title3 block className={styles.title}>
            {name ?? agentKey}
          </Title3>
          <Body1 block>{t('agentProfile.intro')}</Body1>
          {period && (
            <Text size={200} className={styles.muted}>
              {t('agentProfile.period', { from: formatDay(period.from), to: formatDay(period.to) })}
            </Text>
          )}
          <dl className={styles.facts}>
            {agent && (
              <>
                <dt className={styles.factLabel}>{t('agentProfile.identity.origin')}</dt>
                <dd className={styles.factValue}>{agentOriginLabel(t, agent.originKey)}</dd>
                <dt className={styles.factLabel}>{t('agentProfile.identity.kind')}</dt>
                <dd className={styles.factValue}>{t(keyFor(AGENT_PROFILE_KIND_KEYS, agent.kindKey) ?? AGENT_PROFILE_KIND_KEYS.unknown)}</dd>
              </>
            )}
            <dt className={styles.factLabel}>{t('agentProfile.identity.agentId')}</dt>
            <dd className={mergeClasses(styles.factValue, styles.code)}>{agentKey}</dd>
            {otherNames.length > 0 && (
              <>
                <dt className={styles.factLabel}>
                  {t('agentProfile.identity.otherNames')}
                  <InfoTip title={t('agentProfile.identity.otherNames')} content={{ what: t('agentProfile.identity.otherNames.what') }} />
                </dt>
                <dd className={styles.factValue}>{formatList(otherNames)}</dd>
              </>
            )}
          </dl>
        </div>
        <div className={styles.controls}>
          <Select
            value={String(days)}
            onChange={(_: unknown, d: { value: string }) => setDays(windowFromParam(d.value))}
            aria-label={t('agentProfile.window.ariaLabel')}
          >
            {AGENT_PROFILE_WINDOWS.map((w) => (
              <option key={w} value={w}>
                {t(WINDOW_LABEL_KEYS[w])}
              </option>
            ))}
          </Select>
          <Button
            appearance="subtle"
            icon={<ArrowClockwise16Regular />}
            disabled={loading}
            onClick={() => setReloadToken((n) => n + 1)}
          >
            {t('common.action.refresh')}
          </Button>
        </div>
      </div>

      <GlobalFilterBar note={t('globalFilter.note.agentProfile')} />

      <div className={styles.cards}>
        <UsageCard summary={summary} />
        {summary?.ok && <DepartmentsCard summary={summary.value} />}
        {!notFound && (canSeePii ? <PeopleCard people={people} /> : <PiiHiddenNote />)}
        <CostsCard costs={costs} />
      </div>
    </>
  );
}

function NoAgentChosen() {
  const styles = useStyles();
  const t = useT();
  const tNode = useTNode();
  return (
    <>
      <Title3 block>{t('agentProfile.title')}</Title3>
      <div className={styles.cards}>
        <Card>
          <Text weight="semibold">{t('agentProfile.noAgent.title')}</Text>
          <Text>
            {tNode('agentProfile.noAgent.body', {
              adoption: <Link href="#/insights/copilot-adoption">{t('app.route.copilotAdoption')}</Link>,
              costs: <Link href="#/insights/agent-costs">{t('app.route.agentCosts')}</Link>,
            })}
          </Text>
        </Card>
      </div>
    </>
  );
}

function UsageCard({ summary }: { summary: Loaded<AgentProfileSummary> | undefined }) {
  const styles = useStyles();
  const t = useT();

  let body;
  if (!summary) {
    body = <Spinner size={24} label={t('agentProfile.usage.loading')} />;
  } else if (!summary.ok) {
    body = isAgentNotFound(summary.error) ? (
      <MessageBar intent="info">
        <MessageBarBody>{t('agentProfile.usage.notFound')}</MessageBarBody>
      </MessageBar>
    ) : (
      <MessageBar intent="error">
        <MessageBarBody>{errorText(summary.error, t)}</MessageBarBody>
      </MessageBar>
    );
  } else if (summary.value.withheld) {
    body = (
      <Text block className={styles.muted} role="status">
        {t('agentProfile.usage.withheld', { count: formatCount(summary.value.minPeople) })}
      </Text>
    );
  } else if (!summary.value.turns) {
    body = (
      <Text block className={styles.muted} role="status">
        {summary.value.scoped ? t('agentProfile.usage.noneScoped') : t('agentProfile.usage.none')}
      </Text>
    );
  } else {
    body = <UsageFigures summary={summary.value} />;
  }

  return (
    <Card>
      <Text weight="semibold" size={400}>
        {t('agentProfile.usage.title')}
      </Text>
      <div className={styles.body}>{body}</div>
    </Card>
  );
}

function UsageFigures({ summary }: { summary: AgentProfileSummary }) {
  const styles = useStyles();
  const t = useT();
  const spine = dateSpine(summary.from, summary.to);
  // Without See PII, a first or last date in a week withheld whole is null although the agent was used.
  const used = (summary.activeDays ?? 0) > 0;

  const kpis: KpiDefinition[] = [
    {
      key: 'turns',
      label: t('agentProfile.kpi.turns'),
      value: formatCount(summary.turns),
      info: { what: t('agentProfile.kpi.turns.what'), how: t('agentProfile.kpi.turns.how') },
    },
    {
      key: 'people',
      label: t('agentProfile.kpi.people'),
      value: formatCount(summary.users),
      info: { what: t('agentProfile.kpi.people.what'), how: t('agentProfile.kpi.people.how') },
    },
    {
      key: 'activeDays',
      label: t('agentProfile.kpi.activeDays'),
      value: formatCount(summary.activeDays),
      hint: t('agentProfile.kpi.activeDays.hint', { days: formatCount(spine.length) }),
      info: { what: t('agentProfile.kpi.activeDays.what'), how: t('agentProfile.kpi.activeDays.how') },
    },
    {
      key: 'lastUsed',
      label: t('agentProfile.kpi.lastUsed'),
      value: summary.lastActiveDate || !used ? formatDay(summary.lastActiveDate) : t('agentProfile.kpi.lastUsed.withheld'),
      hint: summary.firstActiveDate
        ? t('agentProfile.kpi.lastUsed.hint', { date: formatDay(summary.firstActiveDate) })
        : used
          ? t('agentProfile.kpi.lastUsed.hintWithheld')
          : undefined,
      info: { what: t('agentProfile.kpi.lastUsed.what'), how: t('agentProfile.kpi.lastUsed.how') },
    },
  ];

  const byDate = new Map(summary.trend.map((d) => [parseApiDate(d.date).getTime(), d]));
  const shown = summary.trend.filter((d) => !d.withheld && d.turns !== null);
  const peak = shown.reduce((max, d) => Math.max(max, d.turns ?? 0), 0);
  const anyWithheld = summary.trend.some((d) => d.withheld);

  return (
    <>
      <RoundedFiguresNote rounded={summary.rounded} exactPeriod={t(WINDOW_LABEL_KEYS[DEFAULT_AGENT_PROFILE_WINDOW])} />
      <KpiGrid items={kpis} />
      {spine.length > 0 && (
        <div className={styles.section}>
          <Text weight="semibold">{t('agentProfile.trend.title')}</Text>
          <div className={styles.trendRow} role="list" aria-label={t('agentProfile.trend.title')}>
            {spine.map((at) => {
              const day = byDate.get(at);
              const when = dayText(at);
              if (!day) {
                const label = t('agentProfile.trend.barNone', { day: when });
                return (
                  <div key={at} role="listitem" aria-label={label} title={label} className={mergeClasses(styles.trendBar, styles.trendBarNone)} />
                );
              }
              if (day.withheld || day.turns === null) {
                const label = t('agentProfile.trend.barWithheld', { day: when });
                return (
                  <div key={at} role="listitem" aria-label={label} title={label} className={mergeClasses(styles.trendBar, styles.trendBarWithheld)} />
                );
              }
              const label =
                day.users === null
                  ? t('agentProfile.trend.barTurnsOnly', { day: when, turns: formatCount(day.turns) })
                  : t('agentProfile.trend.bar', { day: when, turns: formatCount(day.turns), users: formatCount(day.users) });
              return (
                <div
                  key={at}
                  role="listitem"
                  aria-label={label}
                  title={label}
                  className={styles.trendBar}
                  style={{ height: `${peak > 0 ? Math.max(2, (day.turns / peak) * 100) : 2}%` }}
                />
              );
            })}
          </div>
          {peak > 0 && (
            <Text size={200} className={styles.muted}>
              {/* With a date withheld, the busiest day shown need not be the busiest day. */}
              {t(
                anyWithheld
                  ? plural(peak, 'agentProfile.trend.captionShown.one', 'agentProfile.trend.captionShown.other')
                  : plural(peak, 'agentProfile.trend.caption.one', 'agentProfile.trend.caption.other'),
                {
                  from: dayText(spine[0]),
                  to: dayText(spine[spine.length - 1]),
                  peak: formatCount(peak),
                },
              )}
            </Text>
          )}
          {anyWithheld && (
            <Text size={200} className={styles.muted}>
              {t('agentProfile.trend.withheldNote', { count: formatCount(summary.minPeople) })}
            </Text>
          )}
        </div>
      )}
    </>
  );
}

function DepartmentsCard({ summary }: { summary: AgentProfileSummary }) {
  const styles = useStyles();
  const t = useT();
  // The usage card says why there is nothing to break down.
  if (summary.withheld || !summary.turns || !summary.users) return null;
  // A reader without See PII is given people per department and never turns: beside the turns per day, a department's
  // turns could give back those of a day withheld for too few people.
  const showTurns = summary.departments.some((d) => d.turns !== null);

  return (
    <Card>
      <div className={styles.cardHead}>
        <Text weight="semibold" size={400}>
          {t('agentProfile.departments.title')}
        </Text>
        <Text size={200} className={styles.muted}>
          {t('agentProfile.departments.intro')}
        </Text>
      </div>
      {summary.departments.length === 0 ? (
        <Text block className={mergeClasses(styles.body, styles.muted)} role="status">
          {t('agentProfile.departments.empty')}
        </Text>
      ) : (
        <div className={mergeClasses(styles.wrap, styles.body)}>
          <table className={styles.table}>
            <thead>
              <tr>
                <th className={styles.th}>{t('agentProfile.departments.col.department')}</th>
                <th className={mergeClasses(styles.th, styles.thNumeric)}>{t('agentProfile.departments.col.people')}</th>
                {showTurns && <th className={mergeClasses(styles.th, styles.thNumeric)}>{t('agentProfile.departments.col.turns')}</th>}
              </tr>
            </thead>
            <tbody>
              {summary.departments.map((d) => (
                <tr key={d.name ?? ''}>
                  <td className={mergeClasses(styles.td, d.name ? undefined : styles.tdMuted)}>{departmentText(d.name, t)}</td>
                  <td className={mergeClasses(styles.td, styles.tdNumeric)}>{formatCount(d.users)}</td>
                  {showTurns && <td className={mergeClasses(styles.td, styles.tdNumeric)}>{formatCount(d.turns)}</td>}
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
      {!showTurns && summary.departments.length > 0 && (
        <Text size={200} className={styles.muted}>
          {t('agentProfile.departments.turnsWithheld')}
        </Text>
      )}
      {summary.moreDepartments && summary.departments.length > 0 && (
        <Text size={200} className={styles.muted}>
          {t('agentProfile.departments.more', { count: formatCount(summary.departments.length) })}
        </Text>
      )}
      {summary.minPeople !== null && (
        <Text size={200} className={styles.muted}>
          {t('agentProfile.departments.floor', { count: formatCount(summary.minPeople) })}
        </Text>
      )}
    </Card>
  );
}

function PeopleCard({ people }: { people: Loaded<AgentProfilePeople> | undefined }) {
  const styles = useStyles();
  const t = useT();

  if (people && !people.ok) {
    // The usage card already says no record names the agent; a refusal means the reader's access has changed.
    if (isAgentNotFound(people.error)) return null;
    if (people.error instanceof PortalPermissionError) return <PiiHiddenNote />;
  }

  let body;
  if (!people) {
    body = <Spinner size={24} label={t('agentProfile.people.loading')} />;
  } else if (!people.ok) {
    body = (
      <MessageBar intent="error">
        <MessageBarBody>{errorText(people.error, t)}</MessageBarBody>
      </MessageBar>
    );
  } else if (people.value.people.length === 0) {
    body = (
      <Text block className={styles.muted} role="status">
        {t('agentProfile.people.empty')}
      </Text>
    );
  } else {
    body = (
      <>
        <div className={styles.wrap}>
          <table className={styles.table}>
            <thead>
              <tr>
                <th className={styles.th}>{t('agentProfile.people.col.person')}</th>
                <th className={styles.th}>{t('agentProfile.people.col.department')}</th>
                <th className={styles.th}>{t('agentProfile.people.col.jobTitle')}</th>
                <th className={mergeClasses(styles.th, styles.thNumeric)}>{t('agentProfile.people.col.turns')}</th>
                <th className={mergeClasses(styles.th, styles.thNumeric)}>{t('agentProfile.people.col.activeDays')}</th>
                <th className={styles.th}>{t('agentProfile.people.col.lastUsed')}</th>
              </tr>
            </thead>
            <tbody>
              {people.value.people.map((p) => (
                <tr key={p.userPrincipalName}>
                  <td className={styles.td}>{p.userPrincipalName}</td>
                  <td className={mergeClasses(styles.td, p.department ? undefined : styles.tdMuted)}>{departmentText(p.department, t)}</td>
                  <td className={mergeClasses(styles.td, p.jobTitle ? undefined : styles.tdMuted)}>{p.jobTitle || DASH}</td>
                  <td className={mergeClasses(styles.td, styles.tdNumeric)}>{formatCount(p.turns)}</td>
                  <td className={mergeClasses(styles.td, styles.tdNumeric)}>{formatCount(p.activeDays)}</td>
                  <td className={mergeClasses(styles.td, styles.tdNumeric)}>{formatDay(p.lastActiveDate)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
        {people.value.morePeople && (
          <Text size={200} className={styles.muted}>
            {t('agentProfile.people.more', { count: formatCount(people.value.people.length) })}
          </Text>
        )}
      </>
    );
  }

  return (
    <Card>
      <div className={styles.cardHead}>
        <Text weight="semibold" size={400}>
          {t('agentProfile.people.title')}
        </Text>
        <Text size={200} className={styles.muted}>
          {t('agentProfile.people.intro')}
        </Text>
      </div>
      <div className={styles.body}>{body}</div>
    </Card>
  );
}

function CostsCard({ costs }: { costs: Loaded<AgentProfileCosts> | undefined }) {
  const styles = useStyles();
  const t = useT();

  let body;
  if (!costs) {
    body = <Spinner size={24} label={t('agentProfile.costs.loading')} />;
  } else if (!costs.ok) {
    body = (
      <MessageBar intent="error">
        <MessageBarBody>{errorText(costs.error, t)}</MessageBarBody>
      </MessageBar>
    );
  } else {
    const credits = costs.value.studioCredits;
    const creditSentence = keyFor(AGENT_PROFILE_CREDIT_STATE_KEYS, credits.state);
    const azureSentence = keyFor(AGENT_PROFILE_AZURE_STATE_KEYS, costs.value.azureSpend.state);
    body = (
      <>
        <div className={styles.section}>
          <Text weight="semibold">{t('agentProfile.costs.studio.title')}</Text>
          {creditSentence && (
            <Text size={200} className={styles.muted}>
              {t(creditSentence, { page: t('app.route.agentCostConnection') })}
            </Text>
          )}
          {credits.state === 'matched' &&
            (credits.withheld ? (
              <Text block role="status">
                {t('agentProfile.costs.studio.withheld', { count: formatCount(costs.value.minPeople) })}
              </Text>
            ) : (
              <CreditFigures costs={costs.value} />
            ))}
        </div>
        <div className={styles.section}>
          <Text weight="semibold">{t('agentProfile.costs.azure.title')}</Text>
          {azureSentence && (
            <Text size={200} className={styles.muted}>
              {t(azureSentence, { page: t('app.route.agentCosts') })}
            </Text>
          )}
        </div>
      </>
    );
  }

  return (
    <Card>
      <div className={styles.cardHead}>
        <Text weight="semibold" size={400}>
          {t('agentProfile.costs.title')}
        </Text>
        <Text size={200} className={styles.muted}>
          {t('agentProfile.costs.intro')}
        </Text>
      </div>
      {body}
      <Text block size={200} className={mergeClasses(styles.body, styles.muted)}>
        {t('agentProfile.costs.neverPerPerson')}
      </Text>
    </Card>
  );
}

function CreditFigures({ costs }: { costs: AgentProfileCosts }) {
  const styles = useStyles();
  const t = useT();
  const credits = costs.studioCredits;
  const spine = dateSpine(costs.from, costs.to);
  const byDate = new Map(credits.days.map((d) => [parseApiDate(d.date).getTime(), d.billedCredits]));
  const peak = credits.days.reduce((max, d) => Math.max(max, d.billedCredits), 0);
  const floored = costs.minPeople !== null;

  const kpis: KpiDefinition[] = [
    {
      key: 'billed',
      label: t('agentProfile.costs.kpi.billed'),
      value: formatCredits(credits.billedCredits),
      hint: t('agentProfile.costs.kpi.billed.hint'),
      info: {
        what: t('agentProfile.costs.kpi.billed.what'),
        how: floored
          ? t('agentProfile.costs.kpi.billed.howFloored', { count: formatCount(costs.minPeople) })
          : t('agentProfile.costs.kpi.billed.how'),
      },
    },
    {
      key: 'days',
      label: t('agentProfile.costs.kpi.days'),
      // A billing line can bill nothing, so a date with lines is not a date billed.
      value: formatCount(credits.days.filter((d) => d.billedCredits > 0).length),
      info: { what: floored ? t('agentProfile.costs.kpi.days.whatFloored') : t('agentProfile.costs.kpi.days.what') },
    },
  ];

  return (
    <>
      <KpiGrid items={kpis} />
      {credits.someLinesWithheld && (
        <Text size={200} className={styles.muted}>
          {t('agentProfile.costs.studio.someWithheld', { count: formatCount(costs.minPeople) })}
        </Text>
      )}
      {spine.length > 0 && (
        <>
          <Text weight="semibold">{t('agentProfile.costs.trend.title')}</Text>
          <div className={styles.trendRow} role="list" aria-label={t('agentProfile.costs.trend.title')}>
            {spine.map((at) => {
              const billed = byDate.get(at);
              const when = dayText(at);
              if (billed === undefined) {
                const label = t('agentProfile.costs.trend.barNone', { day: when });
                return (
                  <div key={at} role="listitem" aria-label={label} title={label} className={mergeClasses(styles.trendBar, styles.trendBarNone)} />
                );
              }
              const label = t('agentProfile.costs.trend.bar', { day: when, credits: formatCredits(billed) });
              return (
                <div
                  key={at}
                  role="listitem"
                  aria-label={label}
                  title={label}
                  className={styles.trendBar}
                  style={{ height: `${peak > 0 ? Math.max(2, (billed / peak) * 100) : 2}%` }}
                />
              );
            })}
          </div>
        </>
      )}
      {credits.environments.length > 0 && (
        <>
          <Text weight="semibold">{t('agentProfile.costs.environments.title')}</Text>
          <div className={styles.wrap}>
            <table className={styles.table}>
              <thead>
                <tr>
                  <th className={styles.th}>{t('agentProfile.costs.environments.col.environment')}</th>
                  <th className={mergeClasses(styles.th, styles.thNumeric)}>{t('agentProfile.costs.environments.col.credits')}</th>
                </tr>
              </thead>
              <tbody>
                {credits.environments.map((e) => (
                  <tr key={e.environmentId ?? ''}>
                    <td className={styles.td}>
                      {e.environmentName ? (
                        <Text size={200}>{e.environmentName}</Text>
                      ) : (
                        <Text size={200} className={styles.muted}>
                          {t('agentProfile.costs.environments.unnamed')}
                        </Text>
                      )}
                      {e.environmentId && (
                        <Text block size={100} className={mergeClasses(styles.code, styles.muted)}>
                          {e.environmentId}
                        </Text>
                      )}
                    </td>
                    <td className={mergeClasses(styles.td, styles.tdNumeric)}>{formatCredits(e.billedCredits)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        </>
      )}
    </>
  );
}

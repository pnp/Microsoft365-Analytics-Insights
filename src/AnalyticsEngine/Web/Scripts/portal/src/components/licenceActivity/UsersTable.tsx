import { Fragment, useState } from 'react';
import { makeStyles, tokens, Text, Badge, Button, Tooltip } from '@fluentui/react-components';
import { ChevronDown16Regular, ChevronRight16Regular } from '@fluentui/react-icons';
import type { LicenceActivityEvidence, LicenceActivityUser, WorkloadKey } from '../../types/licenceActivity';
import { WORKLOADS } from '../../types/licenceActivity';
import { formatNumber, useT, type TFunction } from '../../i18n';
import { BAND_METHOD_KEY, bandColour, bandForeground, bandLabel, frequencyPct } from './bands';
import { DASH, formatAge, formatCount, formatDate } from './format';
import { statusMeta } from './statuses';
import { measureLabel, sourceLabel } from './sources';
import { useLaTableStyles } from './tableStyles';

const useStyles = makeStyles({
  user: {
    display: 'flex',
    flexDirection: 'column',
    minWidth: '180px',
  },
  muted: {
    color: tokens.colorNeutralForeground3,
  },
  disabled: {
    color: tokens.colorPaletteRedForeground1,
  },
  reason: {
    color: tokens.colorNeutralForeground3,
  },
  rank: {
    color: tokens.colorNeutralForeground3,
    fontVariantNumeric: 'tabular-nums',
    width: '36px',
  },
  bandBadge: {
    whiteSpace: 'nowrap',
  },
  toggle: {
    minWidth: '24px',
    width: '24px',
  },
  empty: {
    color: tokens.colorNeutralForeground3,
    padding: '18px 0',
    textAlign: 'center',
  },
  detail: {
    backgroundColor: tokens.colorNeutralBackground2,
  },
  detailInner: {
    padding: '8px 12px',
  },
  detailTitle: {
    color: tokens.colorNeutralForeground2,
    marginBottom: '6px',
  },
  detailTable: {
    width: '100%',
    borderCollapse: 'collapse',
  },
  detailCell: {
    padding: '4px 8px',
    verticalAlign: 'top',
    borderBottomWidth: '1px',
    borderBottomStyle: 'solid',
    borderBottomColor: tokens.colorNeutralStroke3,
  },
  detailHead: {
    textAlign: 'left',
    padding: '4px 8px',
    color: tokens.colorNeutralForeground3,
    fontWeight: tokens.fontWeightSemibold,
    whiteSpace: 'nowrap',
  },
});

function evidenceFor(user: LicenceActivityUser, workload: WorkloadKey | string): LicenceActivityEvidence | null {
  return user.workloads.find((w) => w.workload === workload) ?? null;
}

function isUnknown(ev: LicenceActivityEvidence | null): boolean {
  // The band is authoritative (LicenceActivityRules.Band returns "unknown" for incomplete coverage).
  return !ev || ev.band === 'unknown';
}

/** An activity average to one decimal, or the unknown marker when not measured (never 0). */
function formatAverage(ev: LicenceActivityEvidence | null, t: TFunction): string {
  const value = ev?.averageActions;
  if (value == null || (isUnknown(ev) && value <= 0)) return t('licenceActivity.common.unknown');
  return formatNumber(Math.round(value * 10) / 10);
}

/** Active/measured counts with expected context, distinguishing "nothing measured" from a real 0. */
function formatSamples(ev: LicenceActivityEvidence | null, t: TFunction): string {
  if (!ev) return t('licenceActivity.common.unknown');
  if (ev.observedSamples <= 0) {
    return `${DASH}; ${t('licenceActivity.users.samplesMeasured', {
      observed: formatNumber(ev.observedSamples),
      expected: formatNumber(ev.expectedSamples),
    })}`;
  }
  const active = isUnknown(ev) && ev.activeSamples === 0 ? DASH : formatCount(ev.activeSamples);
  const base = `${active} / ${formatCount(ev.observedSamples)}`;
  return ev.observedSamples !== ev.expectedSamples
    ? t('licenceActivity.users.activeObservedOfExpected', { base, expected: formatNumber(ev.expectedSamples) })
    : base;
}

/** A band badge - grey "Unknown" when incomplete, coloured otherwise. `showReason` adds the coverage
 *  reason under an unknown badge (used in the main row; off in the detail, which has a status column). */
function BandCell({ ev, showReason = true }: { ev: LicenceActivityEvidence | null; showReason?: boolean }) {
  const styles = useStyles();
  const t = useT();
  const unknown = isUnknown(ev);
  const shown = unknown ? 'unknown' : ev?.band ?? 'unknown';
  // Only surface a reason that ADDS information: a literal "unknown" status would just repeat the badge.
  const reason = showReason && unknown && ev && ev.status && ev.status !== 'unknown' ? statusMeta(ev.status, t).label : null;
  return (
    <span style={{ display: 'inline-flex', flexDirection: 'column', gap: '2px' }}>
      <Badge
        className={styles.bandBadge}
        size="small"
        style={{ backgroundColor: bandColour(shown), color: bandForeground(shown) }}
      >
        {unknown ? t('licenceActivity.common.unknown') : bandLabel(t, shown)}
      </Badge>
      {reason && (
        <Text size={100} className={styles.reason}>
          {reason}
        </Text>
      )}
    </span>
  );
}

/** The expandable per-user panel: every workload's evidence, so an admin can inspect the same person
 *  without re-ranking the list by a different workload. */
function AllWorkloadsDetail({ user }: { user: LicenceActivityUser }) {
  const styles = useStyles();
  const t = useT();
  return (
    <div className={styles.detailInner}>
      <Text size={200} weight="semibold" block className={styles.detailTitle}>
        {t('licenceActivity.users.everyServiceFor', { user: user.userPrincipalName })}
      </Text>
      <table className={styles.detailTable}>
        <thead>
          <tr>
            <th className={styles.detailHead}>{t('licenceActivity.common.service')}</th>
            <th className={styles.detailHead}>{t('licenceActivity.common.data')}</th>
            <th className={styles.detailHead}>{t('licenceActivity.common.activity')}</th>
            <th className={styles.detailHead}>{t('licenceActivity.users.whereItComesFrom')}</th>
            <th className={styles.detailHead}>{t('licenceActivity.users.activeMeasuredExpected')}</th>
            <th className={styles.detailHead}>{t('licenceActivity.common.average')}</th>
            <th className={styles.detailHead}>{t('licenceActivity.common.lastActive')}</th>
          </tr>
        </thead>
        <tbody>
          {WORKLOADS.map((w) => {
            const ev = evidenceFor(user, w.key);
            const meta = statusMeta(ev?.status, t);
            return (
              <tr key={w.key}>
                <td className={styles.detailCell}>
                  <Text size={200} weight="semibold">
                    {w.label}
                  </Text>
                </td>
                <td className={styles.detailCell}>
                  <Text size={200}>{meta.label}</Text>
                  {meta.explanation && (
                    <Text size={100} block className={styles.reason}>
                      {meta.explanation}
                    </Text>
                  )}
                </td>
                <td className={styles.detailCell}>
                  <BandCell ev={ev} showReason={false} />
                </td>
                <td className={styles.detailCell}>
                  <Text size={200}>
                    {sourceLabel(ev?.source, t) || DASH}
                    {measureLabel(ev?.measureKey, ev?.measure, t) ? ` \u00b7 ${measureLabel(ev?.measureKey, ev?.measure, t)}` : ''}
                  </Text>
                </td>
                <td className={styles.detailCell}>
                  <Text size={200}>{formatSamples(ev, t)}</Text>
                </td>
                <td className={styles.detailCell}>
                  <Text size={200}>{formatAverage(ev, t)}</Text>
                </td>
                <td className={styles.detailCell}>
                  <Text size={200}>{formatDate(ev?.lastActivityUtc)}</Text>
                </td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </div>
  );
}

interface UsersTableProps {
  rows: LicenceActivityUser[];
  /** Which workload's evidence to render in the main row for each user. */
  workload: WorkloadKey;
  workloadLabel: string;
  /** Show a leading rank column (used by the most/least highlight lists). */
  showRank?: boolean;
  /** Rank of the first row (1-based). Lets a paged browse continue the numbering across pages. */
  startRank?: number;
  emptyText?: string;
}

/**
 * The drill-down user list. Identifier-first (UPN only - no display names are imported). The main row
 * summarises the SELECTED workload; each row expands to show ALL FIVE workloads' evidence (status,
 * source, measure, active/observed/expected samples, average and last activity), so the same person
 * can be inspected across workloads without re-ranking the list.
 *
 * Every figure is unknown-aware: an incomplete-coverage band shows "Unknown" with the reason, and
 * "nothing observed" is a dash rather than a zero that would read as measured inactivity.
 */
export default function UsersTable({
  rows,
  workload,
  workloadLabel,
  showRank,
  startRank = 1,
  emptyText,
}: UsersTableProps) {
  const styles = useStyles();
  const table = useLaTableStyles();
  const t = useT();
  const [expanded, setExpanded] = useState<Set<number>>(new Set());

  const toggle = (userId: number): void =>
    setExpanded((prev) => {
      const next = new Set(prev);
      if (next.has(userId)) next.delete(userId);
      else next.add(userId);
      return next;
    });

  if (rows.length === 0) {
    return <div className={styles.empty}>{emptyText ?? t('licenceActivity.users.nobodyToShow')}</div>;
  }

  const colSpan = 7 + (showRank ? 1 : 0);

  return (
    <div className={table.wrap}>
      <table className={table.table}>
        <thead>
          <tr>
            <th className={table.th} aria-label={t('licenceActivity.users.expandAria')} />
            {showRank && <th className={`${table.th} ${table.thNumeric}`}>#</th>}
            <th className={table.th}>{t('licenceActivity.users.person')}</th>
            <th className={table.th}>{t('licenceActivity.common.department')}</th>
            <th className={table.th}>
              <Tooltip relationship="description" content={t(BAND_METHOD_KEY)}>
                <span style={{ borderBottom: `1px dotted ${tokens.colorNeutralForeground4}`, cursor: 'help' }}>
                  {t('licenceActivity.users.workloadActivity', { workload: workloadLabel })}
                </span>
              </Tooltip>
            </th>
            <th className={`${table.th} ${table.thNumeric}`}>{t('licenceActivity.users.averageActions')}</th>
            <th className={`${table.th} ${table.thNumeric}`}>{t('licenceActivity.users.activeMeasured')}</th>
            <th className={table.th}>{t('licenceActivity.common.lastActive')}</th>
          </tr>
        </thead>
        <tbody>
          {rows.map((row, index) => {
            const ev = evidenceFor(row, workload);
            const open = expanded.has(row.userId);
            return (
              <Fragment key={row.userId}>
                <tr>
                  <td className={table.td}>
                    <Button
                      className={styles.toggle}
                      appearance="subtle"
                      size="small"
                      icon={open ? <ChevronDown16Regular /> : <ChevronRight16Regular />}
                      aria-expanded={open}
                      aria-label={t('licenceActivity.users.showAllServicesFor', { user: row.userPrincipalName })}
                      onClick={() => toggle(row.userId)}
                    />
                  </td>
                  {showRank && (
                    <td className={`${table.td} ${table.tdNumeric} ${styles.rank}`}>{startRank + index}</td>
                  )}
                  <td className={table.td}>
                    <span className={styles.user}>
                      <Text size={200} weight="semibold">
                        {row.userPrincipalName}
                      </Text>
                      {row.accountEnabled === false && (
                        <Text size={100} className={styles.disabled}>
                          {t('licenceActivity.users.accountDisabled')}
                        </Text>
                      )}
                    </span>
                  </td>
                  <td className={table.td}>{row.department || DASH}</td>
                  <td className={table.td}>
                    <BandCell ev={ev} />
                  </td>
                  <td className={`${table.td} ${table.tdNumeric}`}>{formatAverage(ev, t)}</td>
                  <td className={`${table.td} ${table.tdNumeric}`}>
                    {(() => {
                      const freq = ev && (!isUnknown(ev) || ev.activeSamples > 0)
                        ? frequencyPct(ev.activeSamples, ev.observedSamples) : null;
                      return (
                        <>
                          {formatSamples(ev, t)}
                          {freq != null && <span className={styles.muted}> ({Math.round(freq)}%)</span>}
                        </>
                      );
                    })()}
                  </td>
                  <td className={table.td}>
                    {formatDate(ev?.lastActivityUtc)}
                    {ev?.lastActivityUtc && (
                      <Text size={100} block className={styles.muted}>
                        {formatAge(ev.lastActivityUtc, t)}
                      </Text>
                    )}
                  </td>
                </tr>
                {open && (
                  <tr className={styles.detail}>
                    <td className={table.td} colSpan={colSpan}>
                      <AllWorkloadsDetail user={row} />
                    </td>
                  </tr>
                )}
              </Fragment>
            );
          })}
        </tbody>
      </table>
    </div>
  );
}

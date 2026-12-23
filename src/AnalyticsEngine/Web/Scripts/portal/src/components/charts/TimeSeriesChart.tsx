import { useMemo, useRef, useState, type CSSProperties } from 'react';
import { makeStyles, mergeClasses, tokens, Text } from '@fluentui/react-components';
import type { ReportSeries, ReportTimePoint } from '../../types/reports';
import { useT, type TFunction } from '../../i18n';
import { serverPlaceholderText } from '../shared/serverPlaceholder';
import {
  formatCompact,
  formatValue,
  formatWeek,
  formatWeekLong,
  lineSeriesStyle,
  niceTicks,
} from './chartCommon';

// Logical (viewBox) geometry. The SVG scales to the container width, keeping these coordinates.
const W = 960;
const MARGIN = { top: 16, right: 18, bottom: 44, left: 52 };

/** Above this many series the hover readout switches to columns beside the cursor. */
const MANY_SERIES = 12;

const useStyles = makeStyles({
  root: {
    position: 'relative',
    width: '100%',
  },
  svg: {
    width: '100%',
    height: 'auto',
    display: 'block',
    overflow: 'visible',
  },
  axisText: {
    fill: tokens.colorNeutralForeground3,
    fontSize: '13px',
  },
  legend: {
    display: 'flex',
    flexWrap: 'wrap',
    gap: '4px 16px',
    marginTop: '8px',
  },
  legendItem: {
    display: 'inline-flex',
    alignItems: 'center',
    gap: '6px',
  },
  legendNote: {
    color: tokens.colorNeutralForeground3,
    flexBasis: '100%',
  },
  swatch: {
    width: '12px',
    height: '12px',
    borderRadius: '2px',
    flexShrink: 0,
  },
  tooltip: {
    position: 'absolute',
    top: '4px',
    pointerEvents: 'none',
    transform: 'translateX(-50%)',
    backgroundColor: tokens.colorNeutralBackground1,
    border: `1px solid ${tokens.colorNeutralStroke2}`,
    borderRadius: tokens.borderRadiusMedium,
    boxShadow: tokens.shadow8,
    padding: '8px 10px',
    minWidth: '120px',
    zIndex: 2,
  },
  tooltipRow: {
    display: 'flex',
    alignItems: 'center',
    justifyContent: 'space-between',
    gap: '12px',
  },
  // Many series: the readout runs in columns beside the cursor, rather than as one column taller
  // than the chart it describes.
  tooltipGrid: {
    display: 'grid',
    columnGap: '18px',
    rowGap: '1px',
  },
  tooltipBeside: {
    transform: 'none',
  },
  tooltipLabel: {
    display: 'inline-flex',
    alignItems: 'center',
    gap: '6px',
  },
  empty: {
    color: tokens.colorNeutralForeground3,
    padding: '24px 0',
    textAlign: 'center',
  },
  values: {
    marginTop: '8px',
    '& summary': { cursor: 'pointer', paddingBlock: '12px' },
  },
  tableWrap: { overflowX: 'auto' },
  table: {
    borderCollapse: 'collapse',
    '& :is(td,th)': {
      padding: '4px 8px',
      textAlign: 'end',
      borderBottom: `1px solid ${tokens.colorNeutralStroke2}`,
    },
    '& th:first-child': { textAlign: 'start' },
  },
});

type TimeSeriesChartProps = {
  series: ReportSeries[];
  /** Unit shown in the tooltip, e.g. "Interactions". */
  valueLabel: string;
  height?: number;
  /** Optional legend caveat shown when null points should be explained in-place. */
  gapNote?: string;
  /** Always offer the weekly workload table and identify each workload, even if just one survived. */
  showWeeklyValues?: boolean;
  /** Labels are tenant-authored or already localised, not server placeholder wording. */
  literalLabels?: boolean;
};

/** True when this point begins a new line segment (it is the first point, or follows a gap). */
function isSegmentStart(points: ReportTimePoint[], i: number): boolean {
  return i === 0 || points[i - 1].value === null;
}

/** True when a point has no drawable neighbour, so it needs a dot to be visible at all. */
function isIsolatedPoint(points: ReportTimePoint[], i: number): boolean {
  const before = i > 0 ? points[i - 1].value : null;
  const after = i < points.length - 1 ? points[i + 1].value : null;
  return before === null && after === null;
}

function pointReadout(t: TFunction, point: ReportTimePoint | undefined): string {
  if (point?.withheld) return t('charts.timeSeries.withheld');
  if (point?.value == null) return t('charts.timeSeries.noData');
  const value = formatValue(point.value);
  return point.incomplete ? t('charts.timeSeries.atLeast', { value }) : value;
}

/**
 * The key beside a series' name: a colour square, or - once the palette has gone round and the line is
 * dashed - a short sample of the line itself, because a square cannot show which of two blue lines is
 * the dashed one.
 */
function SeriesSwatch({ index, className }: { index: number; className: string }) {
  const { color, dash } = lineSeriesStyle(index);
  if (!dash) return <span className={className} style={{ backgroundColor: color }} />;

  // The pattern at half scale, so a whole repeat or two fits in the sample.
  const sample = dash
    .split(' ')
    .map((n) => Number(n) / 2)
    .join(' ');
  return (
    <svg width="18" height="12" viewBox="0 0 18 12" aria-hidden="true" focusable="false" style={{ flexShrink: 0 }}>
      <line x1="1" x2="17" y1="6" y2="6" stroke={color} strokeWidth={2.5} strokeDasharray={sample} />
    </svg>
  );
}

/**
 * A dependency-free multi-series line chart for weekly report data. Renders an SVG that scales to
 * its container, with a "nice" y-axis, thinned week labels, and an interactive hover tooltip that
 * reads out every series' value for the hovered week.
 */
export default function TimeSeriesChart({ series, valueLabel, height = 300, gapNote, showWeeklyValues, literalLabels }: TimeSeriesChartProps) {
  const t = useT();
  const styles = useStyles();
  const rootRef = useRef<HTMLDivElement>(null);
  const [hover, setHover] = useState<{ index: number; xPx: number } | null>(null);

  // The x-axis (weeks) comes from the first series; the server gap-fills every series onto the
  // same weekly spine, so all series share these week starts.
  const weeks = series[0]?.points.map((p) => p.weekStart) ?? [];
  const n = weeks.length;

  const H = height;
  const plotLeft = MARGIN.left;
  const plotRight = W - MARGIN.right;
  const plotTop = MARGIN.top;
  const plotBottom = H - MARGIN.bottom;
  const plotW = plotRight - plotLeft;
  const plotH = plotBottom - plotTop;

  const { max, ticks } = useMemo(() => {
    let dataMax = 0;
    for (const s of series) {
      for (const p of s.points) {
        if (p.value !== null && p.value > dataMax) dataMax = p.value;
      }
    }
    return niceTicks(dataMax);
  }, [series]);

  if (n === 0) {
    return <div className={styles.empty}>{t('charts.empty.noDataForPeriod')}</div>;
  }

  const x = (i: number): number => (n === 1 ? plotLeft + plotW / 2 : plotLeft + (plotW * i) / (n - 1));
  const y = (v: number): number => plotBottom - (plotH * v) / max;

  // Thin the x labels so they don't collide: aim for ~9 labels, always keeping the first and last.
  const labelStep = Math.max(1, Math.ceil(n / 9));
  const showLabel = (i: number): boolean => i === 0 || i === n - 1 || i % labelStep === 0;

  const onMove = (e: React.MouseEvent): void => {
    const rect = rootRef.current?.getBoundingClientRect();
    if (!rect) return;
    const relX = e.clientX - rect.left;
    const logicalX = (relX / rect.width) * W;
    let index = n === 1 ? 0 : Math.round(((logicalX - plotLeft) / plotW) * (n - 1));
    index = Math.max(0, Math.min(n - 1, index));
    // Snap the tooltip to the data point (nicer than following the raw cursor).
    const xPx = (x(index) / W) * rect.width;
    setHover({ index, xPx });
  };

  const clearHover = (): void => setHover(null);

  const hasGaps = series.some((s) => s.points.some((p) => p.value === null));
  const hasLowerBounds = series.some((s) => s.points.some((p) => p.incomplete && p.value !== null));
  const showLegend = series.length > 1 || (hasGaps && !!gapNote) || hasLowerBounds;
  const seriesLabel = (s: ReportSeries) => literalLabels ? s.name : serverPlaceholderText(t, s.name);
  const tooltipLeft = hover ? Math.max(70, Math.min((rootRef.current?.clientWidth ?? W) - 70, hover.xPx)) : 0;

  // With many series the readout is laid out in columns and kept to one side of the cursor, so it
  // never covers the week being read. A handful of series keep the centred single column.
  const manySeries = series.length > MANY_SERIES;
  const chartWidth = rootRef.current?.clientWidth ?? W;
  const tooltipPosition: CSSProperties = !hover
    ? {}
    : !manySeries
      ? { left: tooltipLeft }
      : hover.xPx < chartWidth / 2
        ? { left: hover.xPx + 14 }
        : { right: chartWidth - hover.xPx + 14 };

  return (
    <div className={styles.root} ref={rootRef}>
      <svg
        className={styles.svg}
        viewBox={`0 0 ${W} ${H}`}
        role="img"
        aria-label={t('charts.timeSeries.ariaLabel', { valueLabel })}
      >
        {/* Gridlines + y-axis labels */}
        {ticks.map((t) => (
          <g key={`grid-${t}`}>
            <line
              x1={plotLeft}
              x2={plotRight}
              y1={y(t)}
              y2={y(t)}
              stroke={tokens.colorNeutralStroke2}
              strokeWidth={1}
            />
            <text
              className={styles.axisText}
              x={plotLeft - 8}
              y={y(t)}
              textAnchor="end"
              dominantBaseline="middle"
            >
              {formatCompact(t)}
            </text>
          </g>
        ))}

        {/* x-axis baseline */}
        <line
          x1={plotLeft}
          x2={plotRight}
          y1={plotBottom}
          y2={plotBottom}
          stroke={tokens.colorNeutralStroke1}
          strokeWidth={1}
        />

        {/* x-axis (week) labels */}
        {weeks.map((wk, i) =>
          showLabel(i) ? (
            <text
              key={`xl-${wk}`}
              className={styles.axisText}
              x={x(i)}
              y={plotBottom + 18}
              textAnchor="middle"
            >
              {formatWeek(wk)}
            </text>
          ) : null,
        )}

        {/* Hover guide */}
        {hover && (
          <line
            x1={x(hover.index)}
            x2={x(hover.index)}
            y1={plotTop}
            y2={plotBottom}
            stroke={tokens.colorNeutralStroke1}
            strokeWidth={1}
            strokeDasharray="4 3"
          />
        )}

        {/* Series lines + points. A null value means "no data for this week", so the line is drawn
            as separate segments either side of the gap rather than dipping to zero. */}
        {series.map((s, si) => {
          const { color, dash } = lineSeriesStyle(si);
          const path = s.points
            .map((p, i) => (p.value === null ? '' : `${isSegmentStart(s.points, i) ? 'M' : 'L'} ${x(i)} ${y(p.value)}`))
            .filter((segment) => segment !== '')
            .join(' ');
          return (
            <g key={s.name}>
              <path
                d={path}
                fill="none"
                stroke={color}
                strokeWidth={2.5}
                strokeDasharray={dash}
                strokeLinejoin="round"
                strokeLinecap={dash ? 'butt' : 'round'}
              />
              {s.points.map((p, i) =>
                p.value === null || p.incomplete ? null : hover?.index === i ? (
                  <circle key={`pt-${s.name}-${i}`} cx={x(i)} cy={y(p.value)} r={5} fill={color} stroke={tokens.colorNeutralBackground1} strokeWidth={2} />
                ) : n <= 16 || isIsolatedPoint(s.points, i) ? (
                  <circle key={`pt-${s.name}-${i}`} cx={x(i)} cy={y(p.value)} r={2.5} fill={color} />
                ) : null,
              )}
            </g>
          );
        })}

        {/* Draw last so another series at the same height cannot hide an incomplete week. */}
        {hasLowerBounds && series.map((s, si) => s.points.map((p, i) => p.incomplete && p.value !== null ? (
          <rect key={`bound-${s.name}-${i}`} x={-3.5} y={-3.5} width={7} height={7}
            transform={`translate(${x(i)} ${y(p.value)}) rotate(45)`}
            fill={tokens.colorNeutralBackground1} stroke={lineSeriesStyle(si).color} strokeWidth={hover?.index === i ? 3 : 2} />
        ) : null))}

        {/* Transparent overlay to capture hover across the whole plot */}
        <rect
          x={plotLeft}
          y={plotTop}
          width={plotW}
          height={plotH}
          fill="transparent"
          onMouseMove={onMove}
          onMouseLeave={clearHover}
        />
      </svg>

      {hover && (
        <div role="tooltip" className={mergeClasses(styles.tooltip, manySeries && styles.tooltipBeside)} style={tooltipPosition}>
          <Text size={200} weight="semibold" block style={{ marginBottom: 4 }}>
            {formatWeekLong(weeks[hover.index])}
          </Text>
          <div
            className={manySeries ? styles.tooltipGrid : undefined}
            style={manySeries ? { gridTemplateColumns: `repeat(${series.length > 30 ? 3 : 2}, max-content)` } : undefined}
          >
            {series.map((s, si) => (
              <div key={s.name} className={styles.tooltipRow}>
                <span className={styles.tooltipLabel}>
                  <SeriesSwatch index={si} className={styles.swatch} />
                  <Text size={200}>{series.length > 1 ? seriesLabel(s) : valueLabel}</Text>
                </span>
                <Text size={200} weight="semibold">
                  {pointReadout(t, s.points[hover.index])}
                </Text>
              </div>
            ))}
          </div>
        </div>
      )}

      {showLegend && (
        <div className={styles.legend}>
          {series.map((s, si) => (
            <span key={s.name} className={styles.legendItem}>
              <SeriesSwatch index={si} className={styles.swatch} />
              <Text size={200}>{seriesLabel(s)}</Text>
            </span>
          ))}
          {hasGaps && gapNote && (
            <Text size={200} className={styles.legendNote}>
              {gapNote}
            </Text>
          )}
          {hasLowerBounds && <Text size={200} className={styles.legendNote}>{t('charts.timeSeries.lowerBoundNote')}</Text>}
        </div>
      )}
      {(hasLowerBounds || showWeeklyValues) && (
        <details className={styles.values}>
          <summary>{t('charts.timeSeries.weeklyValues')}</summary>
          <div className={styles.tableWrap}>
            <table className={styles.table} aria-label={t('charts.timeSeries.ariaLabel', { valueLabel })}>
              <thead><tr>
                <th scope="col">{t('charts.timeSeries.week')}</th>
                {series.map(s => <th key={s.name} scope="col">{showWeeklyValues || series.length > 1 ? seriesLabel(s) : valueLabel}</th>)}
              </tr></thead>
              <tbody>
                {weeks.map((wk, i) => <tr key={wk}>
                  <th scope="row">{formatWeekLong(wk)}</th>
                  {series.map(s => <td key={s.name}>{pointReadout(t, s.points[i])}</td>)}
                </tr>)}
              </tbody>
            </table>
          </div>
        </details>
      )}
    </div>
  );
}

import { describe, expect, it, vi } from 'vitest';
import { fireEvent, within } from '@testing-library/react';
import { renderWithProvider } from '../../test/renderWithProvider';
import TimeSeriesChart from './TimeSeriesChart';
import { CHART_PALETTE, lineSeriesStyle } from './chartCommon';
import type { ReportSeries } from '../../types/reports';
import { loadCatalog } from '../../i18n';

it('still translates server placeholders unless literal labels are requested', async () => {
  await loadCatalog('es');
  const { getByText } = renderWithProvider(
    <TimeSeriesChart valueLabel="Synthetic unit" series={[
      { name: '(unknown)', points: [{ weekStart: '2026-01-05', value: 12 }] },
      { name: '(none)', points: [{ weekStart: '2026-01-05', value: 15 }] },
    ]} />,
    { language: 'es' },
  );
  expect(getByText('(desconocido)')).toBeInTheDocument();
  expect(getByText('(ninguno)')).toBeInTheDocument();
}, 30000);

describe('TimeSeriesChart many series', () => {
  const weeks = ['2026-09-07', '2026-09-14', '2026-09-21'];
  const series: ReportSeries[] = Array.from({ length: 20 }, (_, i) => ({
    name: `Series ${i + 1}`,
    points: weeks.map((weekStart, w) => ({ weekStart, value: i + w })),
  }));

  it('keeps the first eight colours, then tells later lines apart by colour and stroke pattern', () => {
    const { container } = renderWithProvider(<TimeSeriesChart series={series} valueLabel="Activity" />);
    const paths = [...container.querySelectorAll('svg[role="img"] path')];

    expect(paths).toHaveLength(20);
    expect(paths.slice(0, 8).map((p) => p.getAttribute('stroke'))).toEqual([...CHART_PALETTE]);
    expect(new Set(paths.slice(0, 16).map((p) => p.getAttribute('stroke'))).size).toBe(16);
    expect(paths[15].getAttribute('stroke-dasharray')).toBeNull();
    // The seventeenth line reuses the first colour, dashed.
    expect(paths[16].getAttribute('stroke')).toBe(paths[0].getAttribute('stroke'));
    expect(paths[16].getAttribute('stroke-dasharray')).toBeTruthy();
    // ...and its legend key shows the dash, which a colour square could not.
    expect(container.querySelectorAll('svg[aria-hidden="true"] line')).toHaveLength(4);
  });

  it('gives every one of 58 lines a different colour and pattern', () => {
    const styles = Array.from({ length: 58 }, (_, i) => {
      const { color, dash } = lineSeriesStyle(i);
      return `${color}|${dash ?? 'solid'}`;
    });
    expect(new Set(styles).size).toBe(58);
  });
});

describe('TimeSeriesChart gaps', () => {
  it('keeps the unit column on an ordinary single-series lower-bound chart', () => {
    const { getByRole, getByText } = renderWithProvider(<TimeSeriesChart valueLabel="People"
      series={[{ name: 'Contoso', points: [{ weekStart: '2026-03-02', value: 5, incomplete: true }] }]} />);
    fireEvent.click(getByText('Weekly values'));
    expect(within(getByRole('table')).getByRole('columnheader', { name: 'People' })).toBeVisible();
  });

  it.each([
    { language: 'en' as const, first: 'at least 12,345.25', second: 'at least 0', negative: '-2.5', missing: 'No data', values: 'Weekly values' },
    { language: 'es' as const, first: 'al menos 12.345,25', second: 'al menos 0', negative: '-2,5', missing: 'Sin datos', values: 'Valores semanales' },
  ])('identifies each lower bound in the $language tooltip and weekly table', async ({ language, first, second, negative, missing, values }) => {
    await loadCatalog(language);
    const weeks = ['2026-03-02', '2026-03-09', '2026-03-16', '2026-03-23'];
    const series: ReportSeries[] = [
      { name: 'Teams', points: weeks.map((weekStart, i) => ({
        weekStart, value: [12345.25, -2.5, 0, null][i], incomplete: i !== 1,
      })) },
      { name: 'Outlook', points: weeks.map((weekStart) => ({ weekStart, value: 0 })) },
    ];
    const { getByRole, getByText } = renderWithProvider(<TimeSeriesChart series={series} valueLabel="Users" />, { language });
    const chart = getByRole('img');
    vi.spyOn(chart.parentElement!, 'getBoundingClientRect').mockReturnValue(new DOMRect(0, 0, 960, 300));
    const plot = chart.querySelector('rect[fill="transparent"]')!;
    for (const [i, expected] of [first, negative, second, missing].entries()) {
      fireEvent.mouseMove(plot, { clientX: 52 + (890 * i) / 3 });
      const tooltip = getByRole('tooltip');
      expect(within(tooltip).getByText(expected)).toBeVisible();
      expect(within(tooltip).getByText('0')).toBeVisible();
    }
    fireEvent.mouseLeave(plot);
    fireEvent.click(getByText(values));
    const rows = within(getByRole('table')).getAllByRole('row').slice(1);
    expect(rows.map(row => within(row).getAllByRole('cell').map(cell => cell.textContent)))
      .toEqual([first, negative, second, missing].map(label => [label, '0']));
  });

  it('draws null points as gaps and explains them in the legend', () => {
    const series: ReportSeries[] = [
      {
        name: 'Active licensed users',
        points: [
          { weekStart: '2026-09-07T00:00:00Z', value: 5 },
          { weekStart: '2026-09-14T00:00:00Z', value: null },
          { weekStart: '2026-09-21T00:00:00Z', value: 7 },
        ],
      },
    ];

    const { container, getByText } = renderWithProvider(
      <TimeSeriesChart series={series} valueLabel="Users" gapNote="Gap means coverage could not be verified." />,
    );

    expect(getByText('Gap means coverage could not be verified.')).toBeInTheDocument();

    const path = container.querySelector('path');
    expect(path?.getAttribute('d')).toContain('M ');
    expect((path?.getAttribute('d')?.match(/M /g) ?? [])).toHaveLength(2);
  });

  it.each([
    { language: 'en' as const, withheld: 'Withheld' },
    { language: 'es' as const, withheld: 'Oculto' },
  ])('says a withheld week is withheld rather than without data ($language)', async ({ language, withheld }) => {
    await loadCatalog(language);
    const { getByRole } = renderWithProvider(<TimeSeriesChart valueLabel="Users" series={[{ name: 'Teams', points: [
      { weekStart: '2026-03-02', value: 8 },
      { weekStart: '2026-03-09', value: null, withheld: true },
    ] }]} />, { language });
    const chart = getByRole('img');
    vi.spyOn(chart.parentElement!, 'getBoundingClientRect').mockReturnValue(new DOMRect(0, 0, 960, 300));
    const plot = chart.querySelector('rect[fill="transparent"]')!;
    fireEvent.mouseMove(plot, { clientX: 52 });
    expect(within(getByRole('tooltip')).getByText('8')).toBeVisible();
    fireEvent.mouseMove(plot, { clientX: 942 });
    expect(within(getByRole('tooltip')).getByText(withheld)).toBeVisible();
  });
});

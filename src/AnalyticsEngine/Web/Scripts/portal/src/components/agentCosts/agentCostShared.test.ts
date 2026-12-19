import { describe, expect, it } from 'vitest';

import {
  capacityConsumptionTypeLabel,
  capacityStatusLabel,
  DASH,
  detailRowsToCsv,
  formatCount,
  formatCredits,
  formatMoney,
  windowOfDays,
} from './agentCostShared';
import { loadCatalog, translateStatic } from '../../i18n';
import type { AgentCostDetailRow } from '../../types/agentCosts';

describe('formatCredits', () => {
  it('keeps small fractional credits visible instead of rounding them to zero', () => {
    // A single billing slice can be a small fraction of one credit. Rounding to whole numbers would
    // display real spend as "0", which reads as "this agent cost nothing".
    expect(formatCredits(0.000125)).not.toBe('0');
    expect(formatCredits(0.5)).toBe('0.5');
  });

  it('drops the noise from large totals', () => {
    expect(formatCredits(12345.6789)).toBe((12346).toLocaleString());
  });

  it('shows a measured zero as zero, and an absent value as a dash', () => {
    // These are different facts and must not render the same.
    expect(formatCredits(0)).toBe('0');
    expect(formatCredits(null)).toBe(DASH);
    expect(formatCredits(undefined)).toBe(DASH);
  });
});

describe('formatMoney', () => {
  it('always shows the currency, so two amounts are never silently added', () => {
    expect(formatMoney(12.5, 'GBP')).toContain('GBP');
    expect(formatMoney(12.5, 'USD')).toContain('USD');
  });

  it('renders an absent amount as a dash rather than zero', () => {
    expect(formatMoney(null, 'GBP')).toBe(DASH);
  });
});

describe('formatCount', () => {
  it('distinguishes a measured zero from an unknown', () => {
    expect(formatCount(0)).toBe('0');
    expect(formatCount(null)).toBe(DASH);
  });
});

describe('capacityStatusLabel', () => {
  it('translates known Copilot Credit capacity codes and falls back to unknown raw codes', async () => {
    await loadCatalog('es');
    const es = (key: Parameters<typeof translateStatic>[1], values?: Parameters<typeof translateStatic>[2]) =>
      translateStatic('es', key, values);

    expect(capacityStatusLabel('MonthToDate', es)).toBe('Mes hasta la fecha');
    expect(capacityStatusLabel('WithinCapacity', es)).toBe('Dentro de la capacidad');
    expect(capacityStatusLabel('Overage', es)).toBe('Exceso');
    expect(capacityStatusLabel('CoveredOverage', es)).toBe('Exceso cubierto');
    expect(capacityStatusLabel('NewStatus', es)).toBe('NewStatus');
  });

  it('reads the capacity codes as words for English readers too', () => {
    const en = (key: Parameters<typeof translateStatic>[1], values?: Parameters<typeof translateStatic>[2]) =>
      translateStatic('en', key, values);

    expect(capacityStatusLabel('WithinCapacity', en)).toBe('Within capacity');
    expect(capacityStatusLabel('Overage', en)).toBe('Overage');
    expect(capacityStatusLabel('CoveredOverage', en)).toBe('Covered overage');
    expect(capacityConsumptionTypeLabel('MonthToDate', en)).toBe('Month to date');
    expect(capacityConsumptionTypeLabel('BillingPeriodToDate', en)).toBe('BillingPeriodToDate');
    expect(capacityConsumptionTypeLabel(null, en)).toBe('');
  });
});

describe('windowOfDays', () => {
  it('returns an inclusive window ending today', () => {
    const now = new Date(Date.UTC(2026, 8, 9)); // 9 Sep 2026
    expect(windowOfDays(7, now)).toEqual({ from: '2026-09-03', to: '2026-09-09' });
  });

  it('handles a single-day window', () => {
    const now = new Date(Date.UTC(2026, 8, 9));
    expect(windowOfDays(1, now)).toEqual({ from: '2026-09-09', to: '2026-09-09' });
  });

  it('is computed in UTC, so the window does not shift with the browser time zone', () => {
    // A local-time implementation would return the previous day for anyone west of UTC late in the day.
    const lateUtc = new Date(Date.UTC(2026, 8, 9, 23, 30));
    expect(windowOfDays(1, lateUtc).to).toBe('2026-09-09');
  });
});

describe('detailRowsToCsv', () => {
  const row = (over: Partial<AgentCostDetailRow> = {}): AgentCostDetailRow => ({
    usageDate: '2026-09-03T00:00:00Z',
    environmentId: 'env-1',
    environmentName: 'Contoso Production',
    agentId: 'agent-1',
    agentName: 'Contoso Helpdesk',
    harness: 'StandardOrCopilotChat',
    featureName: 'Generative answer',
    billedCredits: 12.5,
    nonBilledCredits: 1,
    distinctUsers: 4,
    ...over,
  });

  it('writes a header and one line per row', () => {
    const csv = detailRowsToCsv([row(), row({ agentId: 'agent-2' })]);
    const lines = csv.split('\r\n');
    expect(lines).toHaveLength(3);
    expect(lines[0]).toContain('Billed credits');
  });

  it('quotes a value containing a comma so the columns do not shift', () => {
    // Agent names are free text from a customer tenant and routinely contain commas.
    const csv = detailRowsToCsv([row({ agentName: 'Helpdesk, EMEA' })]);
    expect(csv).toContain('"Helpdesk, EMEA"');
  });

  it('escapes embedded quotes by doubling them', () => {
    const csv = detailRowsToCsv([row({ agentName: 'The "Big" Bot' })]);
    expect(csv).toContain('"The ""Big"" Bot"');
  });

  it('preserves non-Latin agent names', () => {
    const csv = detailRowsToCsv([row({ agentName: 'Καλημέρα κόσμε' })]);
    expect(csv).toContain('Καλημέρα κόσμε');
  });

  it('writes an absent dimension as an empty cell, not the word null', () => {
    const csv = detailRowsToCsv([row({ featureName: null, distinctUsers: null })]);
    expect(csv).not.toContain('null');
  });

  it('exports the date as a plain day so a spreadsheet does not reinterpret it', () => {
    const csv = detailRowsToCsv([row()]);
    expect(csv).toContain('2026-09-03');
    expect(csv).not.toContain('2026-09-03T00:00:00Z');
  });

  it('exports harness labels in the CSV header language, not the current portal language', () => {
    const csv = detailRowsToCsv([row({ harness: 'NotAssessed' })], 'es-ES');

    expect(csv).toContain('No feature reported');
    expect(csv).not.toContain('Sin característica notificada');
  });

  it.each([
    [undefined, ',', '12.5', "'-0.125", '"\'=2+2;Καλημέρα, ""Contoso"""'],
    ['en-GB', ',', '12.5', '-0.125', '"\'=2+2;Καλημέρα, ""Contoso"""'],
    ['es-ES', ';', '12,5', '-0,125', '"\'=2+2;Καλημέρα, ""Contoso"""'],
  ])('preserves the standard CSV and writes signed Excel numbers without changing tenant text (%s)', (locale, separator, billed, nonBilled, agent) => {
    const csv = detailRowsToCsv([row({
      agentName: '=2+2;Καλημέρα, "Contoso"',
      harness: 'NotAssessed',
      featureName: '+Contoso',
      nonBilledCredits: -0.125,
    })], locale);
    expect(csv).toBe([
      ['Usage date', 'Agent', 'Agent ID', 'Environment', 'Environment ID', 'Harness', 'Billing feature',
        'Billed credits', 'Non-billed credits', 'Distinct users'].join(separator),
      ['2026-09-03', agent, 'agent-1', 'Contoso Production', 'env-1', 'No feature reported',
        "'+Contoso", billed, nonBilled, '4'].join(separator),
    ].join('\r\n'));
  });
});

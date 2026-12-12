import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, within } from '@testing-library/react';

import { renderWithProvider } from '../test/renderWithProvider';
import { loadCatalog } from '../i18n';
import AgentCostsPage from './AgentCostsPage';
import {
  fetchAllDetailRows,
  fetchAvailability,
  fetchAzureBreakdown,
  fetchBreakdown,
  fetchDetail,
  fetchFilterOptions,
  fetchSummary,
  fetchTrend,
} from '../api/agentCostsApi';
import type { AgentCostAvailability, AgentCostBreakdownRow, AgentCostSummary } from '../types/agentCosts';

vi.mock('../api/agentCostsApi', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../api/agentCostsApi')>()),
  fetchAvailability: vi.fn(),
  fetchFilterOptions: vi.fn(),
  fetchSummary: vi.fn(),
  fetchTrend: vi.fn(),
  fetchBreakdown: vi.fn(),
  fetchDetail: vi.fn(),
  fetchAzureBreakdown: vi.fn(),
  fetchAllDetailRows: vi.fn(),
}));

const availability: AgentCostAvailability = {
  copilotStudioCreditsEnabled: true,
  azureCostsEnabled: false,
  hasCopilotStudioCreditData: true,
  copilotStudioConnectionRequired: false,
  hasAzureCostData: false,
  copilotStudioCreditsHasRunCleanly: true,
  azureCostsHaveRunCleanly: true,
  copilotStudioCreditsLastImportUtc: null,
  azureCostsLastImportUtc: null,
  copilotStudioCreditsLastError: null,
  azureCostsLastError: null,
  capacityLastError: null,
  azureDimensionsWithData: [],
  creditDimensionsWithData: [],
  earliestUsageDate: null,
  latestUsageDate: null,
  messages: [],
};

const summary: AgentCostSummary = {
  billedCredits: 1234,
  nonBilledCredits: 0,
  distinctAgents: 3,
  distinctEnvironments: 1,
  daysWithUsage: 10,
  peakDistinctUsersOnASlice: 5,
  unclassifiedHarnessCredits: 0,
  minPeoplePerSlice: null,
  smallSlicesWithheld: false,
  withheld: false,
  capacity: null,
  azureCost: [],
};

beforeEach(() => {
  vi.clearAllMocks();
  vi.mocked(fetchAvailability).mockResolvedValue(availability);
  vi.mocked(fetchFilterOptions).mockResolvedValue({ agents: [], environments: [], harnesses: [], features: [] });
  vi.mocked(fetchSummary).mockResolvedValue(summary);
  vi.mocked(fetchTrend).mockResolvedValue([]);
  vi.mocked(fetchBreakdown).mockResolvedValue([]);
  vi.mocked(fetchDetail).mockResolvedValue({ rows: [], totalRows: 0, page: 1, pageSize: 50, minPeoplePerSlice: null, smallSlicesWithheld: false });
  vi.mocked(fetchAzureBreakdown).mockResolvedValue([]);
  vi.mocked(fetchAllDetailRows).mockResolvedValue({ rows: [], truncated: false, totalRows: 0 });
});

describe('AgentCostsPage - See PII', () => {
  it('reports prepaid consumption and Azure spend separately without See PII', async () => {
    vi.mocked(fetchSummary).mockResolvedValue({
      ...summary,
      capacity: {
        snapshotUtc: '2026-01-10T00:00:00Z',
        consumptionAsOf: '2026-01-09T00:00:00Z',
        entitled: 25000,
        consumed: 1500,
        consumptionType: 'MonthToDate',
        allocated: 5000,
        available: 23500,
        payAsYouGoConsumed: 200,
        status: 'WithinCapacity',
      },
      azureCost: [{ currency: 'USD', cost: 2, quantity: 200, includesEstimates: true }],
    });
    renderWithProvider(<AgentCostsPage />, { access: { administration: true, seePii: false } });

    const prepaid = (await screen.findByText('Prepaid Copilot Credits used')).parentElement!;
    expect(within(prepaid).getByText('1,500')).toBeInTheDocument();
    expect(within(prepaid).getByText('1,500 of 25,000 used (Month to date)')).toBeInTheDocument();
    const spend = screen.getByText('Spend in the selected period').parentElement!.parentElement!;
    const azure = within(spend).getByText('Azure spend').parentElement!;
    expect(within(azure).getByText('2.00 USD')).toBeInTheDocument();
    expect(within(azure).getByText('200 metered units billed')).toBeInTheDocument();
    const payAsYouGo = screen.getByText('Pay-as-you-go credits').parentElement!;
    expect(within(payAsYouGo).getByText('200')).toBeInTheDocument();
    expect(screen.getByText('Chargeable usage, paid from prepaid credits or pay-as-you-go; not an Azure charge total')).toBeInTheDocument();
  });

  it('shows confirmed zero prepaid consumption without inventing absent pay-as-you-go usage', async () => {
    vi.mocked(fetchSummary).mockResolvedValue({
      ...summary,
      capacity: {
        snapshotUtc: '2026-01-10T00:00:00Z',
        consumptionAsOf: null,
        entitled: 25000,
        consumed: 0,
        consumptionType: 'MonthToDate',
        allocated: null,
        available: 25000,
        payAsYouGoConsumed: null,
        status: null,
      },
    });
    renderWithProvider(<AgentCostsPage />, { access: { administration: true, seePii: false } });

    const prepaid = (await screen.findByText('Prepaid Copilot Credits used')).parentElement!;
    expect(within(prepaid).getByText('0')).toBeInTheDocument();
    expect(screen.queryByText('Pay-as-you-go credits')).not.toBeInTheDocument();
    const spend = screen.getByText('Spend in the selected period').parentElement!.parentElement!;
    expect(within(spend).queryByText('Azure spend')).not.toBeInTheDocument();
  });

  it('does not show missing prepaid consumption as zero', async () => {
    vi.mocked(fetchSummary).mockResolvedValue({
      ...summary,
      capacity: {
        snapshotUtc: '2026-01-10T00:00:00Z',
        consumptionAsOf: null,
        entitled: 25000,
        consumed: null,
        consumptionType: null,
        allocated: null,
        available: null,
        payAsYouGoConsumed: null,
        status: null,
      },
    });
    renderWithProvider(<AgentCostsPage />, { access: { administration: true, seePii: false } });

    const prepaid = (await screen.findByText('Prepaid Copilot Credits used')).parentElement!;
    expect(within(prepaid).queryByText('0')).not.toBeInTheDocument();
    expect(within(prepaid).getByText(/of 25,000 used/)).toHaveTextContent('— of 25,000 used');
  });

  it('shows a reader without See PII every total', async () => {
    renderWithProvider(<AgentCostsPage />, { access: { administration: true, seePii: false } });

    expect(await screen.findByText('Spend in the selected period')).toBeInTheDocument();
    expect(screen.getByText('Copilot Credits billed')).toBeInTheDocument();
  });

  // Microsoft deprecated the per-person Copilot Studio routes (#914) and its usage reports have no people, so there is no
  // per-person panel - and no people column or "busiest slice" figure that could only ever be blank - for anyone.
  it('shows no per-person panel or people figures, even to a reader with See PII', async () => {
    renderWithProvider(<AgentCostsPage />, { access: { administration: false, seePii: true } });

    expect(await screen.findByText('Spend in the selected period')).toBeInTheDocument();
    expect(screen.queryByText('Who is spending the credits')).not.toBeInTheDocument();
    expect(screen.queryByText('Busiest slice')).not.toBeInTheDocument();
    expect(screen.queryByText('People')).not.toBeInTheDocument();
  });
});
// #851 (R2-10): the figure counts every day with reported credit use, billed or not, so it is not called "Days active".
describe('AgentCostsPage - days with usage', () => {
  const agent: AgentCostBreakdownRow = {
    key: '00000000-0000-0000-0000-000000000002',
    label: 'Contoso helpdesk agent',
    billedCredits: 0,
    nonBilledCredits: 40,
    activeDays: 2,
    peakDistinctUsers: 6,
    folded: 0,
    withheld: false,
  };

  it('names the days column for what it counts, and explains that unbilled days count', async () => {
    vi.mocked(fetchBreakdown).mockResolvedValue([agent]);
    renderWithProvider(<AgentCostsPage />, { access: { administration: false, seePii: true } });

    await screen.findByText('Contoso helpdesk agent', { selector: 'td a' });
    expect(screen.getAllByText('Days with usage', { selector: 'th' })).toHaveLength(1);
    expect(screen.queryByText('Days active')).not.toBeInTheDocument();

    fireEvent.click(screen.getAllByRole('button', { name: 'How "Days with usage" is calculated' })[0]);
    expect(await screen.findByText(
      'The number of days on which Microsoft reported any Copilot Studio credit use, including days on which none of it was billed.',
    )).toBeInTheDocument();
  });

  it('says the same in Spanish', async () => {
    await loadCatalog('es');
    vi.mocked(fetchBreakdown).mockResolvedValue([agent]);
    renderWithProvider(<AgentCostsPage />, { access: { administration: false, seePii: true }, language: 'es' });

    await screen.findByText('Contoso helpdesk agent', { selector: 'td a' });
    expect(screen.getAllByText('Días con uso', { selector: 'th' })).toHaveLength(1);
    expect(screen.queryByText('Días activos')).not.toBeInTheDocument();
  });

  // Milestone 28: an agent row opens that agent's profile by its ledger key, on the profile window nearest the
  // page's 30 days. Other dimensions (environment, harness, feature) have no profile and stay plain text.
  it('links an agent row to the agent profile, and no other dimension', async () => {
    const environment: AgentCostBreakdownRow = { ...agent, key: 'contoso-env-001', label: 'Contoso default environment' };
    vi.mocked(fetchBreakdown).mockImplementation(async (_filters, dimension) => [dimension === 'agent' ? agent : environment]);
    renderWithProvider(<AgentCostsPage />, { access: { administration: false, seePii: false } });

    const link = await screen.findByRole('link', { name: 'Contoso helpdesk agent' });
    expect(link).toHaveAttribute('href', '#/insights/agent-profile?agentKey=00000000-0000-0000-0000-000000000002&days=28');

    fireEvent.click(screen.getByRole('tab', { name: 'Environment' }));
    expect(await screen.findByText('Contoso default environment', { selector: 'td' })).toBeInTheDocument();
    expect(screen.queryByRole('link', { name: 'Contoso default environment' })).not.toBeInTheDocument();
  });
});

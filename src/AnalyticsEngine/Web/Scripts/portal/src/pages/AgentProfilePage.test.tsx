import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';

import { renderWithProvider } from '../test/renderWithProvider';
import { loadCatalog } from '../i18n';
import AgentProfilePage, { AgentProfileView } from './AgentProfilePage';
import {
  AgentProfileApiError,
  fetchAgentProfileCosts,
  fetchAgentProfilePeople,
  fetchAgentProfileSummary,
} from '../api/agentProfileApi';
import { PortalPermissionError } from '../api/http';
import type { AgentProfileCosts, AgentProfilePeople, AgentProfileSummary } from '../types/agentProfile';

vi.mock('../api/agentProfileApi', async (importOriginal) => ({
  ...(await importOriginal<typeof import('../api/agentProfileApi')>()),
  fetchAgentProfileSummary: vi.fn(),
  fetchAgentProfilePeople: vi.fn(),
  fetchAgentProfileCosts: vi.fn(),
}));

const AGENT_KEY = 'T_00000000-0000-0000-0000-000000000000.contoso-helper';
const FROM = '2026-11-07T00:00:00';
const TO = '2026-12-04T00:00:00';

function summary(overrides: Partial<AgentProfileSummary> = {}): AgentProfileSummary {
  return {
    agent: {
      agentKey: AGENT_KEY,
      name: 'Contoso Helper',
      otherNames: ['Contoso Helper (preview)'],
      originKey: 'customerBuilt',
      kindKey: 'declarative',
    },
    from: FROM,
    to: TO,
    scoped: false,
    minPeople: null,
    withheld: false,
    turns: 4321,
    users: 17,
    activeDays: 3,
    firstActiveDate: '2026-11-20T00:00:00',
    lastActiveDate: '2026-12-03T00:00:00',
    trend: [
      { date: '2026-11-20T00:00:00', turns: 2000, users: 9, withheld: false },
      { date: '2026-11-27T00:00:00', turns: 1500, users: 8, withheld: false },
      { date: '2026-12-03T00:00:00', turns: 821, users: 6, withheld: false },
    ],
    departments: [
      { name: 'Contoso Finance', users: 9, turns: 2500 },
      { name: null, users: 8, turns: 1821 },
    ],
    moreDepartments: false,
    ...overrides,
  };
}

const people: AgentProfilePeople = {
  agentKey: AGENT_KEY,
  from: FROM,
  to: TO,
  scoped: false,
  people: [
    { userPrincipalName: 'person.one@contoso.com', department: 'Contoso Finance', jobTitle: 'Analyst', turns: 900, activeDays: 3, lastActiveDate: '2026-12-03T00:00:00' },
    { userPrincipalName: 'person.two@contoso.com', department: null, jobTitle: null, turns: 700, activeDays: 2, lastActiveDate: '2026-11-27T00:00:00' },
  ],
  morePeople: true,
};

function costs(overrides: Partial<AgentProfileCosts['studioCredits']> = {}, minPeople: number | null = null): AgentProfileCosts {
  return {
    agentKey: AGENT_KEY,
    from: FROM,
    to: TO,
    minPeople,
    studioCredits: {
      state: 'matched',
      billedCredits: 1500.25,
      withheld: false,
      someLinesWithheld: false,
      days: [
        { date: '2026-11-20T00:00:00', billedCredits: 1000 },
        { date: '2026-11-27T00:00:00', billedCredits: 500.25 },
      ],
      environments: [
        { environmentId: '00000000-0000-0000-0000-000000000001', environmentName: 'Contoso (default)', billedCredits: 1200 },
        { environmentId: '00000000-0000-0000-0000-000000000002', environmentName: null, billedCredits: 300.25 },
      ],
      ...overrides,
    },
    azureSpend: { state: 'notAttributable' },
  };
}

const notFound = () =>
  new AgentProfileApiError(404, 'No Copilot interaction record has named an agent with this id.', 'agentNotFound');

beforeEach(() => {
  vi.clearAllMocks();
  vi.mocked(fetchAgentProfileSummary).mockResolvedValue(summary());
  vi.mocked(fetchAgentProfilePeople).mockResolvedValue(people);
  vi.mocked(fetchAgentProfileCosts).mockResolvedValue(costs());
});

describe('AgentProfilePage', () => {
  it('shows a See PII reader the usage, departments, top people and billed credits of one agent', async () => {
    renderWithProvider(<AgentProfileView agentKey={AGENT_KEY} />);

    expect(await screen.findByText('Contoso Helper')).toBeInTheDocument();
    expect(screen.getByText('Customer-built')).toBeInTheDocument();
    expect(screen.getByText('Declarative agent')).toBeInTheDocument();
    expect(screen.getByText(AGENT_KEY)).toBeInTheDocument();
    expect(screen.getByText('Contoso Helper (preview)')).toBeInTheDocument();

    expect(await screen.findByText('4,321')).toBeInTheDocument();
    expect(screen.getByText('17')).toBeInTheDocument();
    // Every date of the 28-day period keeps its place in the trend, used or not.
    const trend = screen.getByRole('list', { name: 'Counted turns per day' });
    expect(within(trend).getAllByRole('listitem')).toHaveLength(28);
    expect(within(trend).getByRole('listitem', { name: /counted turns: 2,000; people: 9$/ })).toBeInTheDocument();
    expect(screen.getByText(/The busiest day had 2,000 counted turns\.$/)).toBeInTheDocument();

    // The departments card comes before the people card.
    const departmentsTable = screen.getAllByText('Contoso Finance', { selector: 'td' })[0].closest('table') as HTMLTableElement;
    expect(within(departmentsTable).getByText('(No department)')).toBeInTheDocument();
    expect(within(departmentsTable).getByRole('columnheader', { name: 'Counted turns' })).toBeInTheDocument();
    expect(within(departmentsTable).getByText('2,500')).toBeInTheDocument();
    expect(screen.queryByText(/Departments of fewer than/)).not.toBeInTheDocument();
    expect(screen.queryByText(/Counted turns per department are shown only/)).not.toBeInTheDocument();

    expect(await screen.findByText('person.one@contoso.com')).toBeInTheDocument();
    expect(screen.getByText('Only the 2 people with the most counted turns are listed.')).toBeInTheDocument();
    const peopleTable = screen.getByText('person.one@contoso.com').closest('table') as HTMLTableElement;
    // Nothing Microsoft bills for an agent is per person, so no column of the people list is a cost.
    expect(within(peopleTable).queryByText(/credit|cost/i)).not.toBeInTheDocument();

    expect(await screen.findByText('Contoso (default)')).toBeInTheDocument();
    expect(screen.getByText('Name not recorded')).toBeInTheDocument();
    expect(screen.getByText(/Not attributed to this agent\..*Agent costs page/)).toBeInTheDocument();
    expect(screen.getByText(/Costs are never divided between the people who used the agent/)).toBeInTheDocument();

    expect(fetchAgentProfileSummary).toHaveBeenCalledWith(AGENT_KEY, 28, expect.anything());
    expect(fetchAgentProfilePeople).toHaveBeenCalledWith(AGENT_KEY, 28, expect.anything());
    expect(fetchAgentProfileCosts).toHaveBeenCalledWith(AGENT_KEY, 28, expect.anything());
  });

  it('never asks for the people list without See PII, and says why it is hidden', async () => {
    vi.mocked(fetchAgentProfileSummary).mockResolvedValue(
      summary({
        minPeople: 5,
        moreDepartments: true,
        departments: [{ name: 'Contoso Finance', users: 9, turns: null }],
        trend: [
          { date: '2026-11-20T00:00:00', turns: 2000, users: null, withheld: false },
          { date: '2026-11-27T00:00:00', turns: null, users: null, withheld: true },
        ],
      }),
    );
    renderWithProvider(<AgentProfileView agentKey={AGENT_KEY} />, { access: { administration: false, seePii: false } });

    expect(await screen.findByText('4,321')).toBeInTheDocument();
    expect(fetchAgentProfilePeople).not.toHaveBeenCalled();
    expect(screen.getByText('Individual details are hidden')).toBeInTheDocument();
    expect(screen.queryByText('Top people')).not.toBeInTheDocument();

    expect(screen.getByRole('listitem', { name: /withheld$/ })).toBeInTheDocument();
    expect(screen.getByText(/Grey days are withheld: fewer than 5 people/)).toBeInTheDocument();
    expect(screen.getByText(/Departments of fewer than 5 people are left out/)).toBeInTheDocument();
    expect(screen.getByText('Only the 1 departments with the most people are listed.')).toBeInTheDocument();

    // Department rows carry people only for this reader, so the table has no turns column and says why.
    const departmentsTable = screen.getByText('Contoso Finance', { selector: 'td' }).closest('table') as HTMLTableElement;
    expect(within(departmentsTable).getAllByRole('columnheader').map((th) => th.textContent)).toEqual(['Department', 'People']);
    expect(screen.getByText(/^Counted turns per department are shown only to people with the See PII permission/)).toBeInTheDocument();
  });

  it('calls the busiest day the busiest day shown when a date is withheld, since a withheld date can be busier', async () => {
    vi.mocked(fetchAgentProfileSummary).mockResolvedValue(
      summary({
        minPeople: 5,
        trend: [
          { date: '2026-11-20T00:00:00', turns: 2000, users: null, withheld: false },
          { date: '2026-11-27T00:00:00', turns: null, users: null, withheld: true },
        ],
      }),
    );
    renderWithProvider(<AgentProfileView agentKey={AGENT_KEY} />, { access: { administration: false, seePii: false } });

    expect(await screen.findByText(/The busiest day shown had 2,000 counted turns\.$/)).toBeInTheDocument();
    expect(screen.queryByText(/The busiest day had/)).not.toBeInTheDocument();
  });

  it('greys every day of a week withheld whole, and withholds a first or last date in it', async () => {
    const week = ['09', '10', '11', '12', '13', '14', '15'].map((day) => ({
      date: `2026-11-${day}T00:00:00`,
      turns: null,
      users: null,
      withheld: true,
    }));
    vi.mocked(fetchAgentProfileSummary).mockResolvedValue(
      summary({
        minPeople: 5,
        activeDays: 4,
        firstActiveDate: null,
        trend: [
          ...week,
          { date: '2026-11-20T00:00:00', turns: 2000, users: null, withheld: false },
          { date: '2026-11-27T00:00:00', turns: null, users: null, withheld: true },
          { date: '2026-12-03T00:00:00', turns: 821, users: null, withheld: false },
        ],
      }),
    );
    const { unmount } = renderWithProvider(<AgentProfileView agentKey={AGENT_KEY} />, { access: { administration: false, seePii: false } });

    const trend = await screen.findByRole('list', { name: 'Counted turns per day' });
    expect(within(trend).getAllByRole('listitem', { name: /withheld$/ })).toHaveLength(8);
    expect(screen.getByText('First used in the period: withheld')).toBeInTheDocument();
    expect(screen.getByText(/the whole week is grey, days it was not used included/)).toBeInTheDocument();
    unmount();

    vi.mocked(fetchAgentProfileSummary).mockResolvedValue(
      summary({ minPeople: 5, activeDays: 7, firstActiveDate: null, lastActiveDate: null, trend: week }),
    );
    renderWithProvider(<AgentProfileView agentKey={AGENT_KEY} />, { access: { administration: false, seePii: false } });

    expect(await screen.findByText('Withheld')).toBeInTheDocument();
    expect(screen.getByText('First used in the period: withheld')).toBeInTheDocument();
  });

  it('labels a date shown without See PII by its counted turns alone, never with a people figure', async () => {
    vi.mocked(fetchAgentProfileSummary).mockResolvedValue(
      summary({
        minPeople: 5,
        trend: [
          { date: '2026-11-20T00:00:00', turns: 2000, users: null, withheld: false },
          { date: '2026-11-27T00:00:00', turns: null, users: null, withheld: true },
        ],
      }),
    );
    renderWithProvider(<AgentProfileView agentKey={AGENT_KEY} />, { access: { administration: false, seePii: false } });

    const trend = await screen.findByRole('list', { name: 'Counted turns per day' });
    expect(within(trend).getByRole('listitem', { name: /counted turns: 2,000$/ })).toBeInTheDocument();
    expect(within(trend).queryByRole('listitem', { name: /people/i })).not.toBeInTheDocument();
  });

  it('withholds the usage of an agent too few people used, and still shows what it was billed', async () => {
    vi.mocked(fetchAgentProfileSummary).mockResolvedValue(
      summary({
        minPeople: 5,
        withheld: true,
        turns: null,
        users: null,
        activeDays: null,
        firstActiveDate: null,
        lastActiveDate: null,
        trend: [],
        departments: [],
      }),
    );
    renderWithProvider(<AgentProfileView agentKey={AGENT_KEY} />, { access: { administration: false, seePii: false } });

    expect(await screen.findByText(/Fewer than 5 people used this agent in this period, or none could be matched to its turns, so its usage is withheld/)).toBeInTheDocument();
    expect(screen.queryByText('Top departments')).not.toBeInTheDocument();
    expect(screen.queryByText('Counted turns per day')).not.toBeInTheDocument();
    expect(await screen.findByText('Contoso (default)')).toBeInTheDocument();
  });

  it('tells no activity apart from usage it cannot show', async () => {
    vi.mocked(fetchAgentProfileSummary).mockResolvedValue(
      summary({ turns: 0, users: 0, activeDays: 0, firstActiveDate: null, lastActiveDate: null, trend: [], departments: [] }),
    );
    vi.mocked(fetchAgentProfilePeople).mockResolvedValue({ ...people, people: [], morePeople: false });
    renderWithProvider(<AgentProfileView agentKey={AGENT_KEY} />);

    // The page cannot tell that the audit import covered the period, so it says what was imported, not what happened.
    expect(await screen.findByText('No counted turns were imported for this period.')).toBeInTheDocument();
    expect(await screen.findByText(/^Nobody to list: no counted turn/)).toBeInTheDocument();
    expect(screen.queryByText('Top departments')).not.toBeInTheDocument();
  });

  it('says when no interaction record names the agent, and still shows the credits billed under its id', async () => {
    vi.mocked(fetchAgentProfileSummary).mockRejectedValue(notFound());
    vi.mocked(fetchAgentProfilePeople).mockRejectedValue(notFound());
    renderWithProvider(<AgentProfileView agentKey={AGENT_KEY} />);

    expect(await screen.findByText(/No Copilot interaction record names an agent with this id, so there is no usage to show/)).toBeInTheDocument();
    expect(screen.getAllByText(AGENT_KEY).length).toBeGreaterThanOrEqual(2);
    expect(await screen.findByText('Contoso (default)')).toBeInTheDocument();
    await waitFor(() => expect(screen.queryByText('Loading the people who used the agent…')).not.toBeInTheDocument());
    expect(screen.queryByText('Top people')).not.toBeInTheDocument();
  });

  it('keeps a failure to its own section', async () => {
    vi.mocked(fetchAgentProfileSummary).mockRejectedValue(new Error('Contoso network down'));
    vi.mocked(fetchAgentProfilePeople).mockRejectedValue(new PortalPermissionError('seePii', 'Portal.SeePii'));
    renderWithProvider(<AgentProfileView agentKey={AGENT_KEY} />);

    expect(await screen.findByText('Contoso network down')).toBeInTheDocument();
    expect(await screen.findByText('Individual details are hidden')).toBeInTheDocument();
    expect(await screen.findByText('Contoso (default)')).toBeInTheDocument();
  });

  it.each([
    ['notImported', costs({ state: 'notImported', billedCredits: null, days: [], environments: [] }), /No Copilot Studio billing has been imported for this period.*Copilot Studio billing connection page/],
    ['noMatchingLines', costs({ state: 'noMatchingLines', billedCredits: null, days: [], environments: [] }), /No Copilot Studio billing line in this period carries this agent’s id/],
    ['withheld', costs({ withheld: true, billedCredits: null, days: [], environments: [] }, 5), /^Withheld\. Every billing line for this agent in this period is one Microsoft reported fewer than 5 people on/],
  ])('explains credits that are %s', async (_, value, sentence) => {
    vi.mocked(fetchAgentProfileCosts).mockResolvedValue(value);
    renderWithProvider(<AgentProfileView agentKey={AGENT_KEY} />);

    expect(await screen.findByText(sentence)).toBeInTheDocument();
    expect(screen.queryByText('Copilot Credits billed')).not.toBeInTheDocument();
    expect(screen.getByText(/Not attributed to this agent/)).toBeInTheDocument();
  });

  it('says when some billing lines are left out for the privacy floor', async () => {
    vi.mocked(fetchAgentProfileCosts).mockResolvedValue(costs({ someLinesWithheld: true }, 5));
    renderWithProvider(<AgentProfileView agentKey={AGENT_KEY} />, { access: { administration: false, seePii: false } });

    expect(await screen.findByText(/these figures leave out this agent’s billing lines that Microsoft reported fewer than 5 people on/)).toBeInTheDocument();
    expect(screen.getByText('Copilot Credits billed')).toBeInTheDocument();
  });

  it('counts only the dates that billed credits as days billed, and tells a reader without See PII the figures are the lines shown', async () => {
    vi.mocked(fetchAgentProfileCosts).mockResolvedValue(
      costs(
        {
          someLinesWithheld: true,
          days: [
            { date: '2026-11-20T00:00:00', billedCredits: 1000 },
            { date: '2026-11-24T00:00:00', billedCredits: 0 },
            { date: '2026-11-27T00:00:00', billedCredits: 500.25 },
          ],
        },
        5,
      ),
    );
    renderWithProvider(<AgentProfileView agentKey={AGENT_KEY} />, { access: { administration: false, seePii: false } });

    const tile = (await screen.findByText('Days billed')).closest('.fui-Card') as HTMLElement;
    expect(within(tile).getByText('2')).toBeInTheDocument();

    fireEvent.click(within(tile).getByRole('button', { name: 'How "Days billed" is calculated' }));
    expect(
      await screen.findByText('The dates in the period on which the billing lines shown to you billed this agent more than 0 Copilot Credits.'),
    ).toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: 'How "Copilot Credits billed" is calculated' }));
    expect(
      await screen.findByText(/^The sum of the billed credits on the billing lines shown to you:.*could single out fewer than 5 people\.$/),
    ).toBeInTheDocument();
  });

  it('asks for nothing and points to the agent lists when no agent is named', () => {
    renderWithProvider(<AgentProfileView agentKey={null} />);

    expect(screen.getByText('No agent chosen')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Copilot Adoption' })).toHaveAttribute('href', '#/insights/copilot-adoption');
    expect(screen.getByRole('link', { name: 'Agent costs' })).toHaveAttribute('href', '#/insights/agent-costs');
    expect(fetchAgentProfileSummary).not.toHaveBeenCalled();
    expect(fetchAgentProfileCosts).not.toHaveBeenCalled();
  });

  it('opens on the window the link asks for, snapped, and reloads when the window changes', async () => {
    renderWithProvider(
      <MemoryRouter initialEntries={[`/insights/agent-profile?agentKey=${encodeURIComponent(AGENT_KEY)}&days=30`]}>
        <AgentProfilePage />
      </MemoryRouter>,
    );

    await waitFor(() => expect(fetchAgentProfileSummary).toHaveBeenCalledWith(AGENT_KEY, 28, expect.anything()));
    fireEvent.change(screen.getByRole('combobox', { name: 'Period' }), { target: { value: '90' } });
    await waitFor(() => expect(fetchAgentProfileSummary).toHaveBeenCalledWith(AGENT_KEY, 90, expect.anything()));
    expect(fetchAgentProfileCosts).toHaveBeenCalledWith(AGENT_KEY, 90, expect.anything());
  });

  it('reads in Spanish, with Spanish number formatting', async () => {
    await loadCatalog('es');
    vi.mocked(fetchAgentProfileSummary).mockResolvedValue(summary({ turns: 12345 }));
    renderWithProvider(<AgentProfileView agentKey={AGENT_KEY} />, { language: 'es' });

    expect(await screen.findByText('12.345')).toBeInTheDocument();
    expect(screen.getByText('Perfil del agente')).toBeInTheDocument();
    expect(screen.getAllByText('Turnos contabilizados').length).toBeGreaterThanOrEqual(1);
    expect(screen.getByText('De su organización')).toBeInTheDocument();
    expect(screen.getByText('Agente declarativo')).toBeInTheDocument();
  });
});

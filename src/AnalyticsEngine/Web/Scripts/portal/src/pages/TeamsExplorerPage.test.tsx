import { describe, it, expect, vi, beforeEach, onTestFinished } from 'vitest';
import { screen, fireEvent, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { loadCatalog } from '../i18n';
import { renderWithProvider } from '../test/renderWithProvider';
import TeamsExplorerPage from './TeamsExplorerPage';
import type {
  TeamsAvailability,
  TeamsCollaboration,
  TeamsMeetings,
  TeamsOverview,
  TeamsPeople,
  TeamsWindow,
} from '../types/teamsExplorer';

const mockAvailability = vi.fn();
const mockOverview = vi.fn();
const mockAdoption = vi.fn();
const mockMeetings = vi.fn();
const mockCollaboration = vi.fn();
const mockConversations = vi.fn();
const mockPeople = vi.fn();
const mockExport = vi.fn();
const mockWorkbook = vi.fn();

vi.mock('../api/teamsExplorerApi', () => ({
  fetchTeamsAvailability: (...args: unknown[]) => mockAvailability(...args),
  fetchTeamsOverview: (...args: unknown[]) => mockOverview(...args),
  fetchTeamsAdoption: (...args: unknown[]) => mockAdoption(...args),
  fetchTeamsMeetings: (...args: unknown[]) => mockMeetings(...args),
  fetchTeamsCollaboration: (...args: unknown[]) => mockCollaboration(...args),
  fetchTeamsConversations: (...args: unknown[]) => mockConversations(...args),
  fetchTeamsPeople: (...args: unknown[]) => mockPeople(...args),
  downloadTeamsExport: (...args: unknown[]) => mockExport(...args),
  downloadTeamsWorkbook: (...args: unknown[]) => mockWorkbook(...args),
}));

const window28: TeamsWindow = {
  days: 28,
  fromUtc: '2026-02-21T00:00:00Z',
  toUtc: '2026-03-20T00:00:00Z',
  usageFromUtc: '2026-02-18T00:00:00Z',
  usageToUtc: '2026-03-17T00:00:00Z',
  workingDays: 20,
};

const availability = (over: Partial<TeamsAvailability> = {}): TeamsAvailability => ({
  usageReportsAvailable: true,
  callsAvailable: true,
  serviceBusAvailable: true,
  teamsAnalyticsAvailable: true,
  cognitiveAvailable: true,
  userMetadataAvailable: true,
  authorisedTeams: 3,
  totalTeams: 5,
  teamCountsKnown: true,
  available: true,
  reasons: [],
  ...over,
});

const overview = (over: Partial<TeamsOverview> = {}): TeamsOverview => ({
  window: window28,
  queries: [{ key: 'overview-usage', sql: 'SELECT 1', error: null, elapsedMs: 12 }],
  kpis: {
    knownUsers: 1000,
    activeUsers: 620,
    reachPct: 62,
    channelMessages: 4000,
    privateMessages: 6000,
    openCollaborationPct: 40,
    meetingsAttended: 5000,
    meetingsOrganised: 900,
    meetingsPerActiveUser: 8.1,
    audioHours: 1200,
    videoSharePct: 45,
    screenShareSharePct: 20,
    calls: 3200,
    totalTeams: 5,
    activeTeams: 4,
    totalChannels: 20,
    activeChannels: 12,
  },
  trend: [],
  segmentMix: [
    { segment: 'Power', label: 'Power', description: 'Most working days.', users: 100, sharePct: 20 },
    { segment: 'Regular', label: 'Regular', description: 'Some working days.', users: 200, sharePct: 40 },
    { segment: 'Light', label: 'Light', description: 'Few working days.', users: 150, sharePct: 30 },
    { segment: 'Dormant', label: 'Dormant', description: 'None.', users: 50, sharePct: 10 },
  ],
  judgements: [
    {
      key: 'reach',
      tone: 'warning',
      headline: '62% of known users used Teams in this period.',
      detail: '620 of 1,000 directory users.',
    },
  ],
  ...over,
});

const meetings = (over: Partial<TeamsMeetings> = {}): TeamsMeetings => ({
  window: window28,
  queries: [],
  workingDayStartHour: 8,
  workingDayEndHour: 18,
  kpis: {
    calls: 3200,
    groupCalls: 1200,
    peerToPeerCalls: 2000,
    attendees: 600,
    callHours: 900,
    attendeeHours: 2400,
    meanDurationMinutes: 17,
    meanAttendees: 2.6,
    afterHoursPct: 8,
    weekendPct: 2,
    organiserConcentrationPct: 35,
    attendeeEngagementPct: 88,
  },
  trend: [],
  sizeDistribution: [],
  durationDistribution: [],
  heatmap: [],
  periodOfDay: [],
  modalityMix: [],
  topOrganisers: [],
  topAttendees: [],
  quality: { feedbackCount: 0, failureCount: 0, ratings: [], failureReasons: [], failureStages: [] },
  ...over,
});

const collaboration = (over: Partial<TeamsCollaboration> = {}): TeamsCollaboration => ({
  window: window28,
  queries: [],
  kpis: {
    totalTeams: 5,
    activeTeams: 4,
    dormantTeams: 1,
    ownerlessTeams: 2,
    authorisedTeams: 3,
    totalChannels: 20,
    activeChannels: 12,
    channelMessages: 4000,
    reactions: 900,
  },
  teams: [],
  channels: [],
  ownerlessTeams: [],
  dormantTeams: [],
  reactionMix: [],
  tabUsage: [],
  membershipTrend: [],
  ...over,
});

const people = (over: Partial<TeamsPeople> = {}): TeamsPeople => ({
  window: window28,
  queries: [],
  namesObfuscated: false,
  champions: [{
    userPrincipalName: 'champion@contoso.com',
    department: 'Πωλήσεις',
    activeDays: 18,
    channelMessages: 40,
    privateMessages: 90,
    meetingsOrganised: 6,
    meetingsAttended: 20,
    callsHosted: 3,
    callsAttended: 8,
    segment: 'Power',
    lastActivity: '2026-03-19T00:00:00Z',
  }],
  dormant: [{
    userPrincipalName: 'dormant@contoso.com',
    department: 'Πωλήσεις',
    activeDays: 0,
    channelMessages: 0,
    privateMessages: 0,
    meetingsOrganised: 0,
    meetingsAttended: 0,
    callsHosted: 0,
    callsAttended: 0,
    segment: 'Dormant',
    lastActivity: null,
  }],
  championsByDepartment: [{ name: 'Πωλήσεις', count: 9, sharePct: null }],
  ...over,
});

beforeEach(() => {
  vi.clearAllMocks();
  mockAvailability.mockResolvedValue(availability());
  mockOverview.mockResolvedValue(overview());
  mockMeetings.mockResolvedValue(meetings());
  mockCollaboration.mockResolvedValue(collaboration());
});

describe('TeamsExplorerPage', () => {
  it('exports the displayed Spanish tab independently of CSV and cancels a stale workbook', async () => {
    await loadCatalog('es');
    mockPeople.mockResolvedValue(people());
    mockWorkbook.mockReturnValueOnce(new Promise(() => {}));
    renderWithProvider(<TeamsExplorerPage />, { language: 'es' });
    const button = () => screen.getByRole('button', { name: 'Exportar pestaña a Excel' });
    await waitFor(() => expect(button()).toBeEnabled());
    fireEvent.click(screen.getByRole('tab', { name: 'Personas' }));
    await screen.findByText('Promotores de Teams');
    fireEvent.click(button());
    expect(mockWorkbook).toHaveBeenCalledWith('people', 28, 'department', 'es', expect.any(AbortSignal));
    expect(screen.getByRole('button', { name: 'Preparando el libro…' })).toBeDisabled();
    fireEvent.click(screen.getByRole('tab', { name: 'Información general' }));
    expect(mockWorkbook.mock.calls[0][4].aborted).toBe(true);
    await waitFor(() => expect(button()).toBeEnabled());
    expect(mockExport).not.toHaveBeenCalled();
  });

  it('only enables Excel after loading the current grouping, including a return to the first grouping', async () => {
    mockAdoption.mockImplementation(async (days, groupBy) => ({
      window: { ...window28, days }, queries: [], groupBy, segmentTrend: [], devices: [],
      breakdown: [{ name: 'Sales', activeUsers: 8, knownUsers: 10, reachPct: 80 }],
      rhythm: { meanDailyActiveUsers: 6, weeklyActiveUsers: 7, monthlyActiveUsers: 8, stickinessPct: 75 },
      lifecycle: { newUsers: 0, lapsedUsers: 0 }, segmentMix: [],
    }));
    renderWithProvider(<TeamsExplorerPage />);
    await screen.findByText('Teams reach');
    fireEvent.change(screen.getByLabelText('Reporting period'), { target: { value: '90' } });
    await waitFor(() => expect(mockOverview).toHaveBeenCalledWith(90, expect.any(AbortSignal)));
    fireEvent.click(screen.getByRole('tab', { name: 'Adoption & reach' }));
    const button = () => screen.getByRole('button', { name: 'Export tab to Excel' });
    const grouping = () => screen.findByLabelText('Group the adoption breakdown by');
    fireEvent.change(await grouping(), { target: { value: 'company' } });
    await waitFor(() => expect(button()).toBeEnabled());
    fireEvent.click(button());
    expect(mockWorkbook).toHaveBeenCalledWith('adoption', 90, 'company', 'en', expect.any(AbortSignal));
    fireEvent.change(await grouping(), { target: { value: 'department' } });
    await waitFor(() => expect(button()).toBeEnabled());
    expect(mockAdoption).toHaveBeenCalledTimes(3);
  });

  it('does not offer an incomplete workbook for a pending, failed or unavailable tab', async () => {
    mockOverview.mockResolvedValue(overview({ queries: [{ key: 'overview-usage', sql: '', error: 'timeout', elapsedMs: 0 }] }));
    mockAvailability.mockResolvedValue(availability({ callsAvailable: false }));
    renderWithProvider(<TeamsExplorerPage />);
    const button = screen.getByRole('button', { name: 'Export tab to Excel' });
    expect(button).toBeDisabled();
    await screen.findByText('Teams reach');
    expect(button).toBeDisabled();
    fireEvent.click(screen.getByRole('tab', { name: 'Meetings & calls' }));
    await screen.findByText(/The Teams calls import is switched off, so there are no call records to analyse/);
    expect(button).toBeDisabled();
  });

  it('offers an explicit Excel download in Spanish and supports opening it from the keyboard', async () => {
    const user = userEvent.setup();
    mockPeople.mockResolvedValue(people());
    await loadCatalog('es');
    // Tabster skips focus discovery in a zero-size document with no layout.
    const viewport = vi.spyOn(document.body, 'getBoundingClientRect').mockReturnValue(new DOMRect(0, 0, 1280, 880));
    const layout = vi.spyOn(HTMLElement.prototype, 'offsetParent', 'get').mockImplementation(function (this: HTMLElement) {
      return this.parentElement;
    });
    onTestFinished(() => {
      viewport.mockRestore();
      layout.mockRestore();
    });
    renderWithProvider(<TeamsExplorerPage />, { language: 'es' });

    await user.click(await screen.findByRole('tab', { name: 'Personas' }));
    const [options] = await screen.findAllByRole('button', { name: 'Opciones de exportación CSV' });
    options.focus();
    await user.keyboard('{Enter}');
    const excel = await screen.findByRole('menuitem', { name: 'CSV para Excel' });
    expect(excel).toHaveFocus();
    await user.keyboard('{Escape}');
    expect(options).toHaveFocus();
    expect(mockExport).not.toHaveBeenCalled();

    await user.keyboard('{Enter}{Enter}');
    expect(mockExport).toHaveBeenCalledWith('people', 28, 'department', { excelLocale: 'es-ES' });
  });

  it('opens on the overview and loads only that tab', async () => {
    renderWithProvider(<TeamsExplorerPage />);

    expect(await screen.findByText('Teams reach')).toBeInTheDocument();
    expect(mockOverview).toHaveBeenCalledTimes(1);

    // The other five tabs must not be fetched until they are opened - otherwise opening the page
    // costs six multi-query round trips.
    expect(mockMeetings).not.toHaveBeenCalled();
    expect(mockCollaboration).not.toHaveBeenCalled();
    expect(mockPeople).not.toHaveBeenCalled();
  });

  it('leads with the written findings, not just the charts', async () => {
    renderWithProvider(<TeamsExplorerPage />);

    expect(
      await screen.findByText('62% of known users used Teams in this period.'),
    ).toBeInTheDocument();
  });

  it('loads a tab when it is first opened', async () => {
    renderWithProvider(<TeamsExplorerPage />);
    await screen.findByText('Teams reach');

    fireEvent.click(screen.getByRole('tab', { name: 'Meetings & calls' }));

    await waitFor(() => expect(mockMeetings).toHaveBeenCalledTimes(1));
    expect(await screen.findByText('Attendee hours')).toBeInTheDocument();
  });

  it('renders call failure reasons as server-authored reasons, not quality rating codes', async () => {
    mockMeetings.mockResolvedValue(meetings({
      quality: {
        feedbackCount: 1,
        failureCount: 2,
        ratings: [{ key: 'poor', label: 'Poor', count: 1, sharePct: 100 }],
        failureReasons: [{ key: 'poor', label: 'Poor network path', count: 2, sharePct: 100 }],
        failureStages: [],
      },
    }));

    renderWithProvider(<TeamsExplorerPage />);
    await screen.findByText('Teams reach');
    fireEvent.click(screen.getByRole('tab', { name: 'Meetings & calls' }));

    expect(await screen.findByText('Poor network path')).toBeInTheDocument();
    expect(screen.getByText('Poor')).toBeInTheDocument();
  });

  it('refetches the visible tab when the period changes', async () => {
    renderWithProvider(<TeamsExplorerPage />);
    await screen.findByText('Teams reach');

    fireEvent.change(screen.getByLabelText('Reporting period'), { target: { value: '90' } });

    await waitFor(() => expect(mockOverview).toHaveBeenCalledTimes(2));
    expect(mockOverview).toHaveBeenLastCalledWith(90, expect.anything());
  });

  it('names every missing data source rather than hiding the tabs', async () => {
    mockAvailability.mockResolvedValue(
      availability({
        callsAvailable: false,
        cognitiveAvailable: false,
        reasons: [
          'The Teams calls import is switched off, so there are no call records.',
          'Cognitive services are not configured, so channel messages are not scored.',
        ],
      }),
    );

    renderWithProvider(<TeamsExplorerPage />);

    const toggle = await screen.findByRole('button', { name: /Show what is missing \(2\)/ });
    fireEvent.click(toggle);

    expect(
      await screen.findByText(/The Teams calls import is switched off/),
    ).toBeInTheDocument();

    // Every tab is still reachable - a hidden tab tells an admin nothing.
    expect(screen.getByRole('tab', { name: 'Meetings & calls' })).toBeInTheDocument();
    expect(screen.getByRole('tab', { name: 'Conversation insights' })).toBeInTheDocument();
  });

  it('explains an unavailable tab instead of showing zeros', async () => {
    mockAvailability.mockResolvedValue(availability({ callsAvailable: false, reasons: ['off'] }));
    renderWithProvider(<TeamsExplorerPage />);
    await screen.findByText('Teams reach');

    fireEvent.click(screen.getByRole('tab', { name: 'Meetings & calls' }));

    expect(
      await screen.findByText(/The Teams calls import is switched off, so there are no call records to analyse/),
    ).toBeInTheDocument();
  });

  it('surfaces a load failure instead of an empty page', async () => {
    mockOverview.mockRejectedValue(new Error("Couldn't load the Teams overview (500)."));

    renderWithProvider(<TeamsExplorerPage />);

    expect(
      await screen.findByText("Couldn't load the Teams overview (500)."),
    ).toBeInTheDocument();
  });

  it('says so when no Teams import is switched on at all', async () => {
    mockAvailability.mockResolvedValue(
      availability({
        usageReportsAvailable: false,
        callsAvailable: false,
        teamsAnalyticsAvailable: false,
        available: false,
        reasons: ['everything is off'],
      }),
    );

    renderWithProvider(<TeamsExplorerPage />);

    expect(
      await screen.findByText(/None of the Teams imports are switched on/),
    ).toBeInTheDocument();
  });

  it('shows a reader without See PII the power users per department but nobody by name', async () => {
    mockMeetings.mockResolvedValue(meetings({
      topOrganisers: [{ name: 'organiser@contoso.com', count: 4, sharePct: null }],
      topAttendees: [{ name: 'attendee@contoso.com', count: 9, sharePct: null }],
    }));
    mockPeople.mockResolvedValue(people());

    renderWithProvider(<TeamsExplorerPage />, { access: { administration: true, seePii: false } });
    await screen.findByText('Teams reach');

    fireEvent.click(screen.getByRole('tab', { name: 'Meetings & calls' }));
    expect(await screen.findByText('Attendee hours')).toBeInTheDocument();
    expect(screen.getByText('Individual details are hidden')).toBeInTheDocument();
    expect(screen.queryByText('Top organisers')).not.toBeInTheDocument();
    expect(screen.queryByText('Top attendees')).not.toBeInTheDocument();

    // Power users per department is a count, so it stays; the lists that name people give way to the note.
    fireEvent.click(screen.getByRole('tab', { name: 'People' }));
    expect(await screen.findByText('Where the champions are')).toBeInTheDocument();
    expect(screen.getByText('Πωλήσεις')).toBeInTheDocument();
    expect(screen.getByText('Individual details are hidden')).toBeInTheDocument();
    expect(screen.queryByText('Teams champions')).not.toBeInTheDocument();
    expect(screen.queryByText('Dormant users')).not.toBeInTheDocument();
    expect(screen.queryByText('champion@contoso.com')).not.toBeInTheDocument();
    expect(screen.queryByText('dormant@contoso.com')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Export CSV' })).not.toBeInTheDocument();
  });

  it('still shows the named people and the leaderboards to a reader with See PII', async () => {
    mockPeople.mockResolvedValue(people());
    renderWithProvider(<TeamsExplorerPage />, { access: { administration: false, seePii: true } });
    await screen.findByText('Teams reach');

    fireEvent.click(screen.getByRole('tab', { name: 'Meetings & calls' }));
    expect(await screen.findByText('Top organisers')).toBeInTheDocument();
    expect(screen.queryByText('Individual details are hidden')).not.toBeInTheDocument();

    fireEvent.click(screen.getByRole('tab', { name: 'People' }));
    expect(await screen.findByText('champion@contoso.com')).toBeInTheDocument();
    expect(screen.getByText('Teams champions')).toBeInTheDocument();
    expect(screen.getAllByRole('button', { name: 'Export CSV' })).toHaveLength(2);
    expect(screen.queryByText('Individual details are hidden')).not.toBeInTheDocument();
  });

  it('never tells a reader with See PII the names are hidden while the People tab loads', async () => {
    mockPeople.mockReturnValue(new Promise(() => {}));
    renderWithProvider(<TeamsExplorerPage />, { access: { administration: false, seePii: true } });
    await screen.findByText('Teams reach');

    fireEvent.click(screen.getByRole('tab', { name: 'People' }));
    await waitFor(() => expect(mockPeople).toHaveBeenCalled());
    expect(screen.queryByText('Individual details are hidden')).not.toBeInTheDocument();
  });
});

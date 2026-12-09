import { describe, it, expect, beforeEach, vi } from 'vitest';
import { screen, fireEvent, waitFor, act, within, configure } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { renderWithProvider } from '../test/renderWithProvider';
import LicenceActivityPage from './LicenceActivityPage';
import { serverMessageText } from '../components/licenceActivity/serverNotes';
import { EN_CATALOG, loadCatalog, translateStatic } from '../i18n';
import {
  fetchAvailability,
  fetchLicenceView,
  fetchOverview,
  fetchUsers,
  downloadExport,
  LicenceActivityApiError,
} from '../api/licenceActivityApi';
import { WORKLOADS } from '../types/licenceActivity';
import type {
  LicenceActivityAllLicences,
  LicenceActivityAvailability,
  LicenceActivityDistribution,
  LicenceActivityOverview,
  LicenceActivityQueryEcho,
  LicenceActivityUser,
  LicenceActivityUsers,
  LicenceActivityView,
  WorkloadKey,
} from '../types/licenceActivity';

vi.mock('../api/licenceActivityApi', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../api/licenceActivityApi')>();
  return {
    ...actual,
    fetchAvailability: vi.fn(),
    fetchOverview: vi.fn(),
    fetchLicenceView: vi.fn(),
    fetchUsers: vi.fn(),
    downloadExport: vi.fn(),
  };
});

const mockAvailability = vi.mocked(fetchAvailability);
const mockOverview = vi.mocked(fetchOverview);
const mockView = vi.mocked(fetchLicenceView);
const mockUsers = vi.mocked(fetchUsers);
const mockDownload = vi.mocked(downloadExport);

// The report now mounts a Fluent TabList and a headline summary above the drill-down, so the full
// availability -> overview -> users settle chain does a little more work on first paint. Give the
// async matchers headroom over the 1000ms default (the jsdom render of the Fluent tree is slow), and
// the whole-page integration tests a longer per-test budget than the 5s default.
configure({ asyncUtilTimeout: 3000 });
vi.setConfig({ testTimeout: 20000 });

async function showPeopleTab(name = 'People'): Promise<void> {
  fireEvent.click(await screen.findByRole('tab', { name }));
}

const echo: LicenceActivityQueryEcho = {
  from: '2026-04-22',
  to: '2026-05-19',
  departmentId: null,
  countryId: null,
  licenceTypeId: null,
  workload: 'teams',
  search: '',
  sort: 'activity',
  direction: 'desc',
  top: 10,
  page: 1,
  pageSize: 50,
};

function dist(workload: WorkloadKey): LicenceActivityDistribution {
  return { workload, high: 5, moderate: 3, low: 2, zero: 4, unknown: 1 };
}

function availability(over: Partial<LicenceActivityAvailability> = {}): LicenceActivityAvailability {
  return { available: true, minimumDays: 7, maximumDays: 180, messages: [], ...over };
}

/** Everyone holding a licence, as the read model reports it. */
function everyone(): LicenceActivityAllLicences {
  return { assignedUsers: 120, adoptionScore: 55, workloads: WORKLOADS.map((w) => dist(w.key)) };
}

function overview(over: Partial<LicenceActivityOverview> = {}): LicenceActivityOverview {
  return {
    snapshotId: 'ov1',
    generatedUtc: '2026-05-20T10:00:00Z',
    expiresUtc: '2026-05-20T10:05:00Z',
    query: echo,
    distinctAssignedUsers: 120,
    licences: [
      { licenceTypeId: 10, name: 'E5', skuId: 'ENTERPRISEPREMIUM', assignedUsers: 100, workloads: WORKLOADS.map((w) => dist(w.key)) },
      { licenceTypeId: 20, name: 'F3', skuId: 'DESKLESSPACK', assignedUsers: 50, workloads: WORKLOADS.map((w) => dist(w.key)) },
    ],
    coverage: [
      {
        workload: 'teams',
        status: 'ok',
        source: 'Usage reports',
        measure: 'active days',
        granularity: 'daily',
        message: null,
        effectiveFromUtc: '2026-04-22T00:00:00Z',
        effectiveToUtc: '2026-05-19T00:00:00Z',
        latestImportUtc: '2026-05-20T00:00:00Z',
        lagDays: 1,
        reportPeriodDays: 28,
        expectedSamples: 100,
        observedSamples: 95,
        unmatchedUsers: 2,
        snapshotDates: [],
      },
    ],
    departments: [{ id: 1, name: 'Μηχανικοί', assignedUsers: 60, workloads: [] }],
    countries: [{ id: 1, name: 'Ελλάδα', assignedUsers: 60, workloads: [] }],
    demographicsTruncated: false,
    messages: [],
    ...over,
  };
}

function user(): LicenceActivityUser {
  return {
    userId: 1,
    userPrincipalName: 'ada@contoso.com',
    department: 'Engineering',
    country: 'Greece',
    accountEnabled: true,
    workloads: [
      {
        workload: 'teams',
        status: 'known',
        band: 'high',
        source: 'Usage reports',
        measure: 'active days',
        activeSamples: 12,
        observedSamples: 20,
        expectedSamples: 20,
        averageActions: 4.2,
        lastActivityUtc: '2026-05-19T00:00:00Z',
      },
    ],
  };
}

function usersResponse(): LicenceActivityUsers {
  return {
    snapshotId: 'us1',
    generatedUtc: '2026-05-20T10:00:00Z',
    expiresUtc: '2026-05-20T10:02:00Z',
    overviewId: 'ov1',
    query: echo,
    totalUsers: 1,
    rankedUsers: 1,
    mostActive: [user()],
    leastActive: [user()],
    users: [user()],
    messages: [],
  };
}

beforeEach(() => {
  vi.clearAllMocks();
  mockOverview.mockResolvedValue(overview());
  mockView.mockImplementation(async (params) => {
    const loadedOverview = (await mockOverview.mock.results.at(-1)?.value) as LicenceActivityOverview | undefined;
    return {
      snapshotId: `view-${params.overviewId}`,
      overviewId: params.overviewId,
      generatedUtc: '2026-05-20T10:00:00Z',
      expiresUtc: '2026-05-20T10:05:00Z',
      visibleLicenceIds: loadedOverview?.licences.map((licence) => licence.licenceTypeId) ?? [],
      truncated: false,
      scoreRank: null,
      scoreRankOf: null,
      workloadRanks: {},
    };
  });
  mockUsers.mockImplementation(async (params) => ({
    ...usersResponse(),
    overviewId: params.overviewId,
    query: { ...echo, ...params, search: params.search ?? '' },
  }));
  mockDownload.mockResolvedValue(undefined);
});

describe('LicenceActivityPage - availability', () => {
  it('translates known server-authored notes and leaves new notes as server fallback', async () => {
    await loadCatalog('es');
    const es = (key: Parameters<typeof translateStatic>[1], values?: Parameters<typeof translateStatic>[2]) =>
      translateStatic('es', key, values);

    const translated = serverMessageText(es, EN_CATALOG['licenceActivity.note.privacy']);
    expect(translated).toContain('dirección de inicio de sesión');
    expect(translated).not.toContain('sign-in address');
    expect(serverMessageText(es, 'A new server-authored note.')).toBe('A new server-authored note.');
  });

  // The server's sentences, verbatim (LicenceActivityRules.Notes and a LicenceActivitySql coverage
  // message). Literal rather than read from EN_CATALOG so these prove the SPA recognises what the server
  // actually sends; serverAuthoredText.test.ts separately pins the catalog to the C#.
  const NO_DISPLAY_NAMES =
    "Staff names aren't collected by this product, so people are listed by their sign-in address. Search also checks their stored email address.";
  const RANKING_METHOD =
    'The most and least active lists rank people by how often they were active in the chosen service, then by their average activity, then by when they were last active. In the most active list, people with recorded activity across a fully measured period come first, then people with recorded activity whose period was only partly measured, then people measured across the whole period as doing nothing at all. Anyone whose activity could not be measured is left out of the least active list rather than being assumed inactive.';
  const NOT_IMPORTED = 'Collection is switched on for this service, but no report has arrived yet.';
  const teamsNotImported = (): LicenceActivityOverview['coverage'][number] => ({
    ...overview().coverage[0],
    status: 'notImported',
    message: NOT_IMPORTED,
    messageKey: 'm365.notImported',
  });

  it('translates the overview and drill-down notes, and rebuilds per-service coverage notes from their key', async () => {
    await loadCatalog('es');
    const es = (key: Parameters<typeof translateStatic>[1], values?: Parameters<typeof translateStatic>[2]) =>
      translateStatic('es', key, values);
    const coverage = [teamsNotImported()];
    const spanishNotImported = es('licenceActivity.coverageMessage.m365.notImported');

    expect(serverMessageText(es, NO_DISPLAY_NAMES)).toBe(es('licenceActivity.note.noDisplayNames'));
    expect(serverMessageText(es, NO_DISPLAY_NAMES)).not.toContain('sign-in');
    expect(serverMessageText(es, RANKING_METHOD)).toBe(es('licenceActivity.note.rankingMethod'));
    expect(serverMessageText(es, `Teams: ${NOT_IMPORTED}`, coverage)).toBe(`Teams: ${spanishNotImported}`);
    expect(serverMessageText(es, NOT_IMPORTED, coverage)).toBe(spanishNotImported);
    // Without the coverage entry there is nothing to rebuild from, so the server's English stands.
    expect(serverMessageText(es, `Teams: ${NOT_IMPORTED}`)).toBe(`Teams: ${NOT_IMPORTED}`);
    // An unrecognised coverage key keeps the server's sentence but still localises the note around it.
    expect(serverMessageText(es, `Teams: ${NOT_IMPORTED}`, [{ ...coverage[0], messageKey: 'm365.newMessage' }]))
      .toBe(`Teams: ${NOT_IMPORTED}`);
  });

  it('shows English readers exactly the sentences the server wrote', () => {
    const coverage = [teamsNotImported()];
    const en = (key: Parameters<typeof translateStatic>[1], values?: Parameters<typeof translateStatic>[2]) =>
      translateStatic('en', key, values);
    for (const note of [NO_DISPLAY_NAMES, RANKING_METHOD, `Teams: ${NOT_IMPORTED}`, NOT_IMPORTED]) {
      expect(serverMessageText(en, note, coverage)).toBe(note);
    }
  });

  it('renders the server-written overview and drill-down notes in Spanish on the page', async () => {
    mockAvailability.mockResolvedValue(availability());
    mockOverview.mockResolvedValue(overview({ coverage: [teamsNotImported()], messages: [NO_DISPLAY_NAMES, `Teams: ${NOT_IMPORTED}`] }));
    mockUsers.mockResolvedValue({ ...usersResponse(), messages: [RANKING_METHOD] });
    await loadCatalog('es');
    const es = (key: Parameters<typeof translateStatic>[1]) => translateStatic('es', key);

    renderWithProvider(<LicenceActivityPage />, { language: 'es' });

    expect(await screen.findByText(es('licenceActivity.note.noDisplayNames'))).toBeInTheDocument();
    expect(screen.getByText(`Teams: ${es('licenceActivity.coverageMessage.m365.notImported')}`)).toBeInTheDocument();
    await showPeopleTab(es('licenceActivity.page.tabPeople'));
    expect(await screen.findByText(es('licenceActivity.note.rankingMethod'))).toBeInTheDocument();
    // Whole-page text, because the drill-down's incomplete-coverage bar embeds the coverage message in a
    // longer sentence that an exact-text query would never match.
    for (const english of [NO_DISPLAY_NAMES, NOT_IMPORTED, RANKING_METHOD]) {
      expect(document.body.textContent).not.toContain(english);
    }
  });

  it('keeps settlement and mixed-gap explanations translated in overview and people notes', async () => {
    const message = EN_CATALOG['licenceActivity.coverageMessage.m365.unsettled'];
    const mixed = EN_CATALOG['licenceActivity.coverageMessage.m365.partialUnsettled'];
    const coverage = [
      { ...overview().coverage[0], status: 'partial', messageKey: 'm365.unsettled', message },
      { ...overview().coverage[0], workload: 'outlook' as const, status: 'partial', messageKey: 'm365.partialUnsettled', message: mixed },
    ];
    mockAvailability.mockResolvedValue(availability());
    mockOverview.mockResolvedValue(overview({ coverage, messages: [`Teams: ${message}`, `Outlook: ${mixed}`] }));
    mockUsers.mockResolvedValue({ ...usersResponse(), messages: [message] });
    await loadCatalog('es');
    const translated = translateStatic('es', 'licenceActivity.coverageMessage.m365.unsettled');
    const translatedMixed = translateStatic('es', 'licenceActivity.coverageMessage.m365.partialUnsettled');

    renderWithProvider(<LicenceActivityPage />, { language: 'es' });

    expect(await screen.findByText(`Teams: ${translated}`)).toBeInTheDocument();
    expect(screen.getByText(`Outlook: ${translatedMixed}`)).toBeInTheDocument();
    await showPeopleTab(translateStatic('es', 'licenceActivity.page.tabPeople'));
    expect(await screen.findByText(translated)).toBeInTheDocument();
    expect(document.body.textContent).not.toContain(message);
    expect(document.body.textContent).not.toContain(mixed);
  });

  it('shows an unavailable message and no export when the report cannot run', async () => {
    mockAvailability.mockResolvedValue(
      availability({ available: false, messages: ['This report needs the user details import turned on.'] }),
    );
    renderWithProvider(<LicenceActivityPage />);

    expect(await screen.findByText(/not available on this deployment/i)).toBeInTheDocument();
    expect(screen.getByText('This report needs the user details import turned on.')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /Export to Excel/i })).not.toBeInTheDocument();
    expect(mockOverview).not.toHaveBeenCalled();
  });

  it('surfaces an availability check failure', async () => {
    mockAvailability.mockRejectedValue(new Error('availability boom'));
    renderWithProvider(<LicenceActivityPage />);
    expect(await screen.findByText('availability boom')).toBeInTheDocument();
  });
});

describe('LicenceActivityPage - who sees the people', () => {
  it('shows the totals AND the per-person list to a reader holding See PII', async () => {
    mockAvailability.mockResolvedValue(availability());
    renderWithProvider(<LicenceActivityPage />);

    expect(await screen.findByText('Compare licences')).toBeInTheDocument();
    expect(await screen.findByText('Activity by service')).toBeInTheDocument();
    // Non-Latin (Greek) demographic values render without corruption (in the filters and the breakdown).
    expect(screen.getAllByText(/Μηχανικοί/).length).toBeGreaterThan(0);
    expect(screen.getAllByText(/Ελλάδα/).length).toBeGreaterThan(0);

    // With the portal's See PII permission the per-person list is part of the same report, and nothing
    // on the page mentions the report's old, removed role.
    expect(mockUsers).not.toHaveBeenCalled();
    await showPeopleTab();
    expect(await screen.findByText('Most and least active people')).toBeVisible();
    expect((await screen.findAllByText('ada@contoso.com')).length).toBeGreaterThan(0);
    expect(mockUsers).toHaveBeenCalled();
    expect(screen.queryByText(/ReadUsers/)).not.toBeInTheDocument();
    expect(screen.queryByText(/aggregate view/i)).not.toBeInTheDocument();
  });

  it('shows a reader without See PII every total but never asks for, shows or exports the people', async () => {
    mockAvailability.mockResolvedValue(availability());
    renderWithProvider(<LicenceActivityPage />, { access: { administration: true, seePii: false } });

    expect(await screen.findByText('Compare licences')).toBeInTheDocument();
    expect(await screen.findByText('Activity by service')).toBeInTheDocument();
    expect(screen.queryByRole('tab', { name: 'People' })).not.toBeInTheDocument();
    // Nor the shortcut to them from the licence detail.
    expect(screen.queryByRole('button', { name: 'See the most active people' })).not.toBeInTheDocument();

    const exportBtn = await screen.findByRole('button', { name: /Export to Excel/i });
    await waitFor(() => expect(exportBtn).toBeEnabled());
    fireEvent.click(exportBtn);
    await waitFor(() => expect(mockDownload).toHaveBeenCalledWith({ overviewId: 'ov1', tab: 'licences', viewId: 'view-ov1', language: 'en' }));

    // The drill-down panel stays mounted while hidden, so this is the check that matters: the people
    // were never requested - the server would refuse them - and never reached the page.
    expect(mockUsers).not.toHaveBeenCalled();
    expect(screen.queryByText('ada@contoso.com')).not.toBeInTheDocument();
  });

  it('offers a reader without See PII no department or country filter, and says why', async () => {
    mockAvailability.mockResolvedValue(availability());
    renderWithProvider(<LicenceActivityPage />, { access: { administration: false, seePii: false } });

    expect(await screen.findByText('Compare licences')).toBeInTheDocument();
    expect(screen.queryByLabelText('Filter by department')).not.toBeInTheDocument();
    expect(screen.queryByLabelText('Filter by country')).not.toBeInTheDocument();
    expect(
      screen.getByText(
        'Filtering by department or country needs the Portal.SeePII app role, because a filter can narrow the figures down to a single person.',
      ),
    ).toBeInTheDocument();
    // The server refuses the narrowing; the page never asks for it.
    for (const [params] of mockOverview.mock.calls) {
      expect(params.departmentId ?? null).toBeNull();
      expect(params.countryId ?? null).toBeNull();
    }
  });

  it('tells a reader without See PII the figures are hidden when so few people hold a licence', async () => {
    mockAvailability.mockResolvedValue(availability());
    mockOverview.mockResolvedValue(
      overview({
        query: { ...echo, minimumGroupSize: 5 },
        suppressed: true,
        distinctAssignedUsers: null,
        allLicences: { assignedUsers: null, adoptionScore: null, workloads: [] },
        licences: [],
        departments: [],
        countries: [],
      }),
    );
    renderWithProvider(<LicenceActivityPage />, { access: { administration: false, seePii: false } });

    expect(await screen.findByText('Figures hidden')).toBeInTheDocument();
    expect(
      screen.getByText(
        'So few people hold a licence in this selection that every figure would describe individuals, so the figures are hidden to protect their privacy.',
      ),
    ).toBeInTheDocument();
    expect(screen.queryByText('Compare licences')).not.toBeInTheDocument();
    expect(screen.queryByRole('tab', { name: 'Licences' })).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: /Export to Excel/i }));
    expect(mockView).not.toHaveBeenCalled();
    expect(mockDownload).toHaveBeenCalledWith({ overviewId: 'ov1', tab: 'licences', language: 'en' });
  });

  /** A reader without See PII: F3 is hidden because, with the rest of the table, it would give a small licence back. */
  function complementOverview(): LicenceActivityOverview {
    return overview({
      query: { ...echo, minimumGroupSize: 5 },
      allLicences: everyone(),
      licences: [
        { licenceTypeId: 10, name: 'E5', skuId: 'ENTERPRISEPREMIUM', assignedUsers: 100, workloads: WORKLOADS.map((w) => dist(w.key)) },
        { licenceTypeId: 20, name: 'F3', skuId: 'DESKLESSPACK', assignedUsers: null, withheld: true, withheldReason: 'revealsFewPeople', workloads: [] },
        { licenceTypeId: 30, name: 'Contoso Add-on', skuId: 'CONTOSO_ADDON', assignedUsers: null, withheld: true, withheldReason: 'fewHolders', workloads: [] },
      ],
    });
  }

  it('tells a reader without See PII why a licence that enough people hold is hidden, in the table and its detail', async () => {
    mockAvailability.mockResolvedValue(availability());
    mockOverview.mockResolvedValue(complementOverview());
    renderWithProvider(<LicenceActivityPage />, { access: { administration: false, seePii: false } });

    expect(
      await screen.findByText('Withheld: combined with other figures in this report, it could reveal a group of fewer than 5 people'),
    ).toBeInTheDocument();
    const panel = screen.getByRole('tabpanel');
    fireEvent.click(within(panel).getByRole('button', { name: /F3/ }));
    expect(within(panel).getByText('Each service for F3')).toBeVisible();
    expect(
      within(panel).getByText(
        'Enough people hold this licence, but its figures combined with the rest of this report could reveal a group of fewer than 5 people. Its assignment count and activity are withheld.',
      ),
    ).toBeInTheDocument();
  });

  it('tells a Spanish reader the same', async () => {
    mockAvailability.mockResolvedValue(availability());
    mockOverview.mockResolvedValue(complementOverview());
    await loadCatalog('es');
    renderWithProvider(<LicenceActivityPage />, { language: 'es', access: { administration: false, seePii: false } });

    expect(
      await screen.findByText(
        'Oculto: al combinarse con otras cifras del informe, podría revelar un grupo de menos de 5 personas',
        undefined,
        { timeout: 5000 },
      ),
    ).toBeInTheDocument();
    const panel = screen.getByRole('tabpanel');
    fireEvent.click(within(panel).getByRole('button', { name: /F3/ }));
    expect(
      await within(panel).findByText(
        'Esta licencia tiene suficientes titulares, pero sus cifras, combinadas con el resto del informe, podrían revelar un grupo de menos de 5 personas. Se ocultan el número de titulares y la actividad.',
      ),
    ).toBeInTheDocument();
  });

  it('keeps the people list on screen through a transient users failure', async () => {
    mockAvailability.mockResolvedValue(availability());
    mockUsers.mockResolvedValueOnce(usersResponse()).mockRejectedValueOnce(
      new LicenceActivityApiError('busy', 503, 'Reporting is busy.'),
    );
    renderWithProvider(<LicenceActivityPage />);
    await showPeopleTab();
    await screen.findAllByText('ada@contoso.com');

    fireEvent.change(screen.getByLabelText('Service'), { target: { value: 'outlook' } });
    expect(await screen.findByText('Reporting is busy.')).toBeInTheDocument();
    expect(screen.getByText('Most and least active people')).toBeInTheDocument();
    // Availability is read once per page load: nothing about the viewer can change under them now.
    expect(mockAvailability).toHaveBeenCalledTimes(1);
  });
});

describe('LicenceActivityPage - scale (50 SKUs)', () => {
  it('holds all SKUs but issues exactly one users request, for everyone holding a licence', async () => {
    // The skewed distribution the load fixture uses: a few tenant-wide SKUs, many tiny ones.
    const sizes = [1, 5, 25, 50, 100, 500, 5000, 15000, 60000];
    const licences = Array.from({ length: 50 }, (_, i) => ({
      licenceTypeId: i + 1,
      name: `SKU ${i + 1}`,
      skuId: `PART${i + 1}`,
      assignedUsers: sizes[i % sizes.length] + i, // varied, with a unique maximum
      workloads: WORKLOADS.map((w) => dist(w.key)),
    }));

    mockAvailability.mockResolvedValue(availability());
    mockOverview.mockResolvedValue(overview({ licences }));
    renderWithProvider(<LicenceActivityPage />);

    expect(await screen.findByRole('button', { name: /SKU 50/ }, { timeout: 8000 })).toBeVisible();
    expect(mockUsers).not.toHaveBeenCalled();
    await showPeopleTab();
    await screen.findAllByText('ada@contoso.com', undefined, { timeout: 8000 });
    expect(mockUsers).toHaveBeenCalledTimes(1);
    expect(mockUsers.mock.calls[0][0].licenceTypeId).toBeNull();
  });
});

describe('LicenceActivityPage - export', () => {
  it('exports only the current tab and waits for People to load before exporting it', async () => {
    mockAvailability.mockResolvedValue(availability());
    mockUsers.mockReturnValue(new Promise(() => {})); // never resolves -> no people list to attach
    renderWithProvider(<LicenceActivityPage />);

    const exportBtn = await screen.findByRole('button', { name: /Export to Excel/i });
    await waitFor(() => expect(exportBtn).toBeEnabled());
    fireEvent.click(exportBtn);
    await waitFor(() => expect(mockDownload).toHaveBeenCalledWith({ overviewId: 'ov1', tab: 'licences', viewId: 'view-ov1', language: 'en' }));
    expect(mockUsers).not.toHaveBeenCalled();
    await showPeopleTab();
    expect(exportBtn).toBeDisabled();
    fireEvent.click(exportBtn);
    expect(mockDownload).toHaveBeenCalledTimes(1);
    fireEvent.click(screen.getByRole('tab', { name: /By department/ }));
    expect(exportBtn).toBeEnabled();
    fireEvent.click(exportBtn);
    expect(mockDownload).toHaveBeenLastCalledWith({ overviewId: 'ov1', tab: 'byDemographic', language: 'en' });
  });

  it('includes the current users snapshot once the drill-down has loaded', async () => {
    mockAvailability.mockResolvedValue(availability());
    renderWithProvider(<LicenceActivityPage />);

    await showPeopleTab();
    await screen.findAllByText('ada@contoso.com'); // drill-down loaded -> usersId captured
    await act(async () => {}); // flush the onUsersSnapshot effect + page state update

    fireEvent.click(screen.getByRole('button', { name: /Export to Excel/i }));
    await waitFor(() => expect(mockDownload).toHaveBeenCalledWith({ overviewId: 'ov1', tab: 'people', usersId: 'us1', language: 'en' }));
  });

  it('waits for the new comparison order and exports the displayed view in Spanish', async () => {
    await loadCatalog('es');
    const es = (key: Parameters<typeof translateStatic>[1]) => translateStatic('es', key);
    mockAvailability.mockResolvedValue(availability());
    renderWithProvider(<LicenceActivityPage />, { language: 'es' });
    const exportBtn = await screen.findByRole('button', { name: es('licenceActivity.page.exportToExcel') });
    await waitFor(() => expect(exportBtn).toBeEnabled());

    let finish!: (value: LicenceActivityView) => void;
    mockView.mockReturnValueOnce(new Promise((resolve) => { finish = resolve; }));
    fireEvent.click(screen.getByRole('button', { name: /^Outlook/ }));
    expect(exportBtn).toBeDisabled();
    fireEvent.click(exportBtn);
    expect(mockDownload).not.toHaveBeenCalled();
    await waitFor(() => expect(mockView.mock.calls.at(-1)?.[0]).toMatchObject({ sort: 'outlook', direction: 'desc', language: 'es' }));

    await act(async () => finish({
      snapshotId: 'view-sorted', overviewId: 'ov1',
      generatedUtc: '2026-05-20T10:00:00Z', expiresUtc: '2026-05-20T10:05:00Z',
      visibleLicenceIds: [20, 10], truncated: false, scoreRank: null, scoreRankOf: null, workloadRanks: {},
    }));
    const tableRows = within(screen.getByRole('tabpanel')).getAllByRole('row');
    expect(tableRows[1]).toHaveTextContent('F3');
    expect(exportBtn).toBeEnabled();
    fireEvent.click(exportBtn);
    expect(mockDownload).toHaveBeenCalledWith({ overviewId: 'ov1', tab: 'licences', viewId: 'view-sorted', language: 'es' });
  });

  it('shows a refresh prompt when the figures are no longer held', async () => {
    mockAvailability.mockResolvedValue(availability());
    mockDownload.mockRejectedValue(
      new LicenceActivityApiError('expired', 410, 'These figures are no longer being held.'),
    );
    renderWithProvider(<LicenceActivityPage />);

    const exportBtn = await screen.findByRole('button', { name: /Export to Excel/i });
    await waitFor(() => expect(exportBtn).toBeEnabled());
    fireEvent.click(exportBtn);

    expect(await screen.findByText(/no longer being held/i)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Refresh' })).toBeInTheDocument();
  });

  it('disables export while the overview is still loading', async () => {
    mockAvailability.mockResolvedValue(availability());
    mockOverview.mockReturnValue(new Promise(() => {})); // never resolves
    renderWithProvider(<LicenceActivityPage />);

    const exportBtn = await screen.findByRole('button', { name: /Export to Excel/i });
    expect(exportBtn).toBeDisabled();
  });

  it('does not export the old users snapshot when clicking Export commits a new top count on blur', async () => {
    mockAvailability.mockResolvedValue(availability());
    mockUsers.mockResolvedValueOnce(usersResponse()).mockReturnValue(new Promise(() => {}));
    renderWithProvider(<LicenceActivityPage />);
    await showPeopleTab();
    await screen.findAllByText('ada@contoso.com');
    await act(async () => {});

    const events = userEvent.setup();
    const top = screen.getByRole('spinbutton', { name: 'Number of people in each list' });
    await events.clear(top);
    await events.type(top, '25');
    await events.click(screen.getByRole('button', { name: /Export to Excel/i }));

    await waitFor(() => expect(mockUsers.mock.calls.at(-1)?.[0].top).toBe(25));
    expect(screen.getByRole('button', { name: /Export to Excel/i })).toBeDisabled();
    expect(mockDownload).not.toHaveBeenCalled();
  });
});

describe('LicenceActivityPage - export refresh after expiry', () => {
  it('disables the totals-only export until a pending expiry refresh supplies a fresh overview', async () => {
    let finishOverview!: (value: LicenceActivityOverview) => void;
    const renewal = new Promise<LicenceActivityOverview>((resolve) => { finishOverview = resolve; });
    mockAvailability.mockResolvedValue(availability());
    mockUsers.mockReturnValue(new Promise(() => {})); // no people list to attach, so the export is totals-only
    mockOverview.mockResolvedValueOnce(overview()).mockReturnValueOnce(renewal);
    mockDownload.mockRejectedValueOnce(
      new LicenceActivityApiError('expired', 410, 'The overview expired.'),
    ).mockResolvedValue(undefined);
    renderWithProvider(<LicenceActivityPage />);
    const exportButton = await screen.findByRole('button', { name: /Export to Excel/i });
    await waitFor(() => expect(exportButton).toBeEnabled());
    fireEvent.click(exportButton);
    await screen.findByText('The overview expired.');

    fireEvent.click(screen.getByRole('button', { name: 'Refresh' }));
    expect(exportButton).toBeDisabled();
    fireEvent.click(exportButton);
    expect(mockDownload).toHaveBeenCalledTimes(1);
    expect(screen.getByText('Compare licences')).toBeInTheDocument();
    await waitFor(() => expect(mockOverview).toHaveBeenCalledTimes(2));

    await act(async () => { finishOverview(overview({ snapshotId: 'ov2' })); });
    await waitFor(() => expect(exportButton).toBeEnabled());
    fireEvent.click(exportButton);
    await waitFor(() => expect(mockDownload).toHaveBeenLastCalledWith({ overviewId: 'ov2', tab: 'licences', viewId: 'view-ov2', language: 'en' }));
  });

  it('re-mints the users snapshot on Refresh (same cached overviewId) without silently re-exporting', async () => {
    mockAvailability.mockResolvedValue(availability());
    // The overview stays cached: it returns the SAME snapshotId on reload, which is exactly the case
    // that made the old Refresh a no-op (the snapshot-id-changed effect never fired).
    mockOverview.mockResolvedValue(overview());
    // Each users fetch mints a fresh snapshot id, so a genuine re-mint is observable.
    const usersSnaps: string[] = [];
    mockUsers.mockImplementation(async () => {
      const id = `us${usersSnaps.length + 1}`;
      usersSnaps.push(id);
      return { ...usersResponse(), snapshotId: id };
    });
    // The first export fails as expired (users snapshots expire before the overview); later ones pass.
    mockDownload
      .mockRejectedValueOnce(
        new LicenceActivityApiError('expired', 410, 'These figures are no longer being held.'),
      )
      .mockResolvedValue(undefined);

    renderWithProvider(<LicenceActivityPage />);
    await showPeopleTab();
    await screen.findAllByText('ada@contoso.com');
    await act(async () => {}); // capture usersId = us1

    // Export -> 410 -> a Refresh prompt appears.
    fireEvent.click(screen.getByRole('button', { name: /Export to Excel/i }));
    expect(await screen.findByText(/no longer being held/i)).toBeInTheDocument();

    const usersBefore = mockUsers.mock.calls.length;
    // The drill-down keeps its own refresh control (its accessible name differs), so this exact
    // match resolves the export bar's Refresh unambiguously.
    fireEvent.click(screen.getByRole('button', { name: 'Refresh' }));

    // A fresh users request is issued (re-mint) and the error clears...
    await waitFor(() => expect(mockUsers.mock.calls.length).toBeGreaterThan(usersBefore));
    await waitFor(() => expect(screen.queryByText(/no longer being held/i)).not.toBeInTheDocument());
    await act(async () => {});
    // ...but Refresh does NOT silently re-export (still just the one failed attempt).
    expect(mockDownload).toHaveBeenCalledTimes(1);

    // A subsequent explicit export uses the same cached overviewId and the NEW users snapshot.
    fireEvent.click(screen.getByRole('button', { name: /Export to Excel/i }));
    await waitFor(() => {
      const last = mockDownload.mock.calls[mockDownload.mock.calls.length - 1][0];
      expect(last.overviewId).toBe('ov1');
      expect(last).toMatchObject({ tab: 'people', usersId: usersSnaps[usersSnaps.length - 1] });
      expect(last).not.toMatchObject({ usersId: 'us1' });
    });
    // Scope preserved across the refresh: still everyone holding a licence, against the same overview.
    const lastUsers = mockUsers.mock.calls[mockUsers.mock.calls.length - 1][0];
    expect(lastUsers).toMatchObject({ overviewId: 'ov1', licenceTypeId: null });
  });
});

describe('LicenceActivityPage - browse page survives an expiry refresh', () => {
  const usersParams = () => mockUsers.mock.calls[mockUsers.mock.calls.length - 1][0];

  it('keeps the admin on page 2 (and workload/sort/search) when Refresh re-mints the overview under a NEW id', async () => {
    mockAvailability.mockResolvedValue(availability());

    // The overview re-mints on reload: ov1 first, ov2 after Refresh. A brand-new id per reload is
    // exactly the case that used to reset the browse page (the drill-down treated the id as scope).
    let ovCount = 0;
    mockOverview.mockImplementation(async () => {
      ovCount += 1;
      return overview({ snapshotId: ovCount === 1 ? 'ov1' : 'ov2' });
    });

    // A multi-page list whose snapshot id is bound to the overview id + page, so a re-mint is visible.
    mockUsers.mockImplementation(async (params) => ({
      ...usersResponse(),
      overviewId: params.overviewId,
      snapshotId: `us-${params.overviewId}-p${params.page}`,
      totalUsers: 120,
      query: {
        ...echo,
        licenceTypeId: params.licenceTypeId,
        workload: params.workload,
        search: params.search ?? '',
        sort: params.sort,
        direction: params.direction,
        top: params.top,
        page: params.page,
        pageSize: params.pageSize,
      },
    }));

    // The first export fails as expired (users snapshots expire before the overview); later ones pass.
    mockDownload
      .mockRejectedValueOnce(
        new LicenceActivityApiError('expired', 410, 'These figures are no longer being held.'),
      )
      .mockResolvedValue(undefined);

    renderWithProvider(<LicenceActivityPage />);
    await showPeopleTab();
    await screen.findAllByText('ada@contoso.com');
    await act(async () => {});

    // Move off the defaults: a non-default workload and sort and search, then browse to page 2.
    fireEvent.change(screen.getByLabelText('Service'), { target: { value: 'outlook' } });
    await waitFor(() => expect(usersParams()).toMatchObject({ workload: 'outlook', page: 1 }));
    fireEvent.change(await screen.findByLabelText('Sort users'), { target: { value: 'upn:asc' } });
    await waitFor(() => expect(usersParams()).toMatchObject({ sort: 'upn', direction: 'asc' }));
    fireEvent.change(await screen.findByLabelText('Search users'), { target: { value: 'ada' } });
    fireEvent.click(screen.getByRole('button', { name: 'Search' }));
    await waitFor(() => expect(usersParams()).toMatchObject({ search: 'ada', page: 1 }));
    fireEvent.click(await screen.findByRole('button', { name: 'Next' }));
    await waitFor(() => expect(usersParams()).toMatchObject({ overviewId: 'ov1', page: 2 }));

    // Export -> 410 -> a Refresh prompt appears.
    await waitFor(() => expect(screen.getByRole('button', { name: /Export to Excel/i })).toBeEnabled());
    fireEvent.click(screen.getByRole('button', { name: /Export to Excel/i }));
    expect(await screen.findByText(/no longer being held/i)).toBeInTheDocument();

    const usersBefore = mockUsers.mock.calls.length;
    // Exact 'Refresh' resolves the export bar's button (the drill-down's is 'Refresh the list').
    fireEvent.click(screen.getByRole('button', { name: 'Refresh' }));

    // The overview re-mints to ov2 and the list is re-fetched - but the admin is STILL on page 2 with
    // the same workload/sort/search. (With the bug the fresh id reset this to page 1.)
    await waitFor(() => expect(usersParams().overviewId).toBe('ov2'));
    expect(mockUsers.mock.calls.length).toBeGreaterThan(usersBefore);
    expect(usersParams()).toMatchObject({
      overviewId: 'ov2',
      page: 2,
      workload: 'outlook',
      sort: 'upn',
      direction: 'asc',
      search: 'ada',
    });

    await waitFor(() => expect(screen.queryByText(/no longer being held/i)).not.toBeInTheDocument());
    await act(async () => {});
    // Refresh alone must not silently re-export.
    expect(mockDownload).toHaveBeenCalledTimes(1);

    // A subsequent explicit export references the fresh overview id AND the fresh users snapshot.
    fireEvent.click(screen.getByRole('button', { name: /Export to Excel/i }));
    await waitFor(() => {
      const last = mockDownload.mock.calls[mockDownload.mock.calls.length - 1][0];
      expect(last.overviewId).toBe('ov2');
      expect(last).toMatchObject({ tab: 'people', usersId: 'us-ov2-p2' });
    });
  });
});

describe('LicenceActivityPage - a real scope change resets the browse page', () => {
  const usersParams = () => mockUsers.mock.calls[mockUsers.mock.calls.length - 1][0];

  it('returns to page 1 and drops the stale export id when the demographic filter changes', async () => {
    mockAvailability.mockResolvedValue(availability());
    // A distinct overview id per demographic scope; department 1 stays in the catalogue so it remains
    // selectable after the scoped reply.
    mockOverview.mockImplementation(async (q) => overview({ snapshotId: `ov-dept-${q.departmentId ?? 'all'}` }));
    mockUsers.mockImplementation(async (params) => ({
      ...usersResponse(),
      overviewId: params.overviewId,
      snapshotId: `us-${params.overviewId}-p${params.page}`,
      totalUsers: 120,
      query: { ...echo, page: params.page },
    }));

    renderWithProvider(<LicenceActivityPage />);
    await showPeopleTab();
    await screen.findAllByText('ada@contoso.com');
    await act(async () => {});

    // Browse to page 2 of the current (all-departments) scope.
    fireEvent.click(screen.getByRole('button', { name: 'Next' }));
    await waitFor(() => expect(usersParams()).toMatchObject({ overviewId: 'ov-dept-all', page: 2 }));

    // Change the department filter: a genuine scope change, NOT a re-mint of the same query.
    fireEvent.change(screen.getByLabelText('Filter by department'), { target: { value: '1' } });
    await waitFor(() => expect(mockOverview.mock.calls.some((c) => c[0].departmentId === 1)).toBe(true));

    // The re-scoped list is fetched fresh at PAGE 1 against the NEW overview - never the old page/id.
    await waitFor(() => expect(usersParams()).toMatchObject({ overviewId: 'ov-dept-1', page: 1 }));

    // Let the fresh page-1 list settle (its snapshot id is captured for the export).
    await screen.findAllByText('ada@contoso.com');
    await act(async () => {});

    // And an export now references the new scope's ids, never the pre-change ones.
    fireEvent.click(screen.getByRole('button', { name: /Export to Excel/i }));
    await waitFor(() => {
      const last = mockDownload.mock.calls[mockDownload.mock.calls.length - 1][0];
      expect(last.overviewId).toBe('ov-dept-1');
      expect(last).toMatchObject({ tab: 'people', usersId: 'us-ov-dept-1-p1' });
    });
  });
});

describe('LicenceActivityPage - demographic filter options', () => {
  it('keeps every department selectable after a scoped reply, so you can switch straight from one to another', async () => {
    mockAvailability.mockResolvedValue(availability());
    const sales = { id: 1, name: 'Sales', assignedUsers: 60, workloads: [] };
    const support = { id: 2, name: 'Support', assignedUsers: 40, workloads: [] };
    // The backend only returns demographic groups WITHIN the current scope: filtering by a department
    // returns just that one. The UI must not let that collapse the selectable catalogue.
    mockOverview.mockImplementation(async (q) => {
      const departments =
        q.departmentId == null ? [sales, support] : [sales, support].filter((d) => d.id === q.departmentId);
      return overview({ departments, snapshotId: `ov-dept-${q.departmentId ?? 'all'}` });
    });

    renderWithProvider(<LicenceActivityPage />);
    const deptSelect = await screen.findByLabelText('Filter by department');
    expect(await within(deptSelect).findByRole('option', { name: 'Sales' })).toBeInTheDocument();
    expect(within(deptSelect).getByRole('option', { name: 'Support' })).toBeInTheDocument();

    // Select Sales -> overview refetches scoped to department 1 (its reply contains only Sales)...
    fireEvent.change(deptSelect, { target: { value: '1' } });
    await waitFor(() => expect(mockView.mock.calls.some(([query]) => query.overviewId === 'ov-dept-1')).toBe(true));

    // ...yet Support is STILL an option, so we can switch straight to it without going via "All".
    expect(within(deptSelect).getByRole('option', { name: 'Support' })).toBeInTheDocument();
    fireEvent.change(deptSelect, { target: { value: '2' } });
    await waitFor(() => expect(mockOverview.mock.calls.some((c) => c[0].departmentId === 2)).toBe(true));
  });
});

describe('LicenceActivityPage - preview label', () => {
  it('shows a Preview badge next to the Licence activity heading', async () => {
    mockAvailability.mockResolvedValue(availability());
    await act(async () => { renderWithProvider(<LicenceActivityPage />); });
    expect(screen.getByText('Preview')).toBeInTheDocument();
    expect(screen.getByText('Licence activity')).toBeInTheDocument();
  });

  it('explains cache lag, cold-load behaviour, and the no-judgement note', async () => {
    mockAvailability.mockResolvedValue(availability());
    await act(async () => { renderWithProvider(<LicenceActivityPage />); });
    const note = screen.getByText(/This report is in preview/);
    expect(note).toHaveAttribute('role', 'note');
    expect(note.textContent).toMatch(/5 minutes/i);
    expect(note.textContent).toMatch(/first look/i);
    expect(note.textContent).toMatch(/evidence of activity/i);
  });
});

describe('LicenceActivityPage - information architecture (tabs)', () => {
  // The single active (non-hidden) tab panel. Keep-mounted panels are hidden with the `hidden`
  // attribute, so exactly one panel is exposed to the accessibility tree at a time.
  const activePanel = () => screen.getByRole('tabpanel');

  it('splits the report into three tabs and leads with the licences, compared side by side', async () => {
    mockAvailability.mockResolvedValue(availability());
    renderWithProvider(<LicenceActivityPage />);

    expect(await screen.findByRole('tab', { name: 'Licences' })).toBeInTheDocument();
    expect(screen.getByRole('tab', { name: 'People' })).toBeInTheDocument();
    expect(screen.getByRole('tab', { name: /By department/ })).toBeInTheDocument();
    expect(screen.queryByRole('tab', { name: 'By service' })).not.toBeInTheDocument();

    const licences = activePanel();
    expect(licences).toHaveAttribute('id', 'la-panel-licences');
    expect(within(licences).getByText('People with a licence')).toBeVisible();
    expect(within(licences).getAllByText('120').length).toBeGreaterThan(0); // distinctAssignedUsers headline
    expect(within(licences).getByText('Compare licences')).toBeVisible();
    expect(within(licences).getAllByRole('note')[0]).toHaveTextContent(
      'Unknown means insufficient data, not no activity. No activity means complete reporting data shows no usage.',
    );
    fireEvent.click(within(licences).getAllByText('Why is activity Unknown?')[0]);
    expect(within(licences).getByText(/The official Copilot usage report covers Copilot-licensed users only/)).toBeVisible();
    expect(within(licences).getByText(/Under Where these figures come from, select Show data sources/)).toBeVisible();
  });

  it('demotes the coverage panel to a collapsible summary that still reveals every field', async () => {
    mockAvailability.mockResolvedValue(availability());
    renderWithProvider(<LicenceActivityPage />);
    await screen.findByRole('tab', { name: 'Licences' });

    // Collapsed by default: the full provenance panel (its "held for up to" caption is unique to it)
    // is not in the primary flow until asked for.
    expect(screen.queryByText(/held for up to/i)).not.toBeInTheDocument();

    fireEvent.click(screen.getByRole('button', { name: /show data sources/i }));
    expect(screen.getByText(/held for up to/i)).toBeInTheDocument();
    expect(screen.getAllByText(/Usage reports/).length).toBeGreaterThan(0);
  });

  it('shows the services for everyone holding a licence straight away, under the licence table', async () => {
    mockAvailability.mockResolvedValue(availability());
    mockOverview.mockResolvedValue(overview({ allLicences: everyone() }));
    renderWithProvider(<LicenceActivityPage />);
    await screen.findByRole('tab', { name: 'Licences' });

    const panel = activePanel();
    expect(within(panel).getByText('Activity by service')).toBeVisible();
    expect(within(panel).getByLabelText('Licence')).toHaveValue('all');
    expect(within(panel).getByText('Each service for Everyone holding a licence')).toBeVisible();
    for (const w of WORKLOADS) {
      expect(within(panel).getAllByText(w.label).length).toBeGreaterThan(0);
    }
    // No licence has been chosen, so nothing has been asked of the server beyond the one overview.
    expect(mockOverview).toHaveBeenCalledTimes(1);
  });

  it('shows a chosen licence in place, against everyone, and lists its people on the People tab', async () => {
    mockAvailability.mockResolvedValue(availability());
    mockOverview.mockResolvedValue(overview({ allLicences: everyone() }));
    renderWithProvider(<LicenceActivityPage />);
    await screen.findByRole('tab', { name: 'Licences' });

    // Choose F3 in the table: its detail appears below the table, on the same tab.
    fireEvent.click(await within(activePanel()).findByRole('button', { name: /F3/ }));
    expect(activePanel()).toHaveAttribute('id', 'la-panel-licences');
    expect(within(activePanel()).getByLabelText('Licence')).toHaveValue('20');
    expect(within(activePanel()).getByLabelText('Compare with')).toHaveValue('all');
    expect(within(activePanel()).getByText('Each service for F3')).toBeVisible();

    // The shortcut to the people opens the People tab on the same licence.
    fireEvent.click(within(activePanel()).getByRole('button', { name: 'See who holds it' }));
    expect(activePanel()).toHaveAttribute('id', 'la-panel-people');
    expect(within(activePanel()).getByLabelText('Licence')).toHaveValue('20');
    await waitFor(() => expect(mockUsers.mock.calls.at(-1)?.[0].licenceTypeId).toBe(20));
  });

  it('keeps the department and country breakdowns reachable under their tab', async () => {
    mockAvailability.mockResolvedValue(availability());
    renderWithProvider(<LicenceActivityPage />);
    await screen.findByRole('tab', { name: 'Licences' });

    fireEvent.click(screen.getByRole('tab', { name: /By department/ }));

    const panel = activePanel();
    expect(panel).toHaveAttribute('id', 'la-panel-byDemographic');
    expect(within(panel).getByText('Activity by department and country')).toBeVisible();
    expect(within(panel).getByText('By department')).toBeVisible();
    expect(within(panel).getByText('By country')).toBeVisible();
    expect(within(panel).getAllByRole('note')).toHaveLength(2);
    // Non-Latin (Greek) demographic values render, scoped to the breakdown (not the filter dropdown).
    expect(within(panel).getByText('Μηχανικοί')).toBeVisible();
    expect(within(panel).getByText('Ελλάδα')).toBeVisible();
  });

  it('lists the most and least active people across every licence on the People tab by default', async () => {
    mockAvailability.mockResolvedValue(availability());
    renderWithProvider(<LicenceActivityPage />);
    await screen.findByRole('tab', { name: 'Licences' });

    fireEvent.click(screen.getByRole('tab', { name: 'People' }));

    const panel = activePanel();
    expect(panel).toHaveAttribute('id', 'la-panel-people');
    expect(within(panel).getByText('Most and least active people')).toBeVisible();
    expect(within(panel).getByLabelText('Licence')).toHaveValue('all');
    await waitFor(() => expect(within(panel).getByText('Most active')).toBeVisible());
    expect(within(panel).getByText('Least active')).toBeVisible();
    expect(within(panel).getAllByText('Everyone holding a licence').length).toBeGreaterThan(0);
    expect(within(panel).getAllByText('ada@contoso.com').length).toBeGreaterThan(0);
    expect(mockUsers.mock.calls[0][0].licenceTypeId).toBeNull();

    // Narrowing to one licence re-asks for that licence's holders.
    fireEvent.change(within(panel).getByLabelText('Licence'), { target: { value: '10' } });
    await waitFor(() => expect(mockUsers.mock.calls.at(-1)?.[0].licenceTypeId).toBe(10));
  });

  it('keeps the reporting-window control visible above the tabs on every tab', async () => {
    mockAvailability.mockResolvedValue(availability());
    renderWithProvider(<LicenceActivityPage />);
    await screen.findByRole('tab', { name: 'Licences' });

    expect(screen.getByRole('button', { name: 'Last settled week' })).toBeInTheDocument();
    fireEvent.click(screen.getByRole('tab', { name: 'People' }));
    expect(screen.getByRole('button', { name: 'Last settled week' })).toBeInTheDocument();
  });
});

describe('LicenceActivityPage - notes about the figures', () => {
  beforeEach(() => window.localStorage.clear());

  it('gathers the notes into one panel the reader can hide, and remembers that they hid it', async () => {
    const PRIVACY = 'People are identified by their sign-in address.';
    const CAVEAT = 'Past activity is shown against who holds each licence today.';
    mockAvailability.mockResolvedValue(availability({ messages: [PRIVACY] }));
    mockOverview.mockResolvedValue(overview({ messages: [CAVEAT] }));
    const first = renderWithProvider(<LicenceActivityPage />);

    expect(await screen.findByText(CAVEAT)).toBeInTheDocument();
    expect(screen.getByText(PRIVACY)).toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Hide these notes' }));
    expect(screen.queryByText(CAVEAT)).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'About these figures (2 notes)' })).toBeInTheDocument();
    first.unmount();

    // A later visit keeps them out of the way, one click from coming back.
    renderWithProvider(<LicenceActivityPage />);
    const show = await screen.findByRole('button', { name: 'About these figures (2 notes)' });
    expect(screen.queryByText(PRIVACY)).not.toBeInTheDocument();
    fireEvent.click(show);
    expect(screen.getByText(PRIVACY)).toBeInTheDocument();
  });

  it('shows the sign-in address note once when the availability check and the overview both carry it', async () => {
    // The server's sentences, verbatim: LicenceActivityAPIController.Availability and
    // LicenceActivityRules.Notes.NoDisplayNames.
    const PRIVACY =
      'People are identified by their sign-in address. Staff names are not collected, so search and the user lists show the sign-in address instead. Department and country come from your directory.';
    const NO_DISPLAY_NAMES =
      "Staff names aren't collected by this product, so people are listed by their sign-in address. Search also checks their stored email address.";
    const CAVEAT = 'Past activity is shown against who holds each licence today.';
    let resolveOverview: (value: LicenceActivityOverview) => void = () => undefined;
    mockAvailability.mockResolvedValue(availability({ messages: [PRIVACY] }));
    mockOverview.mockReturnValue(new Promise((resolve) => (resolveOverview = resolve)));
    renderWithProvider(<LicenceActivityPage />);

    // Until the overview arrives, the availability check's note is the only one there is.
    expect(await screen.findByText(PRIVACY)).toBeInTheDocument();

    await act(async () => resolveOverview(overview({ messages: [NO_DISPLAY_NAMES, CAVEAT] })));
    expect(await screen.findByText(CAVEAT)).toBeInTheDocument();
    expect(screen.getByText(NO_DISPLAY_NAMES)).toBeInTheDocument();
    expect(screen.queryByText(PRIVACY)).not.toBeInTheDocument();
  });
});

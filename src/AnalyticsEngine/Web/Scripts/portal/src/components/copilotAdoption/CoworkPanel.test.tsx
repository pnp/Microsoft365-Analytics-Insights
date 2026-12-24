import { describe, it, expect, vi, beforeAll, beforeEach, afterEach } from 'vitest';
import { act, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { renderWithProvider } from '../../test/renderWithProvider';
import { LanguageSwitcher, loadCatalog } from '../../i18n';
import { PRINT_ROW_LIMIT, requestPrint, resetPrintPreparation } from '../shared/printPreparation';
import type {
  CopilotAdoptionOptions,
  CopilotAdoptionSummary,
  CoworkReadinessPage,
  CoworkReadinessRow,
} from '../../types/copilotAdoption';

const fetchCowork = vi.fn();
const coworkExportUrl = vi.fn((..._args: unknown[]) => '/api/CopilotAdoption/cowork/export?windowDays=28');

vi.mock('../../api/copilotAdoptionApi', () => ({
  fetchCowork: (...args: unknown[]) => fetchCowork(...args),
  coworkExportUrl: (...args: unknown[]) => coworkExportUrl(...args),
}));

// Imported after the mock so the panel picks up the stubbed module.
const { default: CoworkPanel } = await import('./CoworkPanel');
const { resetTimeSavedStore, TIME_SAVED_STORAGE_KEY } = await import('./coworkTimeSaved');
const { resetTimeSavedCohortStore, TIME_SAVED_COHORT_STORAGE_KEY } = await import('./timeSavedCohort');

const OPTIONS = {
  workingDaysPerWeek: 5,
  habitBucketNormalisationDays: 28,
  coworkLoadMinScore: 50,
  coworkFluencyMinScore: 50,
  coworkRegularMinActiveDays: 3,
  coworkAgentFamiliarityUplift: 10,
  coworkMeetingWeight: 35,
  coworkEmailWeight: 25,
  coworkCollaborationWeight: 20,
  coworkDocumentWeight: 20,
  coworkMeetingTarget: 5,
  coworkEmailTarget: 80,
  coworkCollaborationTarget: 50,
  coworkDocumentTarget: 30,
  copilotMinutesSavedPerMeeting: 5,
  copilotMinutesSavedPerMailThread: 1,
  copilotMinutesSavedPerDocument: 3,
  coworkEstimateLowerBoundRatio: 0.5,
  coworkOrganiseMeetingsShare: 0.25,
  coworkOrganiseMeetingsMinutes: 6,
  coworkPrepareMeetingsShare: 0.1,
  coworkPrepareMeetingsMinutes: 6,
  coworkSendEmailShare: 0.05,
  coworkSendEmailMinutes: 6,
  coworkPostInTeamsShare: 0.01,
  coworkPostInTeamsMinutes: 6,
  coworkCreateDocumentsShare: 0.02,
  coworkCreateDocumentsMinutes: 6,
} as CopilotAdoptionOptions;

function row(overrides: Partial<CoworkReadinessRow>): CoworkReadinessRow {
  return {
    userId: 1,
    userPrincipalName: 'aisha.rahman@contoso.com',
    mail: null,
    department: 'Operations',
    jobTitle: null,
    country: null,
    officeLocation: null,
    companyName: null,
    manager: null,
    accountEnabled: true,
    coworkInteractions: 0,
    coworkActiveDays: 0,
    lastCoworkInteractionUtc: null,
    usedCowork: false,
    regularCoworkUser: false,
    coordinationLoadScore: 80,
    fluencyScore: 70,
    adoptionScore: 60,
    agentsUsed: 1,
    collaborationScore: 50,
    meetingScore: 90,
    emailScore: 70,
    documentScore: 40,
    teamsMessages: 40,
    teamsMeetings: 6,
    emailsSent: 30,
    emailsRead: 50,
    filesViewedOrEdited: 12,
    lastM365ActivityUtc: null,
    tier: 'primeCandidate',
    tierLabel: 'Prime candidate',
    basis: 'inference',
    recommendForPolicy: true,
    rationale: 'Predicted fit - not yet measured.',
    totalCopilotCredits: null,
    ...overrides,
  };
}

function summary(overrides: Partial<CopilotAdoptionSummary> = {}): CopilotAdoptionSummary {
  return {
    options: OPTIONS,
    fromUtc: '2025-03-04T00:00:00Z',
    toUtc: '2025-03-31T00:00:00Z',
    generatedUtc: '2025-04-01T00:00:00Z',
    dataSources: {
      auditAvailable: true, auditHistoryStartUtc: '2025-01-01T00:00:00Z',
      m365UsageReportsAvailable: true, m365UsageReportDate: '2025-03-29T00:00:00Z',
    } as CopilotAdoptionSummary['dataSources'],
    coworkReadinessAvailable: true,
    coworkReadinessWithheld: false,
    coworkScoredUsers: 2,
    coworkEstablishedUsers: 1,
    coworkTriallingUsers: 0,
    coworkPrimeCandidates: 1,
    coworkBuildFluencyFirst: 0,
    coworkRecommendedForPolicy: 2,
    coworkAverageCoordinationLoad: 70,
    coworkAverageFluency: 60,
    coworkTiers: [
      {
        code: 'established',
        label: 'Established',
        basis: 'evidence',
        description: 'Already part of how they work.',
        users: 1,
        sharePct: 50,
      },
      {
        code: 'primeCandidate',
        label: 'Prime candidate',
        basis: 'inference',
        description: 'Enable these people first.',
        users: 1,
        sharePct: 50,
      },
    ],
    coworkQuadrant: [],
    coworkByDepartment: [],
    coworkCreditPosition: {
      available: false,
      snapshotUtc: null,
      entitled: null,
      consumed: null,
      available_credits: null,
      payAsYouGoConsumed: null,
      status: null,
      perUserCreditsAvailable: false,
    },
    coworkValueEstimate: {
      isModelled: true,
      cohortUsers: 0,
      activities: [],
      projectedCoworkTasks: 0,
      hoursPerMonthLow: 0,
      hoursPerMonthHigh: 0,
      assumptions: [],
    },
    ...overrides,
  } as CopilotAdoptionSummary;
}

function page(rows: CoworkReadinessRow[]): CoworkReadinessPage {
  return { total: rows.length, skip: 0, take: 50, rows, warnings: [] };
}

function render(s: CopilotAdoptionSummary) {
  return renderWithProvider(
    <CoworkPanel windowDays={28} summary={s} options={s.options} />,
  );
}

/** The tab is sectioned now; most assertions start by opening the section they are about. */
async function openSection(user: ReturnType<typeof userEvent.setup>, name: RegExp) {
  await user.click(screen.getByRole('tab', { name }));
  return screen.getByRole('tabpanel', { name });
}

// The people ready for Cowork now, all 40 modelled from their own work at the product defaults -
// people already using Cowork included (#692): 720 meetings organised x 25% = 180, 2,880 attended x
// 10% = 288, 14,400 emails x 5% = 720, 36,000 Teams messages x 1% = 360 and 7,200 files x 2% = 144:
// 1,692 pieces of work. 1,692 x 6 minutes = 10,152 minutes = 169.2 hours, 84.6 at the 50%
// conservative end.
const ESTIMATE = {
  isModelled: true,
  cohortUsers: 40,
  activities: [
    { activity: 'organiseMeetings' as const, volumePerMonth: 720 },
    { activity: 'prepareMeetings' as const, volumePerMonth: 2880 },
    { activity: 'sendEmail' as const, volumePerMonth: 14400 },
    { activity: 'postInTeams' as const, volumePerMonth: 36000 },
    { activity: 'createDocuments' as const, volumePerMonth: 7200 },
  ],
  projectedCoworkTasks: 1692,
  hoursPerMonthLow: 85,
  hoursPerMonthHigh: 169,
  assumptions: ['Assumes Cowork saves 6 minutes on each meeting it organises.', 'Time saved is NOT measured by this product.'],
};

// Every Copilot seat holder, the ceiling: 400 people doing eleven times the work of the 40 above -
// 18,612 pieces of work. 18,612 x 6 = 111,672 minutes = 1,861.2 hours, 930.6 conservative.
const FULL_ESTIMATE = {
  ...ESTIMATE,
  cohortUsers: 400,
  activities: ESTIMATE.activities.map((a) => ({ ...a, volumePerMonth: a.volumePerMonth * 11 })),
  projectedCoworkTasks: 18612,
  hoursPerMonthLow: 931,
  hoursPerMonthHigh: 1861,
};

/** A summary carrying both Cowork cohorts, as the server sends one for a tenant with readiness data. */
function withEstimates(overrides: Partial<CopilotAdoptionSummary> = {}) {
  return summary({
    coworkScoredUsers: 440,
    coworkPrimeCandidates: 40,
    coworkRecommendedForPolicy: 80,
    coworkNewAdoptionEstimate: ESTIMATE,
    coworkNonUserCeilingEstimate: FULL_ESTIMATE,
    coworkAdoptionUnavailableReason: null,
    // Deliberately different: using a legacy forecast as the headline must fail these tests.
    coworkValueEstimate: { ...ESTIMATE, cohortUsers: 80,
      activities: ESTIMATE.activities.map((a) => ({ ...a, volumePerMonth: a.volumePerMonth * 2 })) },
    coworkFullRolloutEstimate: { ...FULL_ESTIMATE, cohortUsers: 440 },
    coworkObservedUsage: {
      available: true, assessedUsers: 440, users: 40, interactions: 120, activeUserDays: 60,
      lastInteractionUtc: '2025-03-27T00:00:00Z', partial: false, assistedHours: null,
    },
    ...overrides,
  });
}

/**
 * Renders the panel and lets the people list's first load land. Without the wait that load resolves
 * after the test has finished, and React reports its state update as outside act().
 */
async function renderSettled(s: CopilotAdoptionSummary) {
  const result = render(s);
  await waitFor(() => expect(fetchCowork).toHaveBeenCalled());
  return result;
}

describe('CoworkPanel', () => {
  beforeEach(() => {
    fetchCowork.mockReset();
    fetchCowork.mockResolvedValue(page([row({})]));
    resetTimeSavedStore();
    resetTimeSavedCohortStore();
  });

  it('explains a missing import instead of showing an empty candidate list', async () => {
    // "No candidates" is a finding; a missing usage-report import is a fault. Rendering the first as
    // the second would tell an admin nobody needs Cowork when in fact nothing was measured.
    render(summary({ coworkReadinessAvailable: false }));

    expect(screen.getByText(/could not be assessed/)).toBeTruthy();
    expect(screen.getAllByText(/usage report/i).length).toBeGreaterThan(0);
    expect(fetchCowork).not.toHaveBeenCalled();
  });

  it('explains a filtered slice the capped assessment never reached, instead of blaming an import', () => {
    // A filter on a tenant whose Cowork assessment stopped at its row cap can select only people
    // who were cut off. Unknown, not zero - and not a missing import either. (In English the page
    // shows the server's own sentence; the Spanish catalog entry is checked by the i18n gates.)
    render(
      summary({
        coworkReadinessAvailable: false,
        warnings: [
          'Cowork readiness scores at most 50,000 seat holders, ranked by coordination load (when the Copilot audit log is imported, anyone it shows already using Cowork is taken first), and this tenant reached that limit. Nobody in this filtered population made the list, so there is nothing to show here. This is NOT a missing import: the Cowork assessment ran. Widen the filter, or read the Cowork tab for the whole tenant.',
        ],
        warningDetails: [{ key: 'coworkSliceNotAssessed', values: { maxUsers: 50000 } }],
      }),
    );

    expect(screen.getByText(/could not be assessed/)).toBeTruthy();
    expect(screen.getByText(/scores at most 50,000 seat holders/)).toBeTruthy();
    expect(screen.getByText(/NOT a missing import/)).toBeTruthy();
    expect(screen.queryByText(/usage report/i)).toBeNull();
    expect(fetchCowork).not.toHaveBeenCalled();
  });

  it('says Cowork has no licence of its own, beside the list it produces', async () => {
    const user = userEvent.setup();
    render(summary());

    const people = await openSection(user, /^People$/);
    expect(within(people).getByText(/no licence of its own/)).toBeTruthy();
    expect(within(people).getByText(/spending policy scoped to users or groups/)).toBeTruthy();
  });

  it('badges an observed tier differently from a predicted one', async () => {
    const user = userEvent.setup();
    render(summary());

    const readiness = await openSection(user, /Readiness/);
    const established = within(readiness).getByText('Established').closest('button') as HTMLElement;
    const prime = within(readiness).getByText('Prime candidate').closest('button') as HTMLElement;

    expect(within(established).getByText('Observed')).toBeTruthy();
    expect(within(prime).getByText('Predicted')).toBeTruthy();
  });

  it('opens the people list narrowed to a tier when its card is selected', async () => {
    // The tier cards and the list are in different sections now, so a card has to take the reader to
    // exactly the people it counted - and the list has to show that it has been narrowed.
    const user = userEvent.setup();
    render(summary());
    await waitFor(() => expect(fetchCowork).toHaveBeenCalled());

    const readiness = await openSection(user, /Readiness/);
    fetchCowork.mockClear();
    await user.click(within(readiness).getByText('Established').closest('button') as HTMLElement);

    expect(screen.getByRole('tabpanel', { name: /^People$/ })).toBeTruthy();
    await waitFor(() => expect(fetchCowork).toHaveBeenCalled());
    expect((fetchCowork.mock.calls.at(-1)![1] as { tiers: string[] }).tiers).toEqual(['established']);
    expect(
      (screen.getByRole('combobox', { name: 'Show' }) as HTMLSelectElement).value,
    ).toBe('established');
  });

  it('defaults to the recommended policy list and explains it without needing a tooltip', async () => {
    const user = userEvent.setup();
    render(summary());
    const people = await openSection(user, /^People$/);

    const show = within(people).getByRole('combobox', { name: 'Show' });
    expect(show).toHaveValue('recommended');
    expect(show).toHaveAccessibleDescription(/A suggested policy list, not a record of policy assignments/);
    expect(within(people).getByText(/Prime candidates plus people already using Cowork/)).toBeVisible();
    expect(within(people).getByText(/Merge the CSV into your existing policy scope; never replace the scope with it/)).toBeVisible();
    expect(within(people).queryAllByRole('checkbox')).toHaveLength(0);
    await waitFor(() => expect(fetchCowork.mock.calls.at(-1)![1]).toMatchObject({
      tiers: [], recommendedOnly: true, coworkUsersOnly: false,
    }));
  });

  it('replaces the whole population filter and keeps the CSV on the same list', async () => {
    const user = userEvent.setup();
    render(summary());
    const people = await openSection(user, /^People$/);
    const show = within(people).getByRole('combobox', { name: 'Show' });

    for (const [population, expected] of [
      ['usingCowork', { tiers: [], recommendedOnly: true, coworkUsersOnly: true }],
      ['newCandidates', { tiers: ['primeCandidate'], recommendedOnly: true, coworkUsersOnly: false }],
      ['all', { tiers: [], recommendedOnly: false, coworkUsersOnly: false }],
      ['primeCandidate', { tiers: ['primeCandidate'], recommendedOnly: false, coworkUsersOnly: false }],
      ['established', { tiers: ['established'], recommendedOnly: false, coworkUsersOnly: false }],
      ['recommended', { tiers: [], recommendedOnly: true, coworkUsersOnly: false }],
    ] as const) {
      await user.selectOptions(show, population);
      await waitFor(() => expect(fetchCowork.mock.calls.at(-1)![1]).toMatchObject(expected));
      expect(coworkExportUrl.mock.calls.at(-1)![1]).toBe(fetchCowork.mock.calls.at(-1)![1]);
    }

    await user.selectOptions(show, 'newCandidates');
    expect(show).toHaveAccessibleDescription(/They may already have access/);
    await user.selectOptions(show, 'all');
    expect(show).toHaveAccessibleDescription(/including known-disabled accounts and people not recommended/);
  });

  it('clears the search and observed-use restriction when a verdict card opens its full population', async () => {
    const user = userEvent.setup();
    render(summary());
    const people = await openSection(user, /^People$/);
    await user.selectOptions(within(people).getByRole('combobox', { name: 'Show' }), 'usingCowork');
    await user.type(within(people).getByRole('textbox', { name: 'Search Cowork candidates' }), 'finance{Enter}');
    await waitFor(() => expect(fetchCowork.mock.calls.at(-1)![1]).toMatchObject({
      search: 'finance', coworkUsersOnly: true,
    }));
    const readiness = await openSection(user, /Readiness/);
    await user.click(within(readiness).getByText('Prime candidate').closest('button') as HTMLElement);

    await waitFor(() => expect(fetchCowork.mock.calls.at(-1)![1]).toMatchObject({
      search: '', tiers: ['primeCandidate'], recommendedOnly: false, coworkUsersOnly: false,
    }));
    expect(within(people).getByRole('combobox', { name: 'Show' })).toHaveValue('primeCandidate');
    expect(within(people).getByRole('textbox', { name: 'Search Cowork candidates' })).toHaveValue('');
  });

  it('marks a predicted row in the table as predicted', async () => {
    const user = userEvent.setup();
    render(summary());

    const people = await openSection(user, /^People$/);
    await waitFor(() => expect(within(people).getByText('aisha.rahman@contoso.com')).toBeTruthy());

    const table = within(people).getByRole('table');
    expect(within(table).getByText('Predicted')).toBeTruthy();
  });

  it('hides the credit block entirely when the credit import has not run', async () => {
    render(summary());

    expect(screen.queryByText('Copilot Studio credit capacity')).toBeNull();
  });

  it('labels Copilot Studio capacity separately from Cowork billing', async () => {
    const user = userEvent.setup();
    render(
      summary({
        coworkCreditPosition: {
          available: true,
          snapshotUtc: '2026-08-20T00:00:00Z',
          entitled: 100000,
          consumed: 42000,
          available_credits: 58000,
          payAsYouGoConsumed: null,
          status: 'WithinCapacity',
          perUserCreditsAvailable: false,
        },
      }),
    );

    const rollout = await openSection(user, /Rollout plan/);
    expect(within(rollout).getByText('Copilot Studio credit capacity')).toBeTruthy();
    expect(within(rollout).getByText(/not Cowork funding or rollout headroom/)).toBeTruthy();
  });

  it('never gives the optional per-user credit import a column, even when it has rows', async () => {
    // The Power Platform per-user credit import is optional and, on most tenants, not configured.
    // A column would cost every tenant horizontal space for a figure most of them cannot populate,
    // in a table already wider than the screen - so it lives in the expander instead.
    const user = userEvent.setup();
    fetchCowork.mockResolvedValue(page([row({ totalCopilotCredits: 197.8 })]));

    render(
      summary({
        coworkCreditPosition: {
          available: true,
          snapshotUtc: null,
          entitled: null,
          consumed: null,
          available_credits: null,
          payAsYouGoConsumed: null,
          status: null,
          perUserCreditsAvailable: true,
        },
      }),
    );

    const people = await openSection(user, /^People$/);
    await waitFor(() => expect(within(people).getByText('aisha.rahman@contoso.com')).toBeTruthy());

    const header = within(within(people).getByRole('table')).getAllByRole('columnheader');
    expect(header.map((h) => h.textContent)).not.toContain('Copilot Studio Credits');

    await user.click(within(people).getByRole('button', { name: /Show the full assessment/ }));

    expect(await within(people).findByText('Copilot Studio Credits')).toBeTruthy();
  });

  it('omits the per-user credit figures entirely when no per-user rows exist', async () => {
    const user = userEvent.setup();
    render(summary());
    const people = await openSection(user, /^People$/);
    await waitFor(() => expect(within(people).getByText('aisha.rahman@contoso.com')).toBeTruthy());

    expect(screen.queryByText('Copilot Studio Credits')).toBeNull();

    await user.click(within(people).getByRole('button', { name: /Show the full assessment/ }));

    // The expander opened - so the absence below is a real absence, not an unopened panel.
    expect(await within(people).findByText('Justification')).toBeTruthy();
    expect(screen.queryByText('Copilot Credits')).toBeNull();
    expect(screen.queryByText('Copilot Studio Credits')).toBeNull();
  });

  /**
   * The defect this guards.
   *
   * The justification was a column, clamped to two lines AND off the right-hand edge of a table
   * wider than the screen, so the one sentence written per user to be read could not be read. It
   * now lives in the expander, in full.
   */
  it('keeps the justification out of the row and shows it in full when expanded', async () => {
    const user = userEvent.setup();
    const LONG =
      'Prime candidate - high coordination load (80) with enough Copilot fluency (70) to delegate; '
      + '6 meetings and 80 emails per active day, across 40 Teams messages.';
    fetchCowork.mockResolvedValue(page([row({ rationale: LONG })]));

    render(summary());
    const people = await openSection(user, /^People$/);
    await waitFor(() => expect(within(people).getByText('aisha.rahman@contoso.com')).toBeTruthy());

    expect(screen.queryByText(LONG)).toBeNull();

    await user.click(within(people).getByRole('button', { name: /Show the full assessment/ }));

    const rationale = await within(people).findByText(LONG);
    expect(rationale).toBeTruthy();
    // Not clamped and not hidden on hover - that combination is what made it unreadable before.
    expect(rationale.getAttribute('title')).toBeNull();
  });

  it('does not present an unverified workload as low fit or a zero score', async () => {
    const user = userEvent.setup();
    fetchCowork.mockResolvedValue(page([row({
      tier: 'workloadUnavailable', tierLabel: 'Workload assessment unavailable', basis: 'unavailable',
      coordinationLoadScore: null, meetingScore: null, emailScore: null, documentScore: null,
      collaborationScore: null, teamsMessages: 20, teamsMeetings: null, emailsSent: null,
      emailsRead: null, filesViewedOrEdited: null, recommendForPolicy: false,
      workloadUnavailableReason: 'workloadCoverageUnverified',
    })]));
    render(summary({ coworkPrimeCandidates: null, coworkBuildFluencyFirst: null, coworkAverageCoordinationLoad: null }));
    const people = await openSection(user, /^People$/);
    await waitFor(() => expect(within(people).getByText('aisha.rahman@contoso.com')).toBeTruthy());
    expect(within(people).getByText('Workload assessment unavailable')).toBeTruthy();
    expect(within(people).getByText('Unverified')).toBeTruthy();
    await user.click(within(people).getByRole('button', { name: /Show the full assessment/ }));
    expect(await within(people).findByText(/Missing values are unknown, not zero/)).toBeTruthy();
    expect(within(people).getAllByText('—').length).toBeGreaterThan(3);
  });

  /**
   * Cowork use is audit-only (#692). A person's detail shows their Cowork interactions from the Copilot
   * audit log, under a heading that says so, and nothing that reads as Microsoft's Cowork tasks: no
   * task count, no scheduled / user-initiated split, no automation ratio and no credits per task.
   */
  it('labels Cowork use as interactions from the Copilot audit log, never as tasks', async () => {
    const user = userEvent.setup();
    fetchCowork.mockResolvedValue(
      page([row({ usedCowork: true, coworkInteractions: 12, coworkActiveDays: 3, tier: 'established', basis: 'evidence' })]),
    );

    render(summary());
    const people = await openSection(user, /^People$/);
    await waitFor(() => expect(within(people).getByText('aisha.rahman@contoso.com')).toBeTruthy());
    expect(within(people).getByText('12 audit interactions in 3d')).toBeTruthy();

    await user.click(within(people).getByRole('button', { name: /Show the full assessment/ }));

    expect(await within(people).findByText('Cowork interactions, from the Copilot audit log')).toBeTruthy();
    expect(within(people).getByText('Audit interactions')).toBeTruthy();
    expect(within(people).queryAllByText(/Reported tasks|split not reported|scheduled|user-initiated|Automated|Credits per task/)).toHaveLength(0);
    expect(within(people).queryAllByText(/Cowork usage report/i)).toHaveLength(0);
  });

  it('shows an unattributable credit as a dash, never as zero', async () => {
    const user = userEvent.setup();
    fetchCowork.mockResolvedValue(page([row({ totalCopilotCredits: null })]));

    render(
      summary({
        coworkCreditPosition: {
          available: true,
          snapshotUtc: null,
          entitled: null,
          consumed: null,
          available_credits: null,
          payAsYouGoConsumed: null,
          status: null,
          perUserCreditsAvailable: true,
        },
      }),
    );

    const people = await openSection(user, /^People$/);
    await waitFor(() => expect(within(people).getByText('aisha.rahman@contoso.com')).toBeTruthy());

    await user.click(within(people).getByRole('button', { name: /Show the full assessment/ }));

    // A zero here would read as "this person costs nothing", which is a different claim entirely.
    const creditStat = (await within(people).findByText('Copilot Studio Credits')).closest('div');
    expect(creditStat).not.toBeNull();
    expect(within(creditStat as HTMLElement).getByText('\u2014')).toBeTruthy();
    expect(
      within(creditStat as HTMLElement).getByText('not attributable to this person - not zero'),
    ).toBeTruthy();
  });

  it('leads with ready non-users, not the policy audience, and shows the eligible non-user ceiling', async () => {
    await renderSettled(withEstimates());

    const hero = screen.getByRole('region', { name: '85\u2013169 hours a month' });
    expect(within(hero).getByText('from the 40 ready candidates with no Cowork use observed in this period')).toBeTruthy();
    expect(within(hero).getByText('931\u20131,861 h')).toBeTruthy();
    expect(within(hero).getByText('a month across 400 eligible non-users')).toBeTruthy();
    expect(within(hero).getByText(/^The ceiling, not a target/)).toBeTruthy();
    // Modelled pieces of work, not Cowork tasks: the product has no Cowork task count (#692).
    expect(
      within(hero).getByText(
        '1,692 pieces of work a month handed to Cowork, on top of what Copilot already saves - the part paid for in Copilot Credits.',
      ),
    ).toBeTruthy();
  });

  /**
   * The point of the activity model. The headline used to be tasks a month x minutes a task - it
   * could say how much time, but not where it would come from. Now it says which work: the meetings
   * people organise and attend, the email they send, their Teams messages and documents.
   */
  it('shows where the time would come from, kind of work by kind of work', async () => {
    await renderSettled(withEstimates());

    const hero = screen.getByRole('region', { name: '85\u2013169 hours a month' });
    expect(within(hero).getByText('Where the time would come from')).toBeTruthy();
    // 4,320 of the 10,152 minutes are email: 72 hours, 43% of the total.
    expect(within(hero).getByText('Send email - 72 h (43%)')).toBeTruthy();
    expect(within(hero).getByText('Organise meetings - 18 h (11%)')).toBeTruthy();
    expect(within(hero).getByText('Prepare for meetings - 29 h (17%)')).toBeTruthy();
    expect(within(hero).getByText('Post in Teams - 36 h (21%)')).toBeTruthy();
    expect(within(hero).getByText('Create documents - 14 h (8%)')).toBeTruthy();
    // Nothing is counted from Cowork tasks any more (#692).
    expect(within(hero).queryAllByText(/Cowork tasks already running/)).toHaveLength(0);
    expect(
      within(hero).getByRole('img', {
        name: 'Modelled time by kind of work: Organise meetings 11%, Prepare for meetings 17%, Send email 43%, Post in Teams 21% and Create documents 8%',
      }),
    ).toBeTruthy();
  });

  it('models each kind of work from what people already do, with its own share and minutes', async () => {
    await renderSettled(withEstimates());

    const row = screen.getByText('Organise meetings', { selector: 'span' }).closest('tr') as HTMLElement;
    expect(within(row).getByText('Meetings organised in Teams')).toBeTruthy();
    expect(within(row).getByText('720')).toBeTruthy();
    expect(within(row).getByText('180 a month handed to Cowork')).toBeTruthy();
    expect(within(row).getByRole('spinbutton', { name: 'Share of meetings organised handed to Cowork, in percent' })).toHaveValue(25);
    expect(within(row).getByRole('spinbutton', { name: 'Minutes saved on each meeting Cowork organises' })).toHaveValue(6);
    expect(within(row).getByText('18 h')).toBeTruthy();

    // Everyone is modelled from their work, people already using Cowork included: there is no row of
    // Cowork tasks counted as reported, and no minutes-per-task figure to set (#692).
    expect(screen.queryAllByText('Cowork tasks already running')).toHaveLength(0);
    expect(screen.queryByRole('spinbutton', { name: 'Minutes saved per Cowork task' })).toBeNull();

    expect(
      screen.getByText('Work done by hand a month by the 40 people covered, from Microsoft\u2019s usage reports.'),
    ).toBeTruthy();
  });

  it('badges the headline as modelled and as an assumption, never as published evidence', async () => {
    await renderSettled(withEstimates());

    const hero = screen.getByRole('region', { name: '85\u2013169 hours a month' });
    expect(within(hero).getByText('Modelled, not measured')).toBeTruthy();
    expect(within(hero).getByText('Assumption - not yet studied')).toBeTruthy();
    // Copilot's published studies stand behind the licence estimate. None of them measured Cowork.
    expect(screen.queryByText('Backed by published studies')).toBeNull();
  });

  it('restates the headline as minutes a working day for each person ready now', async () => {
    await renderSettled(withEstimates());

    // 10,152 minutes over 40 people x 20 working days = 12.7 minutes a day each, 6.3 at the conservative end.
    const hero = screen.getByRole('region', { name: '85\u2013169 hours a month' });
    expect(within(hero).getByText('6.3\u201313 minutes')).toBeTruthy();
    expect(within(hero).getByText('a working day, for each person ready now')).toBeTruthy();
  });

  it('falls back to the ceiling, and says it is one, when nobody is ready for Cowork yet', async () => {
    await renderSettled(
      withEstimates({
        coworkRecommendedForPolicy: 0,
        coworkNewAdoptionEstimate: {
          ...ESTIMATE,
          cohortUsers: 0,
          activities: [],
          projectedCoworkTasks: 0,
          hoursPerMonthLow: 0,
          hoursPerMonthHigh: 0,
        },
      }),
    );

    const hero = screen.getByRole('region', { name: '931\u20131,861 hours a month' });
    expect(within(hero).getByText('if all 400 eligible seat holders with no observed Cowork use adopted it')).toBeTruthy();
    expect(within(hero).getByText('a working day, for each eligible non-user')).toBeTruthy();
    // No second ceiling beside a headline that already is one, and no list of nobody to open.
    expect(within(hero).queryByText(/^a month if all/)).toBeNull();
    expect(within(hero).queryByRole('button', { name: /to enable/ })).toBeNull();
    // It says why it is modelling every seat holder, and that nobody ready is not the reader's choice.
    expect(within(hero).getByText(/^No ready candidate with no observed Cowork use was identified/)).toBeTruthy();
    expect(within(hero).getByRole('radio', { name: 'Ready candidates - no observed use (0)' })).toBeDisabled();
    expect(within(hero).getByRole('radio', { name: 'All eligible non-users (400)' })).toBeChecked();
    expect(sessionStorage.getItem(TIME_SAVED_COHORT_STORAGE_KEY)).toBeNull();
  });

  /**
   * The option to model every Copilot seat holder as well as the people ready now. Ready now stays the
   * default - it is the spending-policy decision - and is shown beside everyone when they lead.
   */
  it('models every Copilot seat holder when chosen, with the people ready now beside them', async () => {
    const user = userEvent.setup();
    await renderSettled(withEstimates());

    expect(screen.getByRole('radio', { name: 'Ready candidates - no observed use (40)' })).toBeChecked();
    await user.click(screen.getByRole('radio', { name: 'All eligible non-users (400)' }));

    const hero = screen.getByRole('region', { name: '931\u20131,861 hours a month' });
    expect(within(hero).getByText('if all 400 eligible seat holders with no observed Cowork use adopted it')).toBeTruthy();
    expect(within(hero).getByText(/^Modelling all eligible non-users, not only ready candidates/)).toBeTruthy();
    // Where a rollout starts, in place of the ceiling it has become.
    expect(within(hero).getByText('85\u2013169 h')).toBeTruthy();
    expect(within(hero).getByText('a month from 40 ready candidates with no observed Cowork use')).toBeTruthy();
    expect(within(hero).queryByText('a month across 400 eligible non-users')).toBeNull();
    expect(within(hero).getByText('a working day, for each eligible non-user')).toBeTruthy();
    expect(JSON.parse(sessionStorage.getItem(TIME_SAVED_COHORT_STORAGE_KEY) ?? '{}')).toEqual({ cowork: 'all' });

    // The working follows the headline.
    expect(screen.getByRole('radio', { name: 'All 400 eligible non-users' })).toBeChecked();
    expect(screen.getByText('158,400')).toBeTruthy();

    await user.click(screen.getByRole('radio', { name: 'Ready candidates - no observed use (40)' }));
    expect(screen.getByRole('region', { name: '85\u2013169 hours a month' })).toBeTruthy();
    expect(screen.getByRole('radio', { name: 'The 40 ready candidates' })).toBeChecked();
    expect(sessionStorage.getItem(TIME_SAVED_COHORT_STORAGE_KEY)).toBeNull();
  });

  /**
   * The people without a Copilot seat - every licence candidate. A what-if on top of a licence, since
   * Cowork needs one, and said as one; never added to the licence estimate.
   */
  it('models the people without a Copilot licence when chosen, and says they would need one first', async () => {
    const user = userEvent.setup();
    // 250 people doing five times the work of the 40 ready now: 8,460 pieces of work, 846 hours at six
    // minutes each, 423 at the conservative end.
    const withoutLicence = {
      ...ESTIMATE,
      cohortUsers: 250,
      activities: ESTIMATE.activities.map((a) => ({ ...a, volumePerMonth: a.volumePerMonth * 5 })),
      projectedCoworkTasks: 8460,
      hoursPerMonthLow: 423,
      hoursPerMonthHigh: 846,
    };
    await renderSettled(withEstimates({ coworkWithoutLicenceEstimate: withoutLicence }));

    await user.click(screen.getByRole('radio', { name: 'People without a Copilot licence (250)' }));

    const hero = screen.getByRole('region', { name: '423\u2013846 hours a month' });
    expect(within(hero).getByText('if the 250 people without a Copilot licence were licensed and used Cowork')).toBeTruthy();
    expect(within(hero).getByText(/^Modelling the people without a Copilot licence/)).toBeTruthy();
    expect(within(hero).getByText('a working day, for each person without a Copilot licence')).toBeTruthy();
    expect(JSON.parse(sessionStorage.getItem(TIME_SAVED_COHORT_STORAGE_KEY) ?? '{}')).toEqual({ cowork: 'withoutLicence' });

    // The working follows the headline.
    expect(screen.getByRole('radio', { name: 'The 250 people without a Copilot licence' })).toBeChecked();
  });

  it.each(['empty', 'unavailable', 'withheld'])(
    'keeps the separate licensing scenario explicitly selectable when adoption potential is %s', async (state) => {
      const user = userEvent.setup();
      const empty = { ...ESTIMATE, cohortUsers: 0, activities: [], hoursPerMonthLow: 0,
        hoursPerMonthHigh: 0, projectedCoworkTasks: 0 };
      await renderSettled(withEstimates({
        coworkNewAdoptionEstimate: state === 'empty' ? empty : null,
        coworkNonUserCeilingEstimate: state === 'empty' ? empty : null,
        coworkAdoptionUnavailableReason: state === 'unavailable' ? 'historyUnknown' : null,
        coworkNewAdoptionWithheld: state === 'withheld' ? 'revealsSmallerGroup' : null,
        coworkNonUserCeilingWithheld: state === 'withheld' ? 'revealsSmallerGroup' : null,
        coworkWithoutLicenceEstimate: { ...ESTIMATE, cohortUsers: 250 },
      }));
      expect(screen.queryByRole('region', { name: /hours a month/ })).toBeNull();
      expect(sessionStorage.getItem(TIME_SAVED_COHORT_STORAGE_KEY)).toBeNull();
      await user.click(screen.getByRole('radio', { name: 'People without a Copilot licence (250)' }));
      const hero = screen.getByRole('region', { name: '85\u2013169 hours a month' });
      expect(within(hero).getByText('Separate Cowork licensing scenario')).toBeTruthy();
      expect(within(hero).getByText('if the 250 people without a Copilot licence were licensed and used Cowork')).toBeTruthy();
      expect(within(hero).queryByText(/Readiness assessed for \d+ seat holders/)).toBeNull();
      expect(screen.getByRole('spinbutton', { name: 'Minutes saved on each email Cowork sends' })).toHaveValue(6);
      expect(screen.getByText(/^A separate licensing what-if over every licence candidate/)).toBeTruthy();
      expect(JSON.parse(sessionStorage.getItem(TIME_SAVED_COHORT_STORAGE_KEY) ?? '{}')).toEqual({ cowork: 'withoutLicence' });
      if (state === 'unavailable') {
        expect(within(hero).queryByRole('radio', { name: /use \(0\)/ })).toBeNull();
      }
    },
  );

  it('shows observed facts separately without manufacturing an existing-user benefit', async () => {
    const user = userEvent.setup();
    await renderSettled(withEstimates({ coworkDetected: true, coworkUsers: 4, coworkInteractions: 120 }));

    const observed = await openSection(user, /Observed use & benefit/);
    expect(within(observed).getByText('People with observed Cowork use')).toBeTruthy();
    expect(within(observed).getByText('120')).toBeTruthy();
    expect(within(observed).getByText('Active user-days')).toBeTruthy();
    expect(within(observed).getByText('Existing-user assisted hours: Not estimated')).toBeVisible();
    const explanation = within(observed).getByText(/Conversation\/task coverage, credit units and model provenance/);
    expect(explanation).not.toBeVisible();
    const details = within(observed).getByRole('button', { name: 'Definitions and benefit limitations' });
    expect(details).toHaveAttribute('aria-expanded', 'false');
    act(() => details.focus());
    await user.keyboard('{Enter}');
    expect(details).toHaveAttribute('aria-expanded', 'true');
    expect(explanation).toBeVisible();
    await user.keyboard(' ');
    expect(explanation).not.toBeVisible();
    expect(within(observed).queryByText(/0 hours/)).toBeNull();
  });

  /**
   * The defect this guards. The headline used to be one blended "Copilot and Cowork together" figure,
   * most of it Microsoft 365 Copilot's minutes on meetings, email and documents - for people who
   * already hold a licence. Enabling Cowork unlocks none of that, so the number quoted to justify
   * Copilot Credits was mostly the licence's, and rested on evidence that never measured Cowork. The
   * Cowork model reads meetings, email and documents too now - but only as work Cowork could take on,
   * at Cowork's own shares and minutes.
   */
  it('has no Microsoft 365 Copilot figure: that time belongs to the licence these people already hold', async () => {
    await renderSettled(withEstimates());

    expect(screen.queryByRole('spinbutton', { name: 'Minutes saved per meeting' })).toBeNull();
    expect(screen.queryByRole('spinbutton', { name: 'Minutes saved per email' })).toBeNull();
    expect(screen.queryByRole('spinbutton', { name: 'Minutes saved per document' })).toBeNull();
    expect(screen.queryByText(/^Assumes Microsoft 365 Copilot saves/)).toBeNull();
    expect(screen.queryByText('Sense check against published studies')).toBeNull();
    expect(screen.queryByText(/^Meetings: \d+ min each$/)).toBeNull();
    expect(document.body.textContent).not.toMatch(/Copilot and Cowork together|used Copilot and Cowork fully/);
  });

  it('renders catalogued estimate assumptions from the facts in force', async () => {
    await renderSettled(withEstimates());

    expect(
      screen.getByText(
        "Assumes Cowork saves 6 minutes on each meeting it organises, 6 on each meeting it prepares someone for, 6 on each email it sends, 6 on each Teams message it posts and 6 on each document it creates, on top of what Microsoft 365 Copilot already saves - Cowork's increment over Copilot alone. No study has yet measured Cowork's time savings, alone or for people who already use Copilot, so these figures are assumptions.",
      ),
    ).toBeTruthy();
    expect(
      screen.getByText(
        'Assumes people hand Cowork 25% of the meetings they organise, 10% of the meetings they attend, 5% of the emails they send, 1% of their Teams messages and 2% of the files they work on. No study has measured how much work people hand to Cowork either, so these shares are assumptions too.',
      ),
    ).toBeTruthy();
    expect(
      screen.getByText(
        "Covers 40 Copilot seat holders. The work people already do comes from Microsoft's usage reports, restated over 20 working days a month.",
      ),
    ).toBeTruthy();
    expect(
      screen.getByText('Only people with no Cowork use observed in this period are modelled, excluding known-disabled accounts. This does not establish lifetime non-use or lack of access.'),
    ).toBeTruthy();
    expect(screen.getByText(/^The minutes are Cowork's increment over Copilot alone\./)).toBeTruthy();
    expect(screen.getByText(/^Only work Microsoft's usage reports count is modelled\./)).toBeTruthy();
    expect(
      screen.getByText('The conservative scenario applies 50% of the assumed minutes; the other applies them in full. These are not confidence intervals or guaranteed bounds.'),
    ).toBeTruthy();
    expect(screen.queryByText(/potential at full use, not the gain over today/)).toBeNull();
    expect(screen.getByText(/These figures are a model for sizing a Cowork rollout, not a result\./)).toBeTruthy();
    expect(screen.getByText(/This report reports seats, people and hours - never money\./)).toBeTruthy();
  });

  it('shows the working for either cohort, starting with the people ready now', async () => {
    const user = userEvent.setup();
    await renderSettled(withEstimates());

    expect(screen.getByRole('radio', { name: 'The 40 ready candidates' })).toBeChecked();
    await user.click(screen.getByRole('radio', { name: 'All 400 eligible non-users' }));

    expect(
      screen.getByText(
        "Covers 400 Copilot seat holders. The work people already do comes from Microsoft's usage reports, restated over 20 working days a month.",
      ),
    ).toBeTruthy();
    // 14,400 emails x 11 for the 400 people modelled.
    expect(screen.getByText('158,400')).toBeTruthy();
    // The calculator shows its working for another cohort; the headline stays on the decision.
    expect(screen.getByRole('region', { name: '85\u2013169 hours a month' })).toBeTruthy();
  });

  it('never converts the modelled hours into money', async () => {
    await renderSettled(withEstimates());

    // Hours are the whole output. A currency figure derived from a modelled number is how a model
    // ends up quoted as a saving, which is exactly what this estimate must not become.
    expect(screen.getByText('85\u2013169 hours a month')).toBeTruthy();
    expect(screen.queryByText(/at the configured loaded hourly cost/)).toBeNull();
    expect(document.body.textContent).not.toMatch(/[£$€]\s?\d/);
  });

  it.each(['auditMissing', 'historyUnknown', 'historyLimited', 'incomplete'])(
    'withholds adoption hours for %s while preserving the separate observed-use section', async (reason) => {
      const user = userEvent.setup();
      await renderSettled(withEstimates({
        coworkNewAdoptionEstimate: null, coworkNonUserCeilingEstimate: null,
        coworkAdoptionUnavailableReason: reason,
      }));
      expect(screen.queryByRole('region', { name: /hours a month/ })).toBeNull();
      expect(screen.getAllByText('New-adoption potential unavailable').length).toBeGreaterThan(0);
      const observed = await openSection(user, /Observed use & benefit/);
      expect(within(observed).getByText('120')).toBeTruthy();
      expect(within(observed).getByText('Existing-user assisted hours: Not estimated')).toBeTruthy();
    },
  );

  it('keeps reporting facts visible and shares one optional evidence disclosure across sections', async () => {
    const user = userEvent.setup();
    await renderSettled(withEstimates());
    const hero = screen.getByRole('region', { name: '85\u2013169 hours a month' });
    for (const label of ['Reporting window', 'Seat holders assessed for readiness', 'Assessed workload-report cutoff', 'Analysis refreshed']) {
      expect(within(hero).getByText(label)).toBeVisible();
    }
    expect(within(hero).getByText('440')).toBeVisible();
    expect(within(hero).getByText('Modelled additional potential over Copilot alone - not measured benefit.')).toBeVisible();
    expect(screen.getAllByRole('button', { name: 'Sources and limitations', hidden: true })).toHaveLength(1);
    const limitations = screen.getByText(/Only retained, imported evidence is observed/);
    expect(limitations).not.toBeVisible();
    const toggle = within(hero).getByRole('button', { name: 'Sources and limitations' });
    expect(toggle).toHaveAttribute('aria-expanded', 'false');
    expect(document.getElementById(toggle.getAttribute('aria-controls')!)).toContainElement(limitations);
    act(() => toggle.focus());
    await user.keyboard('{Enter}');
    expect(limitations).toBeVisible();
    expect(within(hero).getByText(/Earliest retained Copilot audit record:/)).toHaveTextContent(/not proof of continuous import coverage/);
    await openSection(user, /Observed use & benefit/);
    expect(screen.getAllByText(/Only retained, imported evidence is observed/)).toHaveLength(1);
    expect(screen.getAllByText('Reporting window')).toHaveLength(1);
    await user.click(toggle);
    expect(limitations).not.toBeVisible();
  });

  it('does not repeat evidence when the adoption calculator is unavailable', async () => {
    await renderSettled(withEstimates({
      coworkNewAdoptionEstimate: null, coworkNonUserCeilingEstimate: null,
      coworkAdoptionUnavailableReason: 'historyUnknown',
    }));
    expect(screen.getAllByRole('button', { name: 'Sources and limitations', hidden: true })).toHaveLength(1);
    expect(screen.getAllByText(/Only retained, imported evidence is observed/)).toHaveLength(1);
  });

  it.each([
    { label: 'Sources and limitations', observed: false },
    { label: 'Definitions and benefit limitations', observed: true },
  ])('keeps the print-only heading for $label off screen', async ({ label, observed }) => {
    const user = userEvent.setup();
    await renderSettled(withEstimates());
    if (observed) await openSection(user, /Observed use & benefit/);

    const toggle = screen.getByRole('button', { name: label });
    const printHeading = screen.getAllByText(label).find((node) => node.closest('[data-print="only"]'));
    expect(printHeading).toBeDefined();
    expect(toggle).toBeVisible();
    expect(printHeading).not.toBeVisible();

    await user.click(toggle);
    expect(toggle).toHaveAttribute('aria-expanded', 'true');
    expect(toggle).toBeVisible();
    expect(printHeading).not.toBeVisible();
  });

  it('retains the single evidence disclosure when readiness is unavailable', () => {
    render(withEstimates({ coworkReadinessAvailable: false }));
    expect(screen.getAllByRole('button', { name: 'Sources and limitations' })).toHaveLength(1);
    expect(screen.getAllByText('Reporting window')).toHaveLength(1);
    expect(screen.getByText(/Only retained, imported evidence is observed/)).not.toBeVisible();
    expect(screen.queryByText('Seat holders assessed for readiness')).toBeNull();
  });

  it('explains withheld readiness without rendering the small-group figures', () => {
    render(withEstimates({
      coworkReadinessWithheld: true,
      coworkScoredUsers: null,
      coworkTiers: [],
      coworkByDepartment: [],
      coworkQuadrant: [],
      coworkValueEstimate: null,
      coworkFullRolloutEstimate: null,
      coworkNewAdoptionEstimate: null,
      coworkNonUserCeilingEstimate: null,
      coworkObservedUsage: {
        available: false, assessedUsers: null, users: null, interactions: null, activeUserDays: null,
        lastInteractionUtc: null, partial: false, assistedHours: null, withheldReason: 'revealsSmallerGroup',
      },
    }));
    expect(screen.getAllByText(/Figures are withheld because a cohort or its complement/).length).toBeGreaterThan(0);
    expect(screen.queryByText('Seat holders scored')).toBeNull();
    expect(screen.queryByText('Prime candidate')).toBeNull();
  });

  it('shows a dash for the fluency of a department where few people used Copilot, and says why the chart has no point for it (#844)', async () => {
    const department = { licensedUsers: 25, primeCandidates: 6, primeCandidateRatePct: 24, regularCoworkUsers: 7, coworkAdoptionPct: 28, averageCoordinationLoad: 41 };
    await renderSettled(withEstimates({
      coworkByDepartment: [
        { segment: 'Finance', ...department, averageFluency: 58 },
        { segment: 'Legal', ...department, averageFluency: null },
      ],
      coworkQuadrant: [],
      smallestGroupsWithheld: ['fewActiveDepartments'],
    }));

    const legal = within(screen.getByText('Legal').closest('tr')!);
    expect(legal.getByTitle(/^Hidden: fewer than 5 people are behind this figure/)).toHaveTextContent('\u2014');
    expect(legal.queryByText('0')).toBeNull();
    expect(within(screen.getByText('Finance').closest('tr')!).getByText('58')).toBeInTheDocument();
    expect(screen.getByText(/^A department is also missing from this chart when too few people used Copilot in it/)).toBeInTheDocument();
    expect(screen.queryByText(/^Not enough Copilot seats in any one department to plot/)).toBeNull();
  });

  it('opens all observed accounts, including disabled-account diagnostics, without changing the forecast', async () => {
    const user = userEvent.setup();
    await renderSettled(withEstimates());
    const observed = await openSection(user, /Observed use & benefit/);
    await user.click(within(observed).getByRole('button', { name: 'See people with observed Cowork use' }));
    await waitFor(() => expect(fetchCowork.mock.calls.at(-1)![1]).toMatchObject({
      coworkUsersOnly: true, recommendedOnly: false, prospectiveOnly: false,
    }));
    expect(screen.getByRole('region', { name: '85\u2013169 hours a month' })).toBeTruthy();
    expect(screen.getByText(/These controls filter the people list and CSV, not the estimate/)).toBeTruthy();
  });

  it('shows unknown facts as unavailable, never as zero assisted hours', async () => {
    const user = userEvent.setup();
    await renderSettled(withEstimates({
      coworkObservedUsage: { available: false, assessedUsers: null, users: null, interactions: null,
        activeUserDays: null, lastInteractionUtc: null, partial: true, assistedHours: null },
    }));
    const observed = await openSection(user, /Observed use & benefit/);
    expect(within(observed).getByText(/Observed Cowork facts are unavailable/)).toBeTruthy();
    expect(within(observed).getByText('Existing-user assisted hours: Not estimated')).toBeTruthy();
    expect(within(observed).queryByText(/^0$/)).toBeNull();
  });

  it('does not label a privacy-withheld ready cohort as zero when the broader scenario can be shown', async () => {
    await renderSettled(withEstimates({
      coworkNewAdoptionEstimate: null, coworkNewAdoptionWithheld: 'revealsSmallerGroup',
    }));
    const hero = screen.getByRole('region', { name: '931\u20131,861 hours a month' });
    expect(within(hero).getByRole('radio', { name: 'Ready candidates - figures withheld' })).toBeDisabled();
    expect(within(hero).queryByRole('radio', { name: /use \(0\)/ })).toBeNull();
    expect(within(hero).getByText(/Figures are withheld because a cohort or its complement/)).toBeTruthy();
    expect(within(hero).queryByText(/No ready candidate.*was identified/)).toBeNull();
  });

  it('shows no headline for an empty cohort', async () => {
    render(summary());

    expect(screen.queryByText(/^[\d,]+\u2013[\d,]+ hours a month$/)).toBeNull();
    expect(screen.queryByText('Modelled, not measured')).toBeNull();
  });

  it('says the usage reports are missing, rather than that there is nothing to model, when they have not been imported', async () => {
    await renderSettled(
      summary({
        dataSources: { m365UsageReportsAvailable: false } as CopilotAdoptionSummary['dataSources'],
        coworkAdoptionUnavailableReason: 'workloadMissing',
      }),
    );

    expect(screen.getAllByText(/None have been imported for this period, so there is nothing to model yet\./).length).toBeGreaterThan(0);
    expect(screen.queryByText(/^There is nobody to model yet/)).toBeNull();
  });
});

describe('CoworkPanel time-saved assumptions', () => {
  beforeEach(() => {
    fetchCowork.mockReset();
    fetchCowork.mockResolvedValue(page([row({})]));
    resetTimeSavedStore();
    resetTimeSavedCohortStore();
  });

  it('recomputes the headline from the reader\u2019s own minutes and keeps them for the session', async () => {
    const user = userEvent.setup();
    await renderSettled(withEstimates());

    const input = screen.getByRole('spinbutton', { name: 'Minutes saved on each email Cowork sends' });
    await user.clear(input);
    await user.type(input, '12');

    // 720 emails handed over x 6 more minutes = 4,320 more: 14,472 minutes = 241.2 hours, 120.6
    // conservative. The ceiling's 7,920 emails give 47,520 more: 159,192 minutes = 2,653.2 hours.
    expect(await screen.findByText('121\u2013241 hours a month')).toBeTruthy();
    expect(screen.getByText('1,327\u20132,653 h')).toBeTruthy();
    expect(screen.getByText(/^Using your figures for how much of each kind of work Cowork takes on/)).toBeTruthy();
    expect(JSON.parse(sessionStorage.getItem(TIME_SAVED_STORAGE_KEY) ?? '{}')).toEqual({ sendEmailMinutes: 12 });

    await user.click(screen.getByRole('button', { name: 'Reset every figure to the product default' }));
    expect(await screen.findByText('85\u2013169 hours a month')).toBeTruthy();
    expect(sessionStorage.getItem(TIME_SAVED_STORAGE_KEY)).toBeNull();
  });

  it('recomputes from the reader\u2019s own share, and states it with the assumptions', async () => {
    const user = userEvent.setup();
    await renderSettled(withEstimates());

    const input = screen.getByRole('spinbutton', { name: 'Share of emails sent handed to Cowork, in percent' });
    await user.clear(input);
    await user.type(input, '10');

    // Twice the emails handed over: the same 4,320 more minutes as doubling their minutes.
    expect(await screen.findByText('121\u2013241 hours a month')).toBeTruthy();
    expect(screen.getByText(/, 10% of the emails they send,/)).toBeTruthy();
    expect(screen.getByText('1,440 a month handed to Cowork')).toBeTruthy();
    expect(JSON.parse(sessionStorage.getItem(TIME_SAVED_STORAGE_KEY) ?? '{}')).toEqual({ sendEmailShare: 0.1 });
  });

  it('refuses a figure outside the bounds rather than modelling it', async () => {
    const user = userEvent.setup();
    await renderSettled(withEstimates());

    // Typed a character at a time, so the figure must be invalid at every step.
    const input = screen.getByRole('spinbutton', { name: 'Minutes saved on each email Cowork sends' });
    await user.clear(input);
    await user.type(input, '-3');

    expect(await screen.findByRole('alert')).toHaveTextContent('Enter a number from 0 to 240.');
    expect(screen.getByText('85\u2013169 hours a month')).toBeTruthy();
    expect(sessionStorage.getItem(TIME_SAVED_STORAGE_KEY)).toBeNull();
  });

  it('refuses a share above all of the work', async () => {
    const user = userEvent.setup();
    await renderSettled(withEstimates());

    // Pasted whole: typed a character at a time, '15' on the way to '150' is a valid share of its own.
    const input = screen.getByRole('spinbutton', { name: 'Share of Teams messages handed to Cowork, in percent' });
    await user.clear(input);
    await user.paste('150');

    expect(await screen.findByRole('alert')).toHaveTextContent('Enter a number from 0 to 100.');
    expect(sessionStorage.getItem(TIME_SAVED_STORAGE_KEY)).toBeNull();
  });

  it('states that observed users are excluded from the prospective workload forecast', async () => {
    await renderSettled(withEstimates({ coworkDetected: true, coworkUsers: 4, coworkInteractions: 120 }));

    expect(screen.getByText('85\u2013169 hours a month')).toBeTruthy();
    expect(
      screen.getByText('Only people with no Cowork use observed in this period are modelled, excluding known-disabled accounts. This does not establish lifetime non-use or lack of access.'),
    ).toBeTruthy();
    expect(screen.queryAllByText('Cowork tasks already running')).toHaveLength(0);
  });

  /**
   * The product never reads Microsoft's Cowork usage report: it has no Graph API (#692). Where the page
   * names it at all, it is as something the reader can check by hand in the Microsoft 365 admin centre,
   * never as a source of any figure shown.
   */
  it('names Microsoft\u2019s Cowork usage report only as something to check by hand in the admin centre', async () => {
    await renderSettled(withEstimates({ coworkDetected: true, coworkUsers: 4, coworkInteractions: 120 }));

    const mentions = screen.queryAllByText(/Cowork usage report/i);
    expect(mentions.length).toBeGreaterThan(0);
    for (const mention of mentions) {
      expect(mention.textContent).toMatch(/Microsoft 365 admin centre \(Copilot > Cowork > Usage\)/);
      expect(mention.textContent).toMatch(/This product does not import that report/);
    }
  });

  it('gives the pieces of work a person, for the reader to check by hand against a pilot', async () => {
    await renderSettled(withEstimates());

    // 1,692 pieces over the 40 people covered = 42 a month each.
    expect(
      screen.getByText(
        /^This model hands each person it covers 42 pieces of work a month\. Compare that with the Cowork tasks per person your pilot group ran over the last 28 days/,
      ),
    ).toBeTruthy();
    expect(screen.getByText(/^This model counts pieces of work, not Microsoft\u2019s Cowork tasks/)).toBeTruthy();
    // Nothing claims the product holds the tenant's own Cowork task counts (#692).
    expect(screen.queryAllByText(/^Your \d+ Cowork users? runs?/)).toHaveLength(0);
  });

  it('explains every default share as the judgement it is', async () => {
    await renderSettled(withEstimates());

    expect(screen.getByText('How much of each kind of work Cowork takes on')).toBeTruthy();
    expect(screen.getByText(/^25% of the meetings people organise - one in four\./)).toBeTruthy();
    expect(screen.getByText(/^5% of the emails they send - one in twenty\./)).toBeTruthy();
    expect(screen.getByText(/^1% of their Teams messages - one in a hundred\./)).toBeTruthy();
  });

  it('says no study has measured Cowork, and cites its nearest evidence as only that', async () => {
    await renderSettled(withEstimates());

    expect(
      screen.getByText(/^No published study has measured Cowork\u2019s time savings - alone, or on top of Microsoft 365 Copilot\./),
    ).toBeTruthy();
    expect(screen.getByText('Nearest published evidence - none of it measured Cowork')).toBeTruthy();
    const links = screen
      .getAllByRole('link', { hidden: true })
      .map((a) => a.getAttribute('href') ?? '')
      .filter((href) => href.startsWith('https://'));
    expect(links.length).toBeGreaterThanOrEqual(3);
    expect(screen.getAllByText('Vendor model').length).toBeGreaterThan(0);
    // The Copilot studies are the licence estimate's evidence, on the Licence opportunities tab.
    expect(screen.queryByText(/no statistically significant change in how long documents took/)).toBeNull();
  });

  it('says which of its figures the licence estimate shares', async () => {
    await renderSettled(withEstimates());

    expect(
      screen.getByText(/^The conservative share applies to every time-saved estimate - licensing, Cowork and the time already saved by seat holders/),
    ).toBeTruthy();
  });
});

describe('CoworkPanel headline actions', () => {
  const scrollIntoView = vi.fn();
  const originalScrollIntoView = Element.prototype.scrollIntoView;

  beforeEach(() => {
    fetchCowork.mockReset();
    fetchCowork.mockResolvedValue(page([row({})]));
    resetTimeSavedStore();
    resetTimeSavedCohortStore();
    scrollIntoView.mockReset();
    // jsdom implements no scrolling, so the call is recorded rather than performed.
    Element.prototype.scrollIntoView = scrollIntoView;
  });

  afterEach(() => {
    Element.prototype.scrollIntoView = originalScrollIntoView;
  });

  /**
   * The defect this guards. The tab opens on the Time saved section, so "Adjust the assumptions"
   * re-selected the section already showing - and with the table below the headline, nothing on
   * screen changed and the button read as broken.
   */
  it('takes the reader to the figures even when the Time saved section is already open', async () => {
    const user = userEvent.setup();
    await renderSettled(withEstimates());
    expect(screen.getByRole('tab', { name: /Time saved/, selected: true })).toBeTruthy();

    await user.click(screen.getByRole('button', { name: 'Adjust the assumptions' }));

    expect(scrollIntoView).toHaveBeenCalled();
    expect(screen.getByRole('spinbutton', { name: 'Share of meetings organised handed to Cowork, in percent' })).toHaveFocus();
  });

  it('opens the Time saved section from any other section to do it', async () => {
    const user = userEvent.setup();
    await renderSettled(withEstimates());
    await openSection(user, /^People$/);
    expect(screen.queryByRole('spinbutton', { name: 'Share of meetings organised handed to Cowork, in percent' })).toBeNull();

    await user.click(screen.getByRole('button', { name: 'Adjust the assumptions' }));

    expect(screen.getByRole('tab', { name: /Time saved/, selected: true })).toBeTruthy();
    expect(screen.getByRole('spinbutton', { name: 'Share of meetings organised handed to Cowork, in percent' })).toHaveFocus();
  });

  it('opens ready non-users, not the entire policy list, from the headline', async () => {
    const user = userEvent.setup();
    await renderSettled(withEstimates());
    await waitFor(() => expect(fetchCowork).toHaveBeenCalled());
    fetchCowork.mockClear();

    await user.click(screen.getByRole('button', { name: 'See the 40 ready candidates' }));

    expect(screen.getByRole('tab', { name: /^People$/, selected: true })).toBeTruthy();
    expect(scrollIntoView).toHaveBeenCalled();
    await waitFor(() => expect(fetchCowork).toHaveBeenCalled());
    expect(fetchCowork.mock.calls.at(-1)![1]).toMatchObject({ recommendedOnly: true, tiers: ['primeCandidate'], coworkUsersOnly: false });
  });

  it('opens every seat holder, with the list\u2019s filters lifted, when the headline models them all', async () => {
    const user = userEvent.setup();
    await renderSettled(withEstimates());
    await user.click(screen.getByRole('radio', { name: 'All eligible non-users (400)' }));
    await waitFor(() => expect(fetchCowork).toHaveBeenCalled());
    fetchCowork.mockClear();

    await user.click(screen.getByRole('button', { name: 'See all 400 eligible non-users' }));

    expect(screen.getByRole('tab', { name: /^People$/, selected: true })).toBeTruthy();
    expect(scrollIntoView).toHaveBeenCalled();
    await waitFor(() => expect(fetchCowork).toHaveBeenCalled());
    const filters = fetchCowork.mock.calls.at(-1)![1] as { recommendedOnly: boolean; coworkUsersOnly: boolean; tiers: string[] };
    expect(filters.recommendedOnly).toBe(false);
    expect(filters.coworkUsersOnly).toBe(false);
    expect(filters.tiers).toEqual([]);
    expect(fetchCowork.mock.calls.at(-1)![1]).toMatchObject({ prospectiveOnly: true });
  });
});

describe('CoworkPanel without See PII', () => {
  beforeEach(() => {
    fetchCowork.mockReset();
    fetchCowork.mockResolvedValue(page([row({})]));
    resetTimeSavedStore();
  });

  it('keeps the estimate, readiness and rollout, but never asks for or shows the people', async () => {
    const user = userEvent.setup();
    const s = withEstimates();
    renderWithProvider(<CoworkPanel windowDays={28} summary={s} options={s.options} canSeePii={false} />);

    // The headline still leads - it is modelled from totals - but offers no list to open.
    expect(screen.getByRole('tab', { name: /Time saved/, selected: true })).toBeTruthy();
    expect(screen.queryByRole('button', { name: 'See the 40 ready candidates' })).toBeNull();

    const readiness = await openSection(user, /Readiness/);
    expect(within(readiness).getByText('Established')).toBeTruthy();

    const people = await openSection(user, /^People$/);
    expect(within(people).getByText('Individual details are hidden')).toBeTruthy();
    expect(within(people).queryByText('aisha.rahman@contoso.com')).toBeNull();
    expect(fetchCowork).not.toHaveBeenCalled();
  });
});

describe('CoworkPanel language switch', () => {
  // Loaded outside the test's five seconds: under a full parallel run the Spanish chunk alone can take seconds.
  beforeAll(async () => { await loadCatalog('es'); });

  beforeEach(() => {
    fetchCowork.mockReset();
    fetchCowork.mockResolvedValue(page([row({})]));
    resetTimeSavedStore();
    resetTimeSavedCohortStore();
  });

  it('keeps the people list and its search when the reader switches language, without asking again', async () => {
    const user = userEvent.setup();
    renderWithProvider(
      <>
        <LanguageSwitcher />
        <CoworkPanel windowDays={28} summary={summary()} options={OPTIONS} />
      </>,
    );
    const people = await openSection(user, /^People$/);
    await user.type(within(people).getByRole('textbox', { name: 'Search Cowork candidates' }), 'contoso{Enter}');
    await waitFor(() => expect(fetchCowork.mock.calls.at(-1)![1]).toMatchObject({ search: 'contoso' }));
    const requests = fetchCowork.mock.calls.length;

    await user.click(screen.getByRole('button', { name: /Language: English/ }));
    await user.click(await screen.findByRole('menuitemradio', { name: 'Espa\u00f1ol' }, { timeout: 5000 }));

    expect(await screen.findByRole('tab', { name: /^Personas$/, selected: true }, { timeout: 5000 })).toBeVisible();
    expect(screen.getByRole('combobox', { name: 'Mostrar' })).toHaveValue('recommended');
    expect(screen.getByText(/Es una lista sugerida para la directiva/)).toBeVisible();
    expect(screen.getByRole('textbox', { name: 'Buscar candidatos para Cowork' })).toHaveValue('contoso');
    expect(fetchCowork).toHaveBeenCalledTimes(requests);
  });
});

describe('CoworkPanel page-wide scope', () => {
  // The page-wide user filter - here an email domain, the condition the old domain drop-down used
  // to set - in the wire form the page hands every panel.
  const FABRIKAM = '[{"d":"emailDomain","v":["fabrikam.com"]}]';

  beforeEach(() => {
    fetchCowork.mockReset();
    fetchCowork.mockResolvedValue(page([]));
  });

  it('asks the server for the people the page is narrowed to', async () => {
    renderWithProvider(
      <CoworkPanel
        windowDays={28}
        summary={summary({})}
        options={summary({}).options}
        userFilter={FABRIKAM}
      />,
    );

    await waitFor(() => expect(fetchCowork).toHaveBeenCalled());

    const call = fetchCowork.mock.calls[0];
    expect(call[0]).toBe(28);
    expect((call[1] as { userFilter: string }).userFilter).toBe(FABRIKAM);
  });

  it('keeps the page-wide filter when the panel filters are cleared', async () => {
    // The page-wide filter is not one of this panel's filters - it is the population the whole
    // report is describing. Clearing it here would silently widen the list (and the spending-policy
    // CSV built from the same state) back to the whole tenant while the page still named one
    // organisation.
    const user = userEvent.setup();

    renderWithProvider(
      <CoworkPanel
        windowDays={28}
        summary={summary({})}
        options={summary({}).options}
        userFilter={FABRIKAM}
      />,
    );

    await screen.findByText('No Copilot seat holders match these filters.');
    await user.click(screen.getByRole('tab', { name: /^People$/ }));
    fetchCowork.mockClear();

    await user.click(screen.getByRole('button', { name: 'Show all Copilot seat holders' }));

    await waitFor(() => expect(fetchCowork).toHaveBeenCalled());
    for (const call of fetchCowork.mock.calls) {
      expect((call[1] as { userFilter: string }).userFilter).toBe(FABRIKAM);
    }
    expect(fetchCowork.mock.calls.at(-1)![1]).toMatchObject({
      tiers: [], recommendedOnly: false, coworkUsersOnly: false, search: '',
    });
  });
});

/**
 * The people list on paper.
 *
 * A printed page cannot be clicked, so three things the screen does with controls have to be done
 * before the printout exists: every row of the list is on it rather than one page of fifty, each
 * row's full assessment is on it when the reader asked for it with "Expand all", and the filter bar
 * - which is not printed - is replaced by a line saying what it was set to.
 */
// Rendering a hundred-odd rows through Fluent in jsdom takes seconds, not milliseconds, and a CI
// runner is slower still - so these carry a longer timeout than the suite's default.
describe('CoworkPanel printing', { timeout: 30000 }, () => {
  const upn = (id: number) => `demo.user${String(id).padStart(7, '0')}@contoso.example`;

  /** A server holding `total` seat holders, paging and clamping exactly as the API does. */
  function serve(total: number) {
    fetchCowork.mockImplementation(async (_windowDays: number, _filters: unknown, skip: number, take: number) => {
      const count = Math.max(0, Math.min(take, 500, total - skip));
      return {
        total,
        skip,
        take,
        warnings: [],
        rows: Array.from({ length: count }, (_, i) => row({ userId: skip + i + 1, userPrincipalName: upn(skip + i + 1) })),
      };
    });
  }

  const listed = (people: HTMLElement) => within(people).queryAllByText(/^demo\.user\d+@contoso\.example$/).length;

  async function openPeople(total: number) {
    serve(total);
    const user = userEvent.setup();
    render(summary());
    const people = await openSection(user, /^People$/);
    await waitFor(() => expect(listed(people)).toBe(Math.min(total, 50)));
    return { user, people };
  }

  /** What the browser would have captured: the document as it stood when window.print ran. */
  function capturePrint(people: HTMLElement) {
    const captured = { rows: -1, details: -1, footer: '' };
    vi.spyOn(window, 'print').mockImplementation(() => {
      captured.rows = listed(people);
      captured.details = within(people).queryAllByText('Justification').length;
      captured.footer = within(people).getByText(/^Showing /).textContent ?? '';
    });
    return captured;
  }

  beforeEach(() => {
    fetchCowork.mockReset();
    resetTimeSavedStore();
    resetPrintPreparation();
  });

  afterEach(() => {
    vi.restoreAllMocks();
    resetPrintPreparation();
  });

  it('prints the same customised prospective cohort and assumptions as the screen, never the legacy policy forecast', async () => {
    resetTimeSavedCohortStore();
    fetchCowork.mockResolvedValue(page([]));
    const user = userEvent.setup();
    await renderSettled(withEstimates());
    await user.click(screen.getByRole('radio', { name: 'All eligible non-users (400)' }));
    const input = screen.getByRole('spinbutton', { name: 'Minutes saved on each email Cowork sends' });
    await user.clear(input);
    await user.type(input, '12');
    let printed = '';
    vi.spyOn(window, 'print').mockImplementation(() => {
      printed = screen.getByRole('region', { name: '1,327\u20132,653 hours a month' }).textContent ?? '';
    });
    await act(async () => { await expect(requestPrint()).resolves.toEqual({ kind: 'printed' }); });
    expect(printed).toContain('if all 400 eligible seat holders with no observed Cowork use adopted it');
    expect(printed).toContain('Using your figures');
    expect(printed).toContain('Reporting window');
    expect(printed).not.toContain('440 eligible');
    expect(screen.getByRole('region', { name: '1,327\u20132,653 hours a month' })).toBeTruthy();
  });

  it('prints every seat holder rather than the page on screen, then returns to that page', async () => {
    const { people } = await openPeople(120);
    const printed = capturePrint(people);

    await act(async () => {
      await expect(requestPrint()).resolves.toEqual({ kind: 'printed' });
    });

    expect(printed.rows).toBe(120);
    expect(printed.footer).toBe('Showing 1-120 of 120 seat holders');
    expect(listed(people)).toBe(50);
    // Loaded with the list's own filters and sort, so the printout is the list on screen - all of it.
    const last = fetchCowork.mock.calls.at(-1)!;
    expect([last[2], last[3]]).toEqual([0, 120]);
    expect(last[1]).toBe(fetchCowork.mock.calls[0][1]);
  });

  it('prints every row open when every row was expanded - including the ones on later pages', async () => {
    // Sixty rows: one full page of fifty on screen, and ten more that only the printout loads.
    const { user, people } = await openPeople(60);
    await user.click(within(people).getByRole('button', { name: 'Expand all' }));
    expect(within(people).getAllByText('Justification')).toHaveLength(50);

    const printed = capturePrint(people);
    await act(async () => {
      await requestPrint();
    });

    expect(printed.details).toBe(60);
  });

  it('prints rows collapsed unless the reader opened them', async () => {
    const { people } = await openPeople(120);
    const printed = capturePrint(people);

    await act(async () => {
      await requestPrint();
    });

    expect(printed.details).toBe(0);
  });

  it('keeps expand-all when the page is turned', async () => {
    const { user, people } = await openPeople(60);
    await user.click(within(people).getByRole('button', { name: 'Expand all' }));

    await user.click(within(people).getByRole('button', { name: 'Next' }));
    await waitFor(() => expect(within(people).getByText(upn(51))).toBeTruthy());

    expect(within(people).getAllByText('Justification')).toHaveLength(10);
    expect(within(people).getByRole('button', { name: 'Collapse all' })).toBeTruthy();
  });

  it('prints the first seat holders of a list too long to print in full, and says so', async () => {
    const { people } = await openPeople(PRINT_ROW_LIMIT + 1);
    const printed = { rows: -1, footer: '', warned: false };
    vi.spyOn(window, 'print').mockImplementation(() => {
      printed.rows = listed(people);
      printed.footer = within(people).getByText(/^Showing /).textContent ?? '';
      printed.warned = within(people).queryByText(/^Only the first .* rows are printed/) !== null;
    });

    await act(async () => {
      await expect(requestPrint()).resolves.toMatchObject({ kind: 'printed', truncated: { rows: PRINT_ROW_LIMIT + 1 } });
    });

    expect(printed).toEqual({
      rows: PRINT_ROW_LIMIT,
      footer: `Showing 1-${PRINT_ROW_LIMIT.toLocaleString('en')} of ${(PRINT_ROW_LIMIT + 1).toLocaleString('en')} seat holders`,
      warned: true,
    });
    expect(listed(people)).toBe(50);
  });

  it('does not hold up a print of another section, however long the list', async () => {
    // The tab opens on the time-saved section. The list is not on that printout, so it must not
    // be loaded for it.
    serve(PRINT_ROW_LIMIT * 5);
    render(summary());
    await waitFor(() => expect(fetchCowork).toHaveBeenCalled());
    const calls = fetchCowork.mock.calls.length;
    vi.spyOn(window, 'print').mockImplementation(() => {});

    await expect(requestPrint()).resolves.toEqual({ kind: 'printed' });
    expect(fetchCowork.mock.calls.length).toBe(calls);
  });

  it('keeps the filter bar, the pager and every expander off paper', async () => {
    const { people } = await openPeople(120);
    const onPaper = (element: Element) => element.closest('[data-print="hide"]') === null;

    for (const control of within(people).getAllByRole('combobox')) expect(onPaper(control)).toBe(false);
    expect(within(people).queryAllByRole('checkbox')).toHaveLength(0);
    for (const name of ['Search', 'Expand all', 'Refresh', 'Previous', 'Next']) {
      expect(onPaper(within(people).getByRole('button', { name }))).toBe(false);
    }
    expect(onPaper(within(people).getByText('Export CSV'))).toBe(false);
    for (const expander of within(people).getAllByRole('button', { name: /Show the full assessment/ })) {
      expect(onPaper(expander)).toBe(false);
    }
    // The count stays: a printout should still say how many people it lists.
    expect(onPaper(within(people).getByText(/^Showing 1-50 of 120/))).toBe(true);
  });

  it('prints what the filter bar was set to, in its place', async () => {
    const { user, people } = await openPeople(3);
    const printedFilters = () => people.querySelector('[data-print="only"]')?.textContent;

    expect(printedFilters()).toBe(
      'Filters: Show: Recommended for the policy \u00b7 Sorted by: Most coordination load',
    );

    await user.selectOptions(
      within(people).getByRole('combobox', { name: 'Show' }),
      'usingCowork',
    );
    await user.type(within(people).getByRole('textbox', { name: 'Search Cowork candidates' }), 'finance{Enter}');

    await waitFor(() =>
      expect(printedFilters()).toBe(
        'Filters: Search: \u201cfinance\u201d \u00b7 Show: Recommended - already using Cowork'
          + ' \u00b7 Sorted by: Most coordination load',
      ),
    );
  });

  it('says on paper when only the page on screen was printed', async () => {
    // A print from the browser's own menu cannot wait for the rest of the list to load, so it
    // carries the fifty rows on screen - and must not pass them off as the whole list.
    const { people } = await openPeople(120);

    const note = [...people.querySelectorAll('[data-print="only"]')].find((n) =>
      n.textContent?.includes('only the rows that were on screen'),
    );
    expect(note).toBeTruthy();
  });
});
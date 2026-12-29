import { describe, it, expect, vi, beforeEach } from 'vitest';
import { screen, waitFor, fireEvent } from '@testing-library/react';
import { renderWithProvider } from '../test/renderWithProvider';
import { loadCatalog } from '../i18n';
import type {
  CopilotAdoptionAvailability,
  CopilotAdoptionOptions,
  CopilotAdoptionSummary,
} from '../types/copilotAdoption';

const fetchAdoptionAvailability = vi.fn();
const fetchAdoptionSummary = vi.fn();
const fetchAdoptionFilters = vi.fn();
const fetchAdoptionSql = vi.fn();

vi.mock('../api/copilotAdoptionApi', () => ({
  fetchAdoptionAvailability: (...args: unknown[]) => fetchAdoptionAvailability(...args),
  fetchAdoptionSummary: (...args: unknown[]) => fetchAdoptionSummary(...args),
  fetchAdoptionFilters: (...args: unknown[]) => fetchAdoptionFilters(...args),
  fetchAdoptionSql: (...args: unknown[]) => fetchAdoptionSql(...args),
  workbookExportUrl: () => '/api/CopilotAdoption/export?windowDays=28',
}));

const { default: CopilotAdoptionPage } = await import('./CopilotAdoptionPage');

const OPTIONS: CopilotAdoptionOptions = {
  windowDays: 28,
  activationWindowDays: 28,
  historyDays: 365,
  workingDaysPerWeek: 5,
  frequencyTargetRatio: 0.6,
  depthTargetInteractionsPerActiveDay: 5,
  depthMinActiveDays: 2,
  breadthTargetApps: 3,
  frequencyWeight: 40,
  depthWeight: 35,
  breadthWeight: 25,
  championScore: 75,
  establishedScore: 50,
  developingScore: 25,
  habitBucketNormalisationDays: 28,
  habitModerateMinDays: 4,
  habitFrequentMinDays: 8,
  habitDailyMinDays: 16,
  agentReviewInactiveDays: 30,
  agentRetireInactiveDays: 60,
  agentNewDays: 14,
  reclaimGraceDays: 14,
  agentMinUsers: 3,
  agentHistoryDays: 120,
  opportunityUnlicensedCopilotWeight: 40,
  opportunityCollaborationWeight: 25,
  opportunityEmailWeight: 20,
  opportunityDocumentWeight: 15,
  opportunityCopilotTarget: 20,
  opportunityCopilotTargetBasisDays: 28,
  opportunityCollaborationTarget: 30,
  opportunityEmailTarget: 40,
  opportunityDocumentTarget: 20,
  opportunityRecommendScore: 60,
  opportunityProvenDemandMinActiveDays: 3,
  coworkCollaborationWeight: 20,
  coworkMeetingWeight: 35,
  coworkEmailWeight: 25,
  coworkDocumentWeight: 20,
  coworkCollaborationTarget: 50,
  coworkMeetingTarget: 5,
  coworkEmailTarget: 80,
  coworkDocumentTarget: 30,
  coworkLoadMinScore: 50,
  coworkFluencyMinScore: 50,
  coworkRegularMinActiveDays: 3,
  coworkAgentFamiliarityUplift: 10,
  copilotMinutesSavedPerMeeting: 10,
  copilotMinutesSavedPerMailThread: 5,
  copilotMinutesSavedPerDocument: 15,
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
  usageReportLagDays: 3,
  topSegments: 10,
  minSeatsPerSegment: 5,
  accountabilityDimension: 'directManager',
  maxLicensedUsersScored: 50000,
  maxOpportunityCandidates: 50000,
  maxAgents: 1000,
  maxUnlicensedUsersScored: 50000,
  maxCoworkUsersScored: 50000,
};

function incompleteSummary(): CopilotAdoptionSummary {
  return {
    generatedUtc: '2026-01-01T00:00:00Z',
    windowDays: 28,
    fromUtc: '2025-12-04T00:00:00Z',
    toUtc: '2026-01-01T00:00:00Z',
    dataSources: {
      auditAvailable: false,
      copilotUsageReportAvailable: false,
      m365UsageReportsAvailable: false,
      userMetadataAvailable: false,
      copilotUsageReportDate: null,
      copilotUsageReportPeriodDays: 0,
      m365UsageReportDate: null,
      copilotUsageReportObfuscated: false,
    },
    seatLicenceTypes: [],
    licensedUsers: 0,
    scoredUsers: 0,
    activeUsers: 0,
    neverUsedUsers: 0,
    dormantUsers: 0,
    adoptionRatePct: 0,
    habitualUsers: 0,
    habitRatePct: 0,
    reclaimableSeats: 0,
    disabledLicensedUsers: 0,
    reclaimCertainSeats: 0,
    reclaimProbableSeats: 0,
    reclaimReviewSeats: 0,
    reclaimExcludedUsers: 0,
    expiredReclaimExclusions: 0,
    tooNewToJudgeUsers: 0,
    reclaimCaveat: null,
    reclaimSeatsHeldBackForWindowMismatch: 0,
    reclaimSeatsHeldBackForReview: 0,
    reclaimSeatsNoLongerHeld: 0,
    reclaimSeatsFromActiveBands: 0,
    usageReportSourcedUsers: 0,
    usageReportSourcedUserPct: 0,
    usageReportWindowMismatch: false,
    averageAdoptionScore: 0,
    medianAdoptionScore: 0,
    totalInteractions: 0,
    coworkUsers: 0,
    coworkAdoptionPct: 0,
    coworkInteractions: 0,
    coworkDetected: false,
    coworkReadinessAvailable: false,
    coworkReadinessWithheld: false,
    coworkScoredUsers: 0,
    coworkEstablishedUsers: 0,
    coworkTriallingUsers: 0,
    coworkPrimeCandidates: 0,
    coworkBuildFluencyFirst: 0,
    coworkRecommendedForPolicy: 0,
    coworkAverageCoordinationLoad: 0,
    coworkAverageFluency: 0,
    coworkTiers: [],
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
      isModelled: false,
      cohortUsers: 0,
      activities: [],
      projectedCoworkTasks: 0,
      hoursPerMonthLow: 0,
      hoursPerMonthHigh: 0,
      assumptions: [],
    },
    unlicensedActiveUsers: 0,
    recommendedForLicence: 0,
    funnel: [],
    bandBreakdown: [],
    habitBuckets: [],
    intensityByDepartment: [],
    actionPlan: [],
    adoptionByDepartment: [],
    adoptionByCountry: [],
    accountabilityDimension: null,
    accountabilityDimensionLabel: null,
    accountabilityRollup: [],
    usageByApp: [],
    opportunityByDepartment: [],
    weeklyTrend: [],
    weeklyVolumeTrend: [],
    scoreProfiles: [],
    concentration: [],
    combinedByDepartment: [],
    topResourceTypes: [],
    agents: {
      historyDays: 120,
      activeAgents: 0,
      knownAgents: 0,
      customAgents: 0,
      agentUsers: 0,
      licensedAgentUsers: 0,
      agentInteractions: 0,
      interactionsPerAgentUser: 0,
      mostPopularAgent: null,
      mostVersatileAgent: null,
      healthBreakdown: [],
      usageByDepartment: [],
      usageByAgent: [],
      agents: [],
    },
    unlicensed: {
      activeUsers: 0,
      interactions: 0,
      interactionsPerUserPerMonth: 0,
      agentUsers: 0,
      habitBuckets: [],
      usageByApp: [],
      usageByDepartment: [],
      truncated: false,
    },
    options: OPTIONS,
    warnings: ['Copilot adoption figures are incomplete because licence types could not be loaded.'],
    figuresIncomplete: true,
    incompleteReasons: ['licence types'],
  } as unknown as CopilotAdoptionSummary;
}

describe('CopilotAdoptionPage accountability roll-up', () => {
  beforeEach(() => {
    fetchAdoptionAvailability.mockReset();
    fetchAdoptionSummary.mockReset();
    fetchAdoptionFilters.mockReset();
    fetchAdoptionSql.mockReset();

    fetchAdoptionAvailability.mockResolvedValue({
      available: true,
      copilotAuditImportEnabled: false,
      copilotUsageReportImportEnabled: false,
      userMetadataImportEnabled: false,
      m365UsageReportImportEnabled: false,
      messages: [],
    } as CopilotAdoptionAvailability);
    fetchAdoptionSummary.mockResolvedValue(incompleteSummary());
    fetchAdoptionFilters.mockResolvedValue(null);
    fetchAdoptionSql.mockResolvedValue(null);
  });

  it('renders incomplete figures without accountability metadata', async () => {
    renderWithProvider(<CopilotAdoptionPage />);

    // The roll-up is analyst detail, so it lives in the Analyst view after the executive/analyst
    // split. The regression this guards is that the page renders at all when the licence-types
    // query failed and the accountability metadata is therefore absent.
    fireEvent.click(await screen.findByRole('tab', { name: 'Analyst view' }));

    await waitFor(() => expect(screen.getByText('Accountability roll-up')).toBeInTheDocument());

    expect(screen.getAllByText(/figures are incomplete/i).length).toBeGreaterThan(0);
    expect(screen.getByText(/Aggregate-only view by direct manager/i)).toBeInTheDocument();
  });

  it('renders the accountability dimension and empty group label in Spanish', async () => {
    await loadCatalog('es');
    const summary = incompleteSummary();
    summary.figuresIncomplete = false;
    summary.warnings = [];
    summary.incompleteReasons = [];
    summary.licensedUsers = 5;
    summary.scoredUsers = 5;
    summary.accountabilityDimension = 'department';
    summary.accountabilityDimensionLabel = 'Department';
    summary.options = { ...summary.options, accountabilityDimension: 'department' };
    summary.accountabilityRollup = [{
      segment: '(no department)',
      emptySegmentKey: 'noDepartment',
      licensedUsers: 5,
      activeUsers: 0,
      habitualUsers: 0,
      neverUsedUsers: 5,
      adoptionRatePct: 0,
      averageAdoptionScore: 0,
      reclaimableSeats: 5,
      reclaimCertainSeats: 0,
      reclaimProbableSeats: 5,
      reclaimReviewSeats: 0,
      reclaimExcludedUsers: 0,
      reclaimUsers: 5,
      reengageUsers: 0,
      coachUsers: 0,
      broadenUsers: 0,
      growUsers: 0,
      sustainUsers: 0,
      advocateUsers: 0,
      reviewUsers: 0,
      excludedUsers: 0,
      opportunityUsers: 5,
    }];
    fetchAdoptionSummary.mockResolvedValue(summary);

    renderWithProvider(<CopilotAdoptionPage />, { language: 'es' });
    fireEvent.click(await screen.findByRole('tab', { name: 'Vista de analista' }));

    await waitFor(() => expect(screen.getByText('Resumen de responsabilidad')).toBeInTheDocument());
    expect(screen.getByText(/Vista solo agregada por departamento/)).toBeInTheDocument();
    expect(screen.getByRole('columnheader', { name: 'Departamento' })).toBeInTheDocument();
    expect(screen.getByText('(sin departamento)')).toBeInTheDocument();
    expect(screen.queryByText('Department')).not.toBeInTheDocument();
    expect(screen.queryByText('(no department)')).not.toBeInTheDocument();
  });
});

describe('CopilotAdoptionPage without See PII', () => {
  beforeEach(() => {
    fetchAdoptionAvailability.mockReset();
    fetchAdoptionSummary.mockReset();
    fetchAdoptionFilters.mockReset();
    fetchAdoptionSql.mockReset();

    fetchAdoptionAvailability.mockResolvedValue({
      available: true,
      copilotAuditImportEnabled: false,
      copilotUsageReportImportEnabled: false,
      userMetadataImportEnabled: false,
      m365UsageReportImportEnabled: false,
      messages: [],
    } as CopilotAdoptionAvailability);
    fetchAdoptionFilters.mockResolvedValue(null);
    fetchAdoptionSql.mockResolvedValue(null);
  });

  function managerRollup(): CopilotAdoptionSummary {
    const summary = incompleteSummary();
    summary.figuresIncomplete = false;
    summary.warnings = [];
    summary.incompleteReasons = [];
    summary.licensedUsers = 6;
    summary.scoredUsers = 6;
    summary.accountabilityDimension = 'directManager';
    summary.accountabilityDimensionLabel = 'Direct manager';
    summary.accountabilityRollup = [{
      segment: 'manager@contoso.com',
      emptySegmentKey: null,
      licensedUsers: 6,
      activeUsers: 3,
      habitualUsers: 1,
      neverUsedUsers: 3,
      adoptionRatePct: 50,
      averageAdoptionScore: 30,
      reclaimableSeats: 1,
      reclaimCertainSeats: 0,
      reclaimProbableSeats: 1,
      reclaimReviewSeats: 0,
      reclaimExcludedUsers: 0,
      reclaimUsers: 1,
      reengageUsers: 1,
      coachUsers: 1,
      broadenUsers: 0,
      growUsers: 0,
      sustainUsers: 0,
      advocateUsers: 0,
      reviewUsers: 0,
      excludedUsers: 0,
      opportunityUsers: 3,
    }];
    return summary;
  }

  it('offers no licensed-user list, but keeps the tabs whose aggregates it can still show', async () => {
    fetchAdoptionSummary.mockResolvedValue(managerRollup());
    renderWithProvider(<CopilotAdoptionPage />, { access: { administration: false, seePii: false } });

    expect(await screen.findByRole('tab', { name: 'Analyst view' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Add filter' })).not.toBeInTheDocument();
    expect(screen.queryByRole('tab', { name: 'Licensed users' })).not.toBeInTheDocument();
    expect(screen.getByRole('tab', { name: 'Cowork' })).toBeInTheDocument();
    expect(screen.getByRole('tab', { name: 'Licence opportunities' })).toBeInTheDocument();
  });

  it('replaces a roll-up of named managers with the note, rather than an empty table', async () => {
    fetchAdoptionSummary.mockResolvedValue(managerRollup());
    renderWithProvider(<CopilotAdoptionPage />, { access: { administration: false, seePii: false } });

    fireEvent.click(await screen.findByRole('tab', { name: 'Analyst view' }));

    await waitFor(() => expect(screen.getByText('Accountability roll-up')).toBeInTheDocument());
    expect(screen.getByText('Individual details are hidden')).toBeInTheDocument();
    expect(screen.queryByText('manager@contoso.com')).not.toBeInTheDocument();
  });

  it('keeps the headcounts but never turns a withheld habit or action into a zero', async () => {
    const summary = managerRollup();
    summary.accountabilityDimension = 'department';
    summary.accountabilityDimensionLabel = 'Department';
    Object.assign(summary.accountabilityRollup[0], {
      segment: 'Contoso Sales', habitualUsers: null, reclaimableSeats: null, opportunityUsers: null,
    });
    fetchAdoptionSummary.mockResolvedValue(summary);
    renderWithProvider(<CopilotAdoptionPage />, { access: { administration: false, seePii: false } });
    fireEvent.click(await screen.findByRole('tab', { name: 'Analyst view' }));

    const cells = (await screen.findByText('Contoso Sales')).closest('tr')!.cells;
    expect(cells[1].textContent).toBe('6');
    expect(Array.from(cells).slice(-3).map(cell => cell.textContent)).toEqual(['—', '—', '—']);
  });

  it('shows the same roll-up to a reader who holds See PII', async () => {
    fetchAdoptionSummary.mockResolvedValue(managerRollup());
    renderWithProvider(<CopilotAdoptionPage />, { access: { administration: false, seePii: true } });

    fireEvent.click(await screen.findByRole('tab', { name: 'Analyst view' }));

    expect(await screen.findByText('manager@contoso.com')).toBeInTheDocument();
    expect(screen.getByRole('tab', { name: 'Licensed users' })).toBeInTheDocument();
  });

  it('tells a reader who holds See PII that a past period names no managers, rather than calling every group too small', async () => {
    // The server withholds the roll-up by manager from every reader for a period that does not end today.
    const summary = managerRollup();
    summary.accountabilityRollup = [];
    summary.options = {
      ...summary.options,
      usesExplicitDates: true,
      fromUtc: '2026-07-01T00:00:00Z',
      toUtc: '2026-09-30T00:00:00Z',
      toExclusiveUtc: '2026-10-01T00:00:00Z',
    };
    fetchAdoptionSummary.mockResolvedValue(summary);
    renderWithProvider(<CopilotAdoptionPage />, { access: { administration: false, seePii: true } });

    fireEvent.click(await screen.findByRole('tab', { name: 'Analyst view' }));

    expect(await screen.findByText(/^This period does not end today, so the roll-up by manager is not shown/)).toBeInTheDocument();
    expect(screen.queryByText('Not enough licensed users in any accountable group to break down reliably.')).not.toBeInTheDocument();
  });
});

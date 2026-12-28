import type {
  AgentOrigin,
  AgentUsageRow,
  CopilotAdoptionAvailability,
  CopilotAdoptionOptions,
  CopilotAdoptionWarningDetail,
  CoworkReadinessRow,
  CoworkTier,
  LicenceOpportunityRow,
  LicensedUserAdoptionRow,
} from '../../types/copilotAdoption';
import { AdoptionBand, AgentHealth } from '../../types/copilotAdoption';
import { formatCount } from '../shared/KpiGrid';
import { reportQueryFailureText } from '../shared/reportQueryFailure';
import { serverPlaceholderText } from '../shared/serverPlaceholder';
import { activeLocale, EN_CATALOG, formatDateParts, formatNumber, parseApiDate, plural, type TFunction, type TranslationKey, type TranslationValues } from '../../i18n';

function catalogText(t: TFunction, key: TranslationKey, fallback: string, values?: TranslationValues): string {
  if (activeLocale().startsWith('en')) return fallback;
  const translated = t(key, values);
  return translated === key ? fallback : translated;
}

export const COPILOT_ADOPTION_WARNING_KEYS = {
  NoLicenceInformation: 'noLicenceInformation',
  NoCopilotLicences: 'noCopilotLicences',
  CopilotBackfillPending: 'copilotBackfillPending',
  CopilotUsageReportConcealed: 'copilotUsageReportConcealed',
  NoCopilotData: 'noCopilotData',
  AuditMissingUsingUsageReport: 'auditMissingUsingUsageReport',
  AgentInventoryCapped: 'agentInventoryCapped',
  AgentReachTooLarge: 'agentReachTooLarge',
  UnlicensedUsageCapped: 'unlicensedUsageCapped',
  LicensedUserDetailCapped: 'licensedUserDetailCapped',
  LicensedUsersSubset: 'licensedUsersSubset',
  ScopedLicensedUsersNotAnalysed: 'scopedLicensedUsersNotAnalysed',
  LicenceOpportunitiesNoSources: 'licenceOpportunitiesNoSources',
  LicenceCandidatesAuditOnly: 'licenceCandidatesAuditOnly',
  CoworkReadinessNoSources: 'coworkReadinessNoSources',
  CoworkM365UsageMissing: 'coworkM365UsageMissing',
  WorkloadCoverageUnverified: 'workloadCoverageUnverified',
  CoworkAuditMissing: 'coworkAuditMissing',
  UsageReportSourcedUsers: 'usageReportSourcedUsers',
  UsageReportWindowMismatch: 'usageReportWindowMismatch',
  LicenceHistoryUnavailableForRange: 'licenceHistoryUnavailableForRange',
  LicenceHistoryPartialForRange: 'licenceHistoryPartialForRange',
  PastRangeNamedListsHidden: 'pastRangeNamedListsHidden',
  CurrentOrgDataForPastRange: 'currentOrgDataForPastRange',
  AgentInventoryAsOfNow: 'agentInventoryAsOfNow',
  AgentPeriodFiguresUnavailable: 'agentPeriodFiguresUnavailable',
  CoworkEligibilityUnknown: 'coworkEligibilityUnknown',
  PurchasedSeatsUnknown: 'purchasedSeatsUnknown',
  SkuSeatMismatch: 'skuSeatMismatch',
  CoworkFluencyMissingAll: 'coworkFluencyMissingAll',
  CoworkFluencyPartial: 'coworkFluencyPartial',
  CoworkSliceNotAssessed: 'coworkSliceNotAssessed',
  CoworkReadinessCapped: 'coworkReadinessCapped',
  CoworkSliceBeyondLicensedCap: 'coworkSliceBeyondLicensedCap',
  CouldNotLoad: 'couldNotLoad',
} as const;

const COWORK_WARNING_KEYS = new Set<string>([
  COPILOT_ADOPTION_WARNING_KEYS.WorkloadCoverageUnverified,
  COPILOT_ADOPTION_WARNING_KEYS.CoworkReadinessNoSources,
  COPILOT_ADOPTION_WARNING_KEYS.CoworkM365UsageMissing,
  COPILOT_ADOPTION_WARNING_KEYS.CoworkAuditMissing,
  COPILOT_ADOPTION_WARNING_KEYS.CoworkEligibilityUnknown,
  COPILOT_ADOPTION_WARNING_KEYS.CoworkFluencyMissingAll,
  COPILOT_ADOPTION_WARNING_KEYS.CoworkFluencyPartial,
  COPILOT_ADOPTION_WARNING_KEYS.CoworkSliceNotAssessed,
  COPILOT_ADOPTION_WARNING_KEYS.CoworkReadinessCapped,
  COPILOT_ADOPTION_WARNING_KEYS.CoworkSliceBeyondLicensedCap,
]);

const OPPORTUNITY_WARNING_KEYS = new Set<string>([
  COPILOT_ADOPTION_WARNING_KEYS.WorkloadCoverageUnverified,
  COPILOT_ADOPTION_WARNING_KEYS.LicenceOpportunitiesNoSources,
  COPILOT_ADOPTION_WARNING_KEYS.LicenceCandidatesAuditOnly,
  COPILOT_ADOPTION_WARNING_KEYS.NoCopilotData,
  COPILOT_ADOPTION_WARNING_KEYS.AuditMissingUsingUsageReport,
]);

// Every query whose failure the Cowork tab must show. serverAuthoredText.test.ts fails when the service
// gains a CopilotAdoptionQueries.Cowork* query that is missing here - the English 'cowork' substring this
// replaced caught those by accident.
const COWORK_WARNING_QUERIES = new Set<string>([
  'CoworkAgentLookup',
  'CoworkReadiness',
  'CoworkCreditProbe',
  'CoworkUserCredits',
  'CoworkCreditCapacity',
]);

const OPPORTUNITY_WARNING_QUERIES = new Set<string>(['LicenceOpportunities']);

function warningValues(values?: CopilotAdoptionWarningDetail['values']): TranslationValues {
  const mapped: TranslationValues = {};
  Object.entries(values ?? {}).forEach(([key, value]) => {
    if (key === 'historyStart') {
      const date = parseApiDate(String(value ?? ''));
      mapped[key] = Number.isNaN(date.getTime())
        ? String(value ?? '')
        : formatDateParts(date, { day: 'numeric', month: 'short', year: 'numeric', timeZone: 'UTC' });
      return;
    }

    mapped[key] = typeof value === 'number'
      ? formatNumber(value, key === 'percentage'
        ? { minimumFractionDigits: 1, maximumFractionDigits: 1, useGrouping: true }
        : { maximumFractionDigits: 0, useGrouping: true })
      : String(value ?? '');
  });
  return mapped;
}

function queryDescriptionText(t: TFunction, query: string, fallback: string): string {
  const key = `copilotAdoption.server.query.${query}` as TranslationKey;
  return catalogText(t, key, fallback);
}

export function copilotAdoptionWarningText(
  t: TFunction,
  detail: CopilotAdoptionWarningDetail | undefined,
  english: string,
): string {
  if (!detail?.key) return english;
  const values = warningValues(detail.values);
  if (detail.key === COPILOT_ADOPTION_WARNING_KEYS.CouldNotLoad) {
    values.description = queryDescriptionText(
      t,
      String(detail.values?.query ?? ''),
      String(detail.values?.description ?? ''),
    );
    // The server sends a stable reason and an error reference, never the exception's text.
    const failure = detail.values?.failure;
    const reference = detail.values?.reference;
    values.message = reportQueryFailureText(
      t,
      failure == null ? null : String(failure),
      reference == null ? null : String(reference),
      String(detail.values?.message ?? ''),
    );
  }
  const key = detail.key === COPILOT_ADOPTION_WARNING_KEYS.UsageReportSourcedUsers
    ? plural(
      Number(detail.values?.count ?? 0),
      'copilotAdoption.server.warning.usageReportSourcedUsers.one',
      'copilotAdoption.server.warning.usageReportSourcedUsers.other',
    )
    : `copilotAdoption.server.warning.${detail.key}` as TranslationKey;
  return catalogText(t, key, english, values);
}

export function copilotAdoptionWarningIdentity(detail: CopilotAdoptionWarningDetail | undefined, english: string): string {
  return detail?.key ? `${detail.key}:${JSON.stringify(detail.values ?? {})}` : english;
}

export function isCoworkWarning(detail: CopilotAdoptionWarningDetail | undefined): boolean {
  return !!detail?.key
    && (COWORK_WARNING_KEYS.has(detail.key)
      || (detail.key === COPILOT_ADOPTION_WARNING_KEYS.CouldNotLoad
        && COWORK_WARNING_QUERIES.has(String(detail.values?.query ?? ''))));
}

export function isLicenceOpportunityWarning(detail: CopilotAdoptionWarningDetail | undefined): boolean {
  return !!detail?.key
    && (OPPORTUNITY_WARNING_KEYS.has(detail.key)
      || (detail.key === COPILOT_ADOPTION_WARNING_KEYS.CouldNotLoad
        && OPPORTUNITY_WARNING_QUERIES.has(String(detail.values?.query ?? ''))));
}

export function reclaimCaveatText(t: TFunction, key: string | null | undefined, fallback: string | null | undefined): string {
  if (!key) return fallback ?? '';
  return catalogText(t, key as TranslationKey, fallback ?? '');
}

/**
 * The datasets the "figures incomplete" banner names (`summary.incompleteReasons`). Each is a
 * compile-time English phrase the service passes to MarkFiguresIncomplete / StepOutput.MarkIncomplete;
 * the English catalog entry is that phrase verbatim, so it is recognised by exact match and shown from the
 * catalog in the reader's language. An unrecognised name is shown as sent. serverAuthoredText.test.ts reads
 * the service and fails when a dataset is missing here.
 */
export const INCOMPLETE_DATASET_KEYS: readonly TranslationKey[] = [
  'copilotAdoption.server.dataset.licenceTypes',
  'copilotAdoption.server.dataset.copilotAuditData',
  'copilotAdoption.server.dataset.copilotInteractionBackfillCheck',
  'copilotAdoption.server.dataset.copilotInteractionsAwaitingBackfill',
  'copilotAdoption.server.dataset.copilotUsageReport',
  'copilotAdoption.server.dataset.copilotUsageReportSnapshotPeriod',
  'copilotAdoption.server.dataset.copilotUsageReportAnonymisationCheck',
  'copilotAdoption.server.dataset.licenceHistoryAvailability',
  'copilotAdoption.server.dataset.copilotLicenceAssignments',
  'copilotAdoption.server.dataset.licensedUserDetail',
  'copilotAdoption.server.dataset.seatHolderTimeSavedInputs',
  'copilotAdoption.server.dataset.meetingWorkload',
  'copilotAdoption.server.dataset.weeklyCopilotAuditCoverage',
  'copilotAdoption.server.dataset.unlicensedCopilotUsers',
  'copilotAdoption.server.dataset.agentPeriodUsage',
  'copilotAdoption.server.dataset.licenceOpportunities',
  'copilotAdoption.server.dataset.coworkAgentLookup',
  'copilotAdoption.server.dataset.coworkReadiness',
];

export function incompleteDatasetText(t: TFunction, dataset: string): string {
  const key = INCOMPLETE_DATASET_KEYS.find((candidate) => EN_CATALOG[candidate] === dataset);
  return key ? catalogText(t, key, dataset) : dataset;
}

export function adoptionBandLabel(t: TFunction, band: AdoptionBand | string, fallback: string): string {
  const keyByBand: Record<AdoptionBand, TranslationKey> = {
    [AdoptionBand.NeverUsed]: 'copilotAdoption.server.band.neverUsed',
    [AdoptionBand.Dormant]: 'copilotAdoption.server.band.dormant',
    [AdoptionBand.Trialling]: 'copilotAdoption.server.band.trialling',
    [AdoptionBand.Developing]: 'copilotAdoption.server.band.developing',
    [AdoptionBand.Established]: 'copilotAdoption.server.band.established',
    [AdoptionBand.Champion]: 'copilotAdoption.server.band.champion',
  };
  if (typeof band === 'string') {
    const keyByLabel: Record<string, TranslationKey> = {
      'Never used': 'copilotAdoption.server.band.neverUsed',
      Dormant: 'copilotAdoption.server.band.dormant',
      Trialling: 'copilotAdoption.server.band.trialling',
      Developing: 'copilotAdoption.server.band.developing',
      Established: 'copilotAdoption.server.band.established',
      Champion: 'copilotAdoption.server.band.champion',
    };
    const key = keyByLabel[band];
    return key ? catalogText(t, key, fallback) : fallback;
  }
  return catalogText(t, keyByBand[band], fallback);
}

export function habitBucketLabel(t: TFunction, label: string): string {
  const keyByLabel: Record<string, TranslationKey> = {
    Infrequent: 'copilotAdoption.server.habitBucket.infrequent',
    Moderate: 'copilotAdoption.server.habitBucket.moderate',
    Frequent: 'copilotAdoption.server.habitBucket.frequent',
    Daily: 'copilotAdoption.server.habitBucket.daily',
  };
  const key = keyByLabel[label];
  return key ? catalogText(t, key, label) : label;
}

export function habitBucketRangeLabel(t: TFunction, label: string, options: CopilotAdoptionOptions, fallback: string): string {
  const moderate = Math.round(options.habitModerateMinDays);
  const frequent = Math.round(options.habitFrequentMinDays);
  const daily = Math.round(options.habitDailyMinDays);
  switch (label) {
    case 'Infrequent':
      return t('copilotAdoption.server.habitBucket.infrequent.range', { max: Math.max(1, moderate - 1) });
    case 'Moderate':
      return t('copilotAdoption.server.habitBucket.moderate.range', { min: moderate, max: Math.max(moderate, frequent - 1) });
    case 'Frequent':
      return t('copilotAdoption.server.habitBucket.frequent.range', { min: frequent, max: Math.max(frequent, daily - 1) });
    case 'Daily':
      return t('copilotAdoption.server.habitBucket.daily.range', { min: daily });
    default:
      return fallback;
  }
}

export function funnelStageLabel(t: TFunction, label: string): string {
  const keyByLabel: Record<string, TranslationKey> = {
    Licensed: 'copilotAdoption.server.funnel.licensed',
    [['Ever', 'used', 'Copilot'].join(' ')]: 'copilotAdoption.server.funnel.everUsedCopilot',
    [['Active', 'this', 'period'].join(' ')]: 'copilotAdoption.server.funnel.activeThisPeriod',
    'Habitual users': 'copilotAdoption.server.funnel.habitualUsers',
    Champions: 'copilotAdoption.server.funnel.champions',
  };
  const key = keyByLabel[label];
  return key ? catalogText(t, key, label) : label;
}

export function scoreProfileLabel(t: TFunction, label: string): string {
  const keyByLabel: Record<string, TranslationKey> = {
    [['Typical', 'active', 'user'].join(' ')]: 'copilotAdoption.server.scoreProfile.typicalActiveUser',
    'Your Champions': 'copilotAdoption.server.scoreProfile.yourChampions',
  };
  const key = keyByLabel[label];
  return key ? catalogText(t, key, label) : label;
}

export function concentrationLabel(t: TFunction, label: string): string {
  const keyByLabel: Record<string, TranslationKey> = {
    'Top 10%': 'copilotAdoption.server.concentration.top10',
    'Next 15%': 'copilotAdoption.server.concentration.next15',
    'Next 25%': 'copilotAdoption.server.concentration.next25',
    'Bottom 50%': 'copilotAdoption.server.concentration.bottom50',
  };
  const key = keyByLabel[label];
  return key ? catalogText(t, key, label) : label;
}

export function actionLabel(t: TFunction, code: string, fallback: string): string {
  const key = `copilotAdoption.server.action.${code}.label` as TranslationKey;
  return catalogText(t, key, fallback);
}

export function actionDescription(t: TFunction, code: string, fallback: string, options: CopilotAdoptionOptions): string {
  const key = `copilotAdoption.server.action.${code}.description` as TranslationKey;
  const translated = t(key, {
    historyDays: options.historyDays,
    developingScore: options.developingScore,
    establishedScore: options.establishedScore,
    championScore: options.championScore,
    breadthTargetApps: options.breadthTargetApps,
  });
  return translated === key ? fallback : translated;
}

/**
 * Catalog key for each Microsoft guidance resource, by the stable `titleKey` the server sends with
 * every link (`CopilotAdoptionGuidanceCatalogue.cs`). `serverAuthoredText.test.ts` checks this map
 * against the C# catalogue in both directions, and that each English entry is the server's title.
 */
export const GUIDANCE_LINK_TITLE_KEYS = {
  licenseAllocationGuide: 'copilotAdoption.server.guidance.licenseAllocationGuide',
  copilotAcademy: 'copilotAdoption.server.guidance.copilotAcademy',
  scenarioLibrary: 'copilotAdoption.server.guidance.scenarioLibrary',
  successKit: 'copilotAdoption.server.guidance.successKit',
  copilotChampions: 'copilotAdoption.server.guidance.copilotChampions',
  aiCouncil: 'copilotAdoption.server.guidance.aiCouncil',
  workTrendIndex2026: 'copilotAdoption.server.guidance.workTrendIndex2026',
  frontierFirmResources: 'copilotAdoption.server.guidance.frontierFirmResources',
  copilotReadinessReport: 'copilotAdoption.server.guidance.copilotReadinessReport',
  implementationSummaryGuide: 'copilotAdoption.server.guidance.implementationSummaryGuide',
} as const satisfies Record<string, TranslationKey>;

/** A guidance link's title in the reader's language; the server's English for a key this build does not know. */
export function guidanceLinkTitle(t: TFunction, link: { titleKey?: string; title: string }): string {
  const key = link.titleKey ? GUIDANCE_LINK_TITLE_KEYS[link.titleKey as keyof typeof GUIDANCE_LINK_TITLE_KEYS] : undefined;
  return key ? catalogText(t, key, link.title) : link.title;
}

function appsPhrase(t: TFunction, appsUsed: number): string {
  return appsUsed === 1
    ? t('copilotAdoptionUsers.server.apps.single')
    : t('copilotAdoptionUsers.server.apps.multiple', { count: appsUsed });
}

export function reclaimEligibilityLabel(t: TFunction, tier: string | null): string {
  switch (tier) {
    case 'certain':
      return t('copilotAdoptionUsers.server.reclaimEligibility.certain');
    case 'probable':
      return t('copilotAdoptionUsers.server.reclaimEligibility.probable');
    case 'review':
      return t('copilotAdoptionUsers.server.reclaimEligibility.review');
    case 'excluded':
      return t('copilotAdoptionUsers.server.reclaimEligibility.excluded');
    default:
      return tier || '—';
  }
}

export const TENURE_BASIS_LABEL_KEYS = {
  accountAge: 'copilotAdoptionUsers.server.tenureBasis.accountAge',
  seatObservedLowerBound: 'copilotAdoptionUsers.server.tenureBasis.seatObservedLowerBound',
  unknown: 'copilotAdoptionUsers.server.tenureBasis.unknown',
} as const satisfies Record<string, TranslationKey>;

function tenureBasisLabel(t: TFunction, basis: string | null): string {
  if (!basis) return '';
  const key = TENURE_BASIS_LABEL_KEYS[basis as keyof typeof TENURE_BASIS_LABEL_KEYS];
  return key ? t(key) : basis;
}

export function reclaimEligibilityReason(t: TFunction, row: LicensedUserAdoptionRow, options: CopilotAdoptionOptions): string {
  if (row.reclaimEligibility === 'excluded' && row.reclaimExclusionReason) {
    return t('copilotAdoptionUsers.server.reclaimReason.excluded', { reason: serverPlaceholderText(t, row.reclaimExclusionReason) });
  }
  if (row.accountEnabled === false) {
    return t('copilotAdoptionUsers.server.reclaimReason.disabled');
  }
  if (row.band === AdoptionBand.NeverUsed) {
    if (row.tooNewToJudge) {
      return t('copilotAdoptionUsers.server.reclaimReason.tooNew', {
        tenureBasis: tenureBasisLabel(t, row.tenureBasis),
        days: options.reclaimGraceDays,
      });
    }
    if (row.accountEnabled === true && row.daysSinceTenureStart !== null) {
      return t('copilotAdoptionUsers.server.reclaimReason.probable', {
        tenureBasis: tenureBasisLabel(t, row.tenureBasis),
        days: options.reclaimGraceDays,
      });
    }
    return t('copilotAdoptionUsers.server.reclaimReason.unknown');
  }
  if (row.band === AdoptionBand.Dormant) {
    return t('copilotAdoptionUsers.server.reclaimReason.dormant');
  }
  return '';
}

export function recommendedActionText(t: TFunction, row: LicensedUserAdoptionRow, options: CopilotAdoptionOptions): string {
  if (row.reclaimEligibility === 'excluded') {
    return row.reclaimExclusionReviewAfterUtc
      ? t('copilotAdoptionUsers.server.recommendedAction.excluded.reviewAfter', {
          reason: serverPlaceholderText(t, row.reclaimExclusionReason) ?? '',
          date: row.reclaimExclusionReviewAfterUtc.slice(0, 10),
        })
      : t('copilotAdoptionUsers.server.recommendedAction.excluded.permanent', { reason: serverPlaceholderText(t, row.reclaimExclusionReason) ?? '' });
  }
  if (row.accountEnabled === false) {
    return t('copilotAdoptionUsers.server.recommendedAction.disabled');
  }
  if (row.tooNewToJudge && row.band === AdoptionBand.NeverUsed) {
    return t('copilotAdoptionUsers.server.recommendedAction.tooNew', {
      tenureBasis: tenureBasisLabel(t, row.tenureBasis),
      days: options.reclaimGraceDays,
    });
  }
  if (row.reclaimEligibility === 'review' && row.band === AdoptionBand.NeverUsed) {
    return t('copilotAdoptionUsers.server.recommendedAction.reviewUnknown');
  }

  switch (row.band) {
    case AdoptionBand.NeverUsed:
      return t('copilotAdoptionUsers.server.recommendedAction.neverUsed', { historyDays: options.historyDays });
    case AdoptionBand.Dormant:
      return t('copilotAdoptionUsers.server.recommendedAction.dormant', {
        since: row.daysSinceLastUse !== null
          ? t('copilotAdoptionUsers.server.recommendedAction.dormant.daysAgo', { days: row.daysSinceLastUse })
          : t('copilotAdoptionUsers.server.recommendedAction.dormant.hasUsedPast'),
      });
    case AdoptionBand.Trialling:
      return t('copilotAdoptionUsers.server.recommendedAction.trialling');
    // Whether someone needs another app depends on the configured breadth target, so it is the server's fact
    // (needsBroadening) rather than a breadth-score threshold that only held at the default target.
    case AdoptionBand.Developing:
      return row.needsBroadening
        ? t('copilotAdoptionUsers.server.recommendedAction.developing.broaden', { apps: appsPhrase(t, row.appsUsed) })
        : t('copilotAdoptionUsers.server.recommendedAction.developing.grow');
    case AdoptionBand.Established:
      return row.needsBroadening
        ? t('copilotAdoptionUsers.server.recommendedAction.established.broaden', { apps: appsPhrase(t, row.appsUsed) })
        : t('copilotAdoptionUsers.server.recommendedAction.established.sustain');
    case AdoptionBand.Champion:
      return row.needsBroadening
        ? t('copilotAdoptionUsers.server.recommendedAction.champion.broaden', { apps: appsPhrase(t, row.appsUsed) })
        : t('copilotAdoptionUsers.server.recommendedAction.champion.advocate');
    default:
      return row.recommendedAction;
  }
}

export function opportunityTierLabel(t: TFunction, tier: string | null, fallback: string | null): string {
  switch (tier) {
    case 'workloadUnavailable':
      return t('copilotAdoption.workload.assessmentUnavailable');
    case 'provenDemand':
      return t('copilotAdoptionUsers.server.opportunityTier.provenDemand');
    case 'workloadInferred':
      return t('copilotAdoptionUsers.server.opportunityTier.workloadInferred');
    case 'none':
      return t('copilotAdoptionUsers.server.opportunityTier.none');
    default:
      return fallback || '';
  }
}

export function opportunityRationale(t: TFunction, row: LicenceOpportunityRow): string {
  if (row.workloadUnavailableReason) {
    return t(row.qualificationTier === 'provenDemand'
      ? 'copilotAdoption.workload.provenDemand'
      : 'copilotAdoption.workload.warning');
  }
  const reasons: string[] = [];
  if (row.unlicensedCopilotInteractions > 0) {
    reasons.push(t(
      row.unlicensedCopilotInteractions === 1
        ? 'copilotAdoptionUsers.server.opportunityRationale.copilot.oneInteraction'
        : 'copilotAdoptionUsers.server.opportunityRationale.copilot.otherInteractions',
      {
        interactions: formatCount(row.unlicensedCopilotInteractions),
        days: formatCount(row.unlicensedCopilotActiveDays),
        dayWord: row.unlicensedCopilotActiveDays === 1
          ? t('copilotAdoptionUsers.server.opportunityRationale.day')
          : t('copilotAdoptionUsers.server.opportunityRationale.days'),
      },
    ));
  }
  if ((row.teamsMessages ?? 0) + (row.teamsMeetings ?? 0) > 0) {
    reasons.push(t('copilotAdoptionUsers.server.opportunityRationale.teams', {
      messages: formatCount(row.teamsMessages),
      meetings: formatCount(row.teamsMeetings),
    }));
  }
  if ((row.emailsSent ?? 0) + (row.emailsRead ?? 0) > 0) {
    reasons.push(t('copilotAdoptionUsers.server.opportunityRationale.email', {
      sent: formatCount(row.emailsSent),
      read: formatCount(row.emailsRead),
    }));
  }
  if (row.filesViewedOrEdited != null && row.filesViewedOrEdited > 0) {
    reasons.push(t('copilotAdoptionUsers.server.opportunityRationale.files', {
      files: formatCount(row.filesViewedOrEdited),
    }));
  }
  if (reasons.length === 0) return t('copilotAdoptionUsers.server.opportunityRationale.none');

  const reasonText = reasons.join('; ');
  if (row.qualificationTier === 'provenDemand') {
    return t('copilotAdoptionUsers.server.opportunityRationale.provenDemand', { reasons: reasonText });
  }
  if (row.qualificationTier === 'workloadInferred') {
    return t('copilotAdoptionUsers.server.opportunityRationale.workloadInferred', { reasons: reasonText });
  }
  return t('copilotAdoptionUsers.server.opportunityRationale.notRecommended', { reasons: reasonText });
}

export function agentHealthReason(t: TFunction, row: AgentUsageRow, options: CopilotAdoptionOptions): string {
  // Every other sentence quotes the figures this row does not have.
  if (row.figuresWithheld || row.healthReason === null) return t('copilotAdoptionAgents.agents.withheld.healthReason');
  switch (row.health) {
    case AgentHealth.New:
      return t('copilotAdoptionAgents.server.healthReason.new', { days: options.agentNewDays });
    case AgentHealth.Retire:
      return row.daysSinceLastUse !== null
        ? t('copilotAdoptionAgents.server.healthReason.retire.withDays', {
            days: row.daysSinceLastUse,
            retireDays: options.agentRetireInactiveDays,
          })
        : t('copilotAdoptionAgents.server.healthReason.retire.noUse');
    case AgentHealth.Review:
      return row.daysSinceLastUse !== null && row.daysSinceLastUse >= options.agentReviewInactiveDays
        ? t('copilotAdoptionAgents.server.healthReason.review.quiet', { days: row.daysSinceLastUse })
        : t('copilotAdoptionAgents.server.healthReason.review.fewUsers', {
            users: row.users ?? 0,
            people: row.users === 1
              ? t('copilotAdoptionAgents.server.healthReason.person')
              : t('copilotAdoptionAgents.server.healthReason.people'),
            minUsers: options.agentMinUsers,
          });
    case AgentHealth.Keep:
      return t('copilotAdoptionAgents.server.healthReason.keep', {
        reviewDays: options.agentReviewInactiveDays,
        users: row.users ?? 0,
      });
    default:
      return row.healthReason ?? '';
  }
}

export const AGENT_ORIGIN_LABEL_KEYS = {
  customerBuilt: 'copilotAdoptionAgents.agents.table.type.customerBuilt',
  microsoft: 'copilotAdoptionAgents.agents.table.type.microsoft',
  unknown: 'copilotAdoptionAgents.agents.table.type.unknown',
} as const satisfies Record<AgentOrigin, TranslationKey>;

/** The Type column's text for an agent's origin key. A key this build does not know reads as unknown. */
export function agentOriginLabel(t: TFunction, origin: string | null | undefined): string {
  const key = AGENT_ORIGIN_LABEL_KEYS[origin as AgentOrigin] ?? AGENT_ORIGIN_LABEL_KEYS.unknown;
  return t(key);
}

export const COWORK_TIER_LABEL_KEYS = {
  workloadUnavailable: 'copilotAdoptionCowork.tier.workloadUnavailable.label',
  established: 'copilotAdoptionCowork.tier.established.label',
  trialling: 'copilotAdoptionCowork.tier.trialling.label',
  primeCandidate: 'copilotAdoptionCowork.tier.primeCandidate.label',
  buildFluencyFirst: 'copilotAdoptionCowork.tier.buildFluencyFirst.label',
  lowCoordinationLoad: 'copilotAdoptionCowork.tier.lowCoordinationLoad.label',
  notIndicated: 'copilotAdoptionCowork.tier.notIndicated.label',
} as const satisfies Record<CoworkTier, TranslationKey>;

export function coworkTierLabel(t: TFunction, tier: string, fallback: string): string {
  const key = COWORK_TIER_LABEL_KEYS[tier as CoworkTier];
  return key ? catalogText(t, key, fallback) : fallback;
}

function countPhrase(
  t: TFunction,
  value: number,
  oneKey: TranslationKey,
  otherKey: TranslationKey,
): string {
  return t(value === 1 ? oneKey : otherKey, { count: countText(value) });
}

function scoreText(value: number | null): string {
  return value == null ? '\u2014' : formatNumber(value, { maximumFractionDigits: 15 });
}

function countText(value: number): string {
  return formatNumber(value);
}

function coworkWorkloadPhrase(t: TFunction, row: CoworkReadinessRow): string {
  const workload: string[] = [];
  if (row.teamsMeetings != null && row.teamsMeetings > 0) {
    workload.push(countPhrase(
      t,
      row.teamsMeetings,
      'copilotAdoptionCowork.server.rationale.workload.meeting.one',
      'copilotAdoptionCowork.server.rationale.workload.meeting.other',
    ));
  }
  if (row.teamsMessages != null && row.teamsMessages > 0) {
    workload.push(countPhrase(
      t,
      row.teamsMessages,
      'copilotAdoptionCowork.server.rationale.workload.teamsMessage.one',
      'copilotAdoptionCowork.server.rationale.workload.teamsMessage.other',
    ));
  }
  const mail = (row.emailsSent ?? 0) + (row.emailsRead ?? 0);
  if (mail > 0) {
    workload.push(countPhrase(
      t,
      mail,
      'copilotAdoptionCowork.server.rationale.workload.email.one',
      'copilotAdoptionCowork.server.rationale.workload.email.other',
    ));
  }
  if (row.filesViewedOrEdited != null && row.filesViewedOrEdited > 0) {
    workload.push(countPhrase(
      t,
      row.filesViewedOrEdited,
      'copilotAdoptionCowork.server.rationale.workload.file.one',
      'copilotAdoptionCowork.server.rationale.workload.file.other',
    ));
  }

  return workload.length > 0
    ? workload.join(', ')
    : t('copilotAdoptionCowork.server.rationale.workload.none');
}

export function coworkRationaleText(t: TFunction, row: CoworkReadinessRow, options: CopilotAdoptionOptions): string {
  if (row.workloadUnavailableReason) {
    return t(row.usedCowork
      ? 'copilotAdoption.workload.observedCowork'
      : 'copilotAdoption.workload.warning');
  }
  if (activeLocale().startsWith('en')) return row.rationale;

  const regularDays = Math.max(1, options.coworkRegularMinActiveDays);
  switch (row.tier) {
    // Cowork evidence is the Copilot audit log's interactions, never tasks (#692).
    case 'established':
      return t('copilotAdoptionCowork.server.rationale.established.audit', {
        interactions: countText(row.coworkInteractions),
        interactionWord: row.coworkInteractions === 1
          ? t('copilotAdoptionCowork.server.rationale.interaction')
          : t('copilotAdoptionCowork.server.rationale.interactions'),
        days: countText(row.coworkActiveDays),
        dayWord: row.coworkActiveDays === 1
          ? t('copilotAdoptionCowork.server.rationale.day')
          : t('copilotAdoptionCowork.server.rationale.days'),
      });

    case 'trialling':
      return t('copilotAdoptionCowork.server.rationale.trialling.audit', {
        interactions: countText(row.coworkInteractions),
        interactionWord: row.coworkInteractions === 1
          ? t('copilotAdoptionCowork.server.rationale.interaction')
          : t('copilotAdoptionCowork.server.rationale.interactions'),
        days: countText(row.coworkActiveDays),
        dayWord: row.coworkActiveDays === 1
          ? t('copilotAdoptionCowork.server.rationale.day')
          : t('copilotAdoptionCowork.server.rationale.days'),
        regularDays: countText(regularDays),
      });

    case 'primeCandidate':
      return t('copilotAdoptionCowork.server.rationale.primeCandidate', {
        fluency: scoreText(row.fluencyScore),
        load: scoreText(row.coordinationLoadScore),
        workload: coworkWorkloadPhrase(t, row),
      });

    case 'buildFluencyFirst':
      return t('copilotAdoptionCowork.server.rationale.buildFluencyFirst', {
        workload: coworkWorkloadPhrase(t, row),
        fluency: scoreText(row.fluencyScore),
        bar: scoreText(options.coworkFluencyMinScore),
      });

    case 'lowCoordinationLoad':
      return t('copilotAdoptionCowork.server.rationale.lowCoordinationLoad', {
        fluency: scoreText(row.fluencyScore),
        load: scoreText(row.coordinationLoadScore),
        workload: coworkWorkloadPhrase(t, row),
      });

    case 'notIndicated':
      return t('copilotAdoptionCowork.server.rationale.notIndicated', {
        fluency: scoreText(row.fluencyScore),
        load: scoreText(row.coordinationLoadScore),
        workload: coworkWorkloadPhrase(t, row),
      });

    default:
      return row.rationale;
  }
}

export function availabilityMessages(t: TFunction, availability: CopilotAdoptionAvailability): string[] {
  const messages: string[] = [];
  if (!availability.userMetadataImportEnabled) {
    messages.push(t('copilotAdoption.server.availability.userMetadataDisabled'));
  }
  if (!availability.copilotAuditImportEnabled && !availability.copilotUsageReportImportEnabled) {
    messages.push(t('copilotAdoption.server.availability.noCopilotSources'));
  }
  if (!availability.copilotAuditImportEnabled && availability.copilotUsageReportImportEnabled) {
    messages.push(t('copilotAdoption.server.availability.auditDisabled'));
  }
  if (!availability.m365UsageReportImportEnabled) {
    messages.push(t('copilotAdoption.server.availability.m365UsageDisabled'));
  }
  return messages.length > 0 ? messages : availability.messages;
}

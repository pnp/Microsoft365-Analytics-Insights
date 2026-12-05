import type { ReactElement } from 'react';
import {
  BotSparkle20Regular,
  ChartMultiple20Regular,
  ChatMultiple20Regular,
  DataLine20Regular,
  DatabaseSearch20Regular,
  DataTrending20Regular,
  DataUsage20Regular,
  DocumentBulletList20Regular,
  Filter20Regular,
  Globe20Regular,
  Home20Regular,
  Money20Regular,
  MoneyCalculator20Regular,
  Options20Regular,
  Organization20Regular,
  PeopleCommunity20Regular,
  PeopleAudience20Regular,
  PeopleStar20Regular,
  PeopleSync20Regular,
  PeopleTeam20Regular,
  Pulse20Regular,
  Settings20Regular,
  ShieldProhibited20Regular,
  Sparkle20Regular,
  Wallet20Regular,
} from '@fluentui/react-icons';

import { lazyWithReload } from './lazyWithReload';
import type { TranslationKey } from './i18n';
import { permissionGranted, type PortalPermission, type PortalPermissionFlags } from './access';
import { REPORT_PAGES, type ReportPageDefinition, type WorkloadId } from './reportNavigation';

// Code-split the pages so each route is a separate chunk (smaller initial load). lazyWithReload
// recovers from a stale chunk after a rebuild/redeploy instead of leaving the route blank.
const InsightsOverviewPage = lazyWithReload(() => import('./pages/InsightsOverviewPage'));
const ReportsPage = lazyWithReload(() => import('./pages/ReportsPage'));
const CopilotAdoptionPage = lazyWithReload(() => import('./pages/CopilotAdoptionPage'));
const CopilotInvestmentPage = lazyWithReload(() => import('./pages/CopilotInvestmentPage'));
const CopilotSpendPage = lazyWithReload(() => import('./pages/CopilotSpendPage'));
const CopilotConversationsPage = lazyWithReload(() => import('./pages/CopilotConversationsPage'));
const TeamsExplorerPage = lazyWithReload(() => import('./pages/TeamsExplorerPage'));
const WebActivityPage = lazyWithReload(() => import('./pages/WebActivityPage'));
const AgentCostsPage = lazyWithReload(() => import('./pages/AgentCostsPage'));
const AgentProfilePage = lazyWithReload(() => import('./pages/AgentProfilePage'));
const LicenceActivityPage = lazyWithReload(() => import('./pages/LicenceActivityPage'));
const ActivityAnalysisPage = lazyWithReload(() => import('./pages/ActivityAnalysisPage'));
const DlpPage = lazyWithReload(() => import('./pages/DlpPage'));
const TeamsPermissionsPage = lazyWithReload(() => import('./pages/TeamsPermissionsPage'));
const AgentCostConnectionPage = lazyWithReload(() => import('./pages/AgentCostConnectionPage'));
const CopilotCostConnectionPage = lazyWithReload(() => import('./pages/CopilotCostConnectionPage'));
const UserLookupPage = lazyWithReload(() => import('./pages/UserLookupPage'));
const UserOrgsPage = lazyWithReload(() => import('./pages/UserOrgsPage'));
const UserImportPage = lazyWithReload(() => import('./pages/UserImportPage'));
const UserScopePage = lazyWithReload(() => import('./pages/UserScopePage'));
const GlobalFilterPage = lazyWithReload(() => import('./pages/GlobalFilterPage'));
const CopilotAuditBackfillPage = lazyWithReload(() => import('./pages/CopilotAuditBackfillPage'));
const LeadershipCohortPage = lazyWithReload(() => import('./pages/LeadershipCohortPage'));
const CopilotAdoptionSettingsPage = lazyWithReload(() => import('./pages/CopilotAdoptionSettingsPage'));
const CopilotInvestmentSettingsPage = lazyWithReload(() => import('./pages/CopilotInvestmentSettingsPage'));
const ProfilingStatusPage = lazyWithReload(() => import('./pages/ProfilingStatusPage'));
const InstallLogPage = lazyWithReload(() => import('./pages/InstallLogPage'));
const HealthPage = lazyWithReload(() => import('./pages/HealthPage'));
const ServiceConfigurationPage = lazyWithReload(() => import('./pages/ServiceConfigurationPage'));
const PromptCategoriesPage = lazyWithReload(() => import('./pages/PromptCategoriesPage'));
const Agent365CatalogPage = lazyWithReload(() => import('./pages/Agent365CatalogPage'));

/**
 * The portal is split into two areas so the two audiences it serves don't have to wade
 * through each other's tooling:
 *
 * - **Insights** - what the data says. Reports, Copilot adoption and licence activity.
 * - **Administration** - running the service. Health, logs, permissions, for an IT operator.
 */
export type AreaId = 'insights' | 'admin';

export interface AreaDefinition {
  id: AreaId;
  /** Catalog key for the area's name. Resolved at render time - see the note on ROUTES. */
  labelKey: TranslationKey;
  /** Path prefix owned by the area, e.g. '/insights'. */
  basePath: string;
  /** Where the area switcher lands when this area is selected. */
  homePath: string;
  /** Permission needed to see this area. Omitted means every signed-in user may see it. */
  requires?: PortalPermission;
}

export const WORKLOADS: { id: WorkloadId; labelKey: TranslationKey; icon: ReactElement }[] = [
  { id: 'copilot', labelKey: 'app.workload.copilot', icon: <Sparkle20Regular /> },
  { id: 'agents', labelKey: 'app.workload.agents', icon: <PeopleStar20Regular /> },
  { id: 'apps', labelKey: 'app.workload.apps', icon: <DataUsage20Regular /> },
  { id: 'sharepoint', labelKey: 'app.workload.sharepoint', icon: <Globe20Regular /> },
  { id: 'teams', labelKey: 'app.workload.teams', icon: <PeopleCommunity20Regular /> },
];

export const AREAS: AreaDefinition[] = [
  { id: 'insights', labelKey: 'app.area.insights', basePath: '/insights', homePath: '/insights/overview' },
  { id: 'admin', labelKey: 'app.area.admin', basePath: '/admin', homePath: '/admin/health', requires: 'administration' },
];

/** The area the portal opens on. */
export const DEFAULT_PATH = '/insights/overview';

export interface PortalRoute {
  area: AreaId;
  /** Absolute route path, also used as the nav item's value. */
  path: string;
  /** Catalog key for the left-nav label. */
  labelKey: TranslationKey;
  /** Catalog key for an optional section heading grouping items within an area's nav. */
  groupKey?: TranslationKey;
  icon: ReactElement;
  element: ReactElement;
  /** Additional permission needed for this route. The area's requirement is checked too. */
  requires?: PortalPermission;
  workload?: WorkloadId;
  reportPage?: ReportPageDefinition;
  /**
   * Routed, but left out of the nav: a page about one thing, opened from a list that names it. A nav item would open
   * it with nothing chosen.
   */
  hiddenFromNav?: boolean;
}

/**
 * Single source of truth for routing *and* navigation - the router and the left nav are both
 * rendered from this list, so adding a page is a one-line change and the two can't drift.
 */
export const ROUTES: PortalRoute[] = [
  {
    area: 'insights',
    path: '/insights/overview',
    labelKey: 'app.route.overview',
    icon: <Home20Regular />,
    element: <InsightsOverviewPage />,
  },
  {
    area: 'insights',
    path: '/insights/reports',
    labelKey: 'app.route.reports',
    icon: <ChartMultiple20Regular />,
    element: <ReportsPage />,
  },
  ...REPORT_PAGES.map((page): PortalRoute => ({
    area: 'insights',
    path: page.path,
    labelKey: page.labelKey,
    icon: <ChartMultiple20Regular />,
    element: <ReportsPage page={page} />,
    workload: page.workload,
    reportPage: page,
  })),
  {
    area: 'insights',
    path: '/insights/teams',
    labelKey: 'app.route.teamsExplorer',
    // Deliberately NOT PeopleTeam20Regular: that icon already marks the admin "Teams permissions"
    // page, and two different pages sharing an icon in the same nav is a reliable way to send
    // someone to the wrong one.
    icon: <PeopleCommunity20Regular />,
    element: <TeamsExplorerPage />,
    workload: 'teams',
  },
  {
    area: 'insights',
    path: '/insights/web-activity',
    labelKey: 'app.route.webActivity',
    // A globe rather than a chart: this page is about the intranet as a web site - who browses it
    // and from where - and ChartMultiple already marks the generic "Reports" page next to it.
    icon: <Globe20Regular />,
    element: <WebActivityPage />,
    workload: 'sharepoint',
  },
  {
    area: 'insights',
    path: '/insights/copilot-adoption',
    labelKey: 'app.route.copilotAdoption',
    icon: <Sparkle20Regular />,
    element: <CopilotAdoptionPage />,
    workload: 'copilot',
  },
  {
    area: 'insights',
    path: '/insights/copilot-investment',
    labelKey: 'app.route.copilotInvestment',
    // A calculator rather than the coin Agent costs uses: this page models value against cost, it is not a bill.
    icon: <MoneyCalculator20Regular />,
    element: <CopilotInvestmentPage />,
    workload: 'copilot',
  },
  {
    area: 'insights',
    path: '/insights/copilot-spend',
    labelKey: 'app.route.copilotSpend',
    // A wallet: who consumed which credits, as the sources report them - no prices, value or modelling.
    icon: <Wallet20Regular />,
    element: <CopilotSpendPage />,
    workload: 'copilot',
  },
  {
    area: 'insights',
    path: '/insights/copilot-conversations',
    labelKey: 'app.route.copilotConversations',
    icon: <ChatMultiple20Regular />,
    element: <CopilotConversationsPage />,
    workload: 'copilot',
    // The text of prompts and responses: never granted to everyone, even when portal roles are not enforced.
    requires: 'conversationContent',
  },
  {
    area: 'insights',
    path: '/insights/licence-activity',
    labelKey: 'app.route.licenceActivity',
    icon: <DataUsage20Regular />,
    element: <LicenceActivityPage />,
    workload: 'apps',
  },
  {
    area: 'insights',
    path: '/insights/activity-analysis',
    labelKey: 'app.route.activityAnalysis',
    // A line chart: this page is about activity over time, week by week, as the Power BI view was.
    icon: <DataLine20Regular />,
    element: <ActivityAnalysisPage />,
  },
  {
    area: 'insights',
    path: '/insights/agent-costs',
    labelKey: 'app.route.agentCosts',
    icon: <Money20Regular />,
    element: <AgentCostsPage />,
    workload: 'agents',
  },
  {
    area: 'insights',
    path: '/insights/agent-profile',
    labelKey: 'app.route.agentProfile',
    icon: <BotSparkle20Regular />,
    element: <AgentProfilePage />,
    // Under Agents, so the nav opens that category on a profile, but opened from the agent lists rather than the nav.
    workload: 'agents',
    hiddenFromNav: true,
  },
  {
    area: 'insights',
    path: '/insights/dlp',
    labelKey: 'app.route.dlp',
    icon: <ShieldProhibited20Regular />,
    element: <DlpPage />,
  },

  {
    area: 'admin',
    path: '/admin/health',
    labelKey: 'app.route.health',
    groupKey: 'app.navGroup.service',
    icon: <Pulse20Regular />,
    element: <HealthPage />,
  },
  {
    area: 'admin',
    path: '/admin/configuration',
    labelKey: 'app.route.configuration',
    groupKey: 'app.navGroup.service',
    icon: <Settings20Regular />,
    element: <ServiceConfigurationPage />,
  },
  {
    area: 'admin',
    path: '/admin/install-log',
    labelKey: 'app.route.installLog',
    groupKey: 'app.navGroup.service',
    icon: <DocumentBulletList20Regular />,
    element: <InstallLogPage />,
  },
  {
    area: 'admin',
    path: '/admin/profiling',
    labelKey: 'app.route.profiling',
    groupKey: 'app.navGroup.service',
    icon: <DataTrending20Regular />,
    element: <ProfilingStatusPage />,
  },
  {
    area: 'admin',
    path: '/admin/teams-permissions',
    labelKey: 'app.route.teamsPermissions',
    groupKey: 'app.navGroup.connections',
    icon: <PeopleTeam20Regular />,
    element: <TeamsPermissionsPage />,
  },
  {
    area: 'admin',
    path: '/admin/agent-cost-connection',
    labelKey: 'app.route.agentCostConnection',
    groupKey: 'app.navGroup.connections',
    icon: <Money20Regular />,
    element: <AgentCostConnectionPage />,
  },
  {
    area: 'admin',
    path: '/admin/copilot-cost-connection',
    labelKey: 'app.route.copilotCostConnection',
    groupKey: 'app.navGroup.connections',
    icon: <DataTrending20Regular />,
    element: <CopilotCostConnectionPage />,
  },
  {
    area: 'admin',
    path: '/admin/user-import',
    labelKey: 'app.route.userImport',
    groupKey: 'app.navGroup.users',
    icon: <PeopleSync20Regular />,
    element: <UserImportPage />,
  },
  {
    area: 'admin',
    path: '/admin/user-scope',
    labelKey: 'app.route.userScope',
    groupKey: 'app.navGroup.users',
    icon: <PeopleAudience20Regular />,
    element: <UserScopePage />,
  },
  {
    area: 'admin',
    path: '/admin/user-orgs',
    labelKey: 'app.route.userOrgs',
    groupKey: 'app.navGroup.users',
    icon: <Organization20Regular />,
    element: <UserOrgsPage />,
  },
  {
    area: 'admin',
    path: '/admin/user-lookup',
    labelKey: 'app.route.userLookup',
    groupKey: 'app.navGroup.users',
    icon: <DatabaseSearch20Regular />,
    element: <UserLookupPage />,
    requires: 'seePii',
  },
  {
    area: 'admin',
    path: '/admin/global-filter',
    labelKey: 'app.route.globalFilter',
    groupKey: 'app.navGroup.reporting',
    icon: <Filter20Regular />,
    element: <GlobalFilterPage />,
    // Its value picker lists people, and a filter can narrow every report to one of them (#680).
    requires: 'seePii',
  },
  {
    area: 'admin',
    path: '/admin/copilot-adoption-settings',
    labelKey: 'app.route.copilotAdoptionSettings',
    groupKey: 'app.navGroup.reporting',
    icon: <Options20Regular />,
    element: <CopilotAdoptionSettingsPage />,
  },
  {
    area: 'admin',
    path: '/admin/copilot-investment-assumptions',
    labelKey: 'app.route.copilotInvestmentAssumptions',
    groupKey: 'app.navGroup.reporting',
    icon: <MoneyCalculator20Regular />,
    element: <CopilotInvestmentSettingsPage />,
  },
  {
    area: 'admin',
    path: '/admin/leadership-cohort',
    labelKey: 'app.route.leadershipCohort',
    groupKey: 'app.navGroup.reporting',
    icon: <PeopleStar20Regular />,
    element: <LeadershipCohortPage />,
  },
  {
    area: 'admin',
    path: '/admin/prompt-categories',
    labelKey: 'promptCategories.title',
    groupKey: 'app.navGroup.reporting',
    icon: <Sparkle20Regular />,
    element: <PromptCategoriesPage />,
  },
  {
    area: 'admin',
    path: '/admin/copilot-audit-backfill',
    labelKey: 'app.route.copilotAuditBackfill',
    groupKey: 'app.navGroup.reporting',
    icon: <Sparkle20Regular />,
    element: <CopilotAuditBackfillPage />,
  },
  {
    area: 'admin',
    path: '/admin/agent365-catalog',
    labelKey: 'app.route.agent365Catalog',
    groupKey: 'app.navGroup.reporting',
    icon: <DataUsage20Regular />,
    element: <Agent365CatalogPage />,
  },
];

/** The area that owns a pathname, defaulting to the landing area for anything unrecognised. */
export function areaForPath(pathname: string): AreaId {
  return AREAS.find((a) => pathname.startsWith(a.basePath))?.id ?? AREAS[0].id;
}

/** Routes belonging to an area, in nav order. */
export function routesForArea(area: AreaId): PortalRoute[] {
  return ROUTES.filter((r) => r.area === area);
}

function areaRequirement(area: AreaId): PortalPermission | undefined {
  return AREAS.find((a) => a.id === area)?.requires;
}

/** Areas visible to the current user. */
export function visibleAreas(access: PortalPermissionFlags): AreaDefinition[] {
  return AREAS.filter((area) => !area.requires || permissionGranted(access, area.requires));
}

/** The first permission missing for a route, if any. */
export function missingPermission(
  route: PortalRoute,
  access: PortalPermissionFlags,
): PortalPermission | null {
  const required = [areaRequirement(route.area), route.requires].filter(Boolean) as PortalPermission[];
  return required.find((permission) => !permissionGranted(access, permission)) ?? null;
}

/** Routes belonging to an area that the current user may see. */
export function visibleRoutesForArea(
  area: AreaId,
  access: PortalPermissionFlags,
): PortalRoute[] {
  return routesForArea(area).filter((route) => missingPermission(route, access) === null);
}

/** The routes an area's nav lists for the current user: those they may see, less the ones opened only from a list. */
export function navRoutesForArea(
  area: AreaId,
  access: Pick<PortalAccessValue, 'administration' | 'seePii'>,
): PortalRoute[] {
  return visibleRoutesForArea(area, access).filter((route) => !route.hiddenFromNav);
}

/**
 * An area's routes bucketed by their `groupKey` heading, preserving declaration order and keeping
 * ungrouped items (groupKey === undefined) in a single leading bucket.
 */
export function groupedRoutesForArea(
  area: AreaId,
  routes: PortalRoute[] = routesForArea(area),
): { groupKey?: TranslationKey; routes: PortalRoute[] }[] {
  const buckets: { groupKey?: TranslationKey; routes: PortalRoute[] }[] = [];
  for (const route of routes) {
    const last = buckets[buckets.length - 1];
    if (last && last.groupKey === route.groupKey) last.routes.push(route);
    else buckets.push({ groupKey: route.groupKey, routes: [route] });
  }
  return buckets;
}

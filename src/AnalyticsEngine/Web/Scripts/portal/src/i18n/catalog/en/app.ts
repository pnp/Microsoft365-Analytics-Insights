/**
 * English text for the application shell: the brand bar, the area switcher, the left navigation
 * and the language picker.
 *
 * The navigation labels live here rather than in `navigation.tsx` because that route table is a
 * module-level constant, evaluated once at import time - long before a language is known. It
 * carries `labelKey`s, and the shell resolves them on every render so switching language relabels
 * the nav without a reload.
 *
 * Every key here must have a Spanish counterpart in `../es/app.ts`; the type of that module makes
 * a missing one a build failure.
 */
export const app = {
  'app.route.agentCostConnection': 'Copilot Studio billing connection',
  'app.route.copilotCostConnection': 'Copilot credit history (preview)',
  'app.signOut': 'Sign out',
  'app.signIn.title': "We couldn't verify your sign-in",
  'app.signIn.help': 'Check that your browser allows cookies for this site, then try again.',
  'app.signIn.retry': 'Sign in again',
  'app.signIn.support': "If this keeps happening, close and reopen your browser. If you still can't sign in, contact your administrator.",
  'app.nav.collapse': 'Collapse navigation',
  'app.nav.expand': 'Expand navigation',
  'app.nav.ariaLabel': '{area} navigation',

  // A page that failed to render, shown inside the shell so the navigation still works.
  'app.routeError.title': 'This page could not be shown',
  'app.routeError.body': 'Something went wrong while opening it. Reload to try again, or choose another page from the navigation. If it keeps happening, pass the details below to your administrator.',
  'app.routeError.detail': 'Details: {message}',
  'app.routeError.reload': 'Reload',

  'app.language.label': 'Language',
  'app.language.choose': 'Change language',
  'app.language.current': 'Language: {language}',
  'app.print.buildLabel': 'build {build}',
  'app.print.developmentBuild': 'development build',
  // The pipeline's own label shapes, re-worded around the number on screen (see product.ts).
  'app.buildLabel': 'Build {build}',
  'app.stableBuildLabel': 'Stable build {build}',

  'app.area.insights': 'Insights',
  'app.area.admin': 'Administration',

  'app.navGroup.service': 'Service',
  'app.navGroup.connections': 'Connections',
  'app.navGroup.users': 'Users & scope',
  'app.navGroup.reporting': 'Copilot & reporting',
  'app.workload.copilot': 'Copilot',
  'app.workload.agents': 'Agents',
  'app.workload.apps': 'Apps & licences',
  'app.workload.sharepoint': 'SharePoint & OneDrive',
  'app.workload.teams': 'Teams',

  'app.route.overview': 'Overview',
  'app.route.reports': 'Reports',
  'app.route.teamsExplorer': 'Teams Explorer',
  'app.route.webActivity': 'Web activity',
  'app.route.copilotAdoption': 'Copilot Adoption',
  'app.route.licenceActivity': 'Licence activity',
  'app.route.activityAnalysis': 'Activity analysis',
  'app.route.agentCosts': 'Agent costs',
  'app.route.agentProfile': 'Agent profile',
  'app.route.copilotInvestment': 'Copilot investment',
  'app.route.copilotSpend': 'Copilot spend',
  'app.route.copilotConversations': 'Copilot conversations',
  'app.route.copilotInvestmentAssumptions': 'Copilot investment assumptions',
  'app.route.dlp': 'DLP impact',
  'app.route.health': 'Service health',
  'app.route.installLog': 'Install log',
  'app.route.profiling': 'Profiling',
  'app.route.teamsPermissions': 'Teams permissions',
  'app.route.userLookup': 'User data lookup',
  'app.route.userOrgs': 'User organisations',
  'app.route.userImport': 'User import',
  'app.route.userScope': 'User scope',
  'app.route.globalFilter': 'Report filter',
  'app.route.copilotAuditBackfill': 'Copilot audit backfill',
  'app.route.leadershipCohort': 'Leadership group',
  'app.route.copilotAdoptionSettings': 'Copilot Adoption settings',
  'app.route.configuration': 'Service configuration',
  'app.route.agent365Catalog': 'Agent 365 catalogue',
} as const;

export default app;

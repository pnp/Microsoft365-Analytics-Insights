/**
 * English text for the Agent costs page.
 *
 * Every key here must have a Spanish counterpart in `../es/agentCosts.ts`; the type of that module
 * makes a missing one a build failure.
 */
export const agentCosts = {
  // Shared states and units
  'agentCosts.state.notReported': 'Not reported',
  'agentCosts.state.loadFailed': 'These figures could not be loaded, so none are shown. Refresh to try again.',
  'agentCosts.unit.credits': 'credits',
  'agentCosts.state.withheld': 'Withheld',

  // The privacy floor for a reader without See PII (#844)
  'agentCosts.floor.note':
    'Your access doesn’t include the See PII permission, so the Copilot Studio figures on this page leave out every billed line that Microsoft reported fewer than {count} people on: a figure for so few people could single someone out. Only lines imported before Microsoft’s Copilot Credit usage reports carry a number of people. In a month that has such a line, the lines with no number of people are left out too, so that it can’t be worked out from the tenant’s monthly total. Every other line is shown, including those from the usage reports. The capacity tiles still show the whole tenant’s consumption.',
  'agentCosts.floor.allWithheld':
    'Withheld. Every billed line in this selection is either one that Microsoft reported fewer than {count} people on, or one with no number of people in a month that has such a line, so its figures could single someone out. They are shown only to people with the See PII permission.',

  // Harness values
  'agentCosts.harness.standardOrCopilotChat': 'Standard / Copilot Chat',
  'agentCosts.harness.unrecognisedFeature': 'Unrecognised feature',
  'agentCosts.harness.noFeatureReported': 'No feature reported',

  // Dimensions
  'agentCosts.dimension.credit.agent.label': 'Agent',
  'agentCosts.dimension.credit.agent.hint': 'Which agent the credits were billed against.',
  'agentCosts.dimension.credit.environment.label': 'Environment',
  'agentCosts.dimension.credit.environment.hint': 'The Power Platform environment the agent lives in.',
  'agentCosts.dimension.credit.harness.label': 'Harness',
  'agentCosts.dimension.credit.harness.hint': 'Standard / Copilot Chat or GitHub Copilot. Inferred from the billing feature, because Microsoft does not report it directly.',
  'agentCosts.dimension.credit.feature.label': 'Billing feature',
  'agentCosts.dimension.credit.feature.hint': 'What was charged for - a generative answer, tenant graph grounding, an agent action.',
  'agentCosts.dimension.azure.meter': 'Meter',
  'agentCosts.dimension.azure.service': 'Service',
  'agentCosts.dimension.azure.category': 'Meter category',
  'agentCosts.dimension.azure.resource': 'Resource',
  'agentCosts.dimension.azure.resourceGroup': 'Resource group',
  'agentCosts.dimension.azure.subscription': 'Subscription',
  'agentCosts.dimension.azure.tag': 'Tag value',

  // Page chrome
  'agentCosts.title': 'Agent costs',
  'agentCosts.intro': 'What Microsoft charged for your Copilot Studio agents, broken down as far as the billing data allows - by agent, environment, harness and billing feature, plus Azure spend for the subscriptions you import. Breakdowns only appear once Microsoft actually reports the dimension behind them.',
  'agentCosts.loading': 'Loading agent costs...',
  'agentCosts.window.ariaLabel': 'Reporting period',
  'agentCosts.window.last7Days': 'Last 7 days',
  'agentCosts.window.last30Days': 'Last 30 days',
  'agentCosts.window.last60Days': 'Last 60 days',
  'agentCosts.window.last90Days': 'Last 90 days',
  'agentCosts.window.last180Days': 'Last 180 days',

  // Errors and notices
  'agentCosts.error.summary': 'Could not load the agent cost figures.',
  'agentCosts.error.breakdown': 'Could not load the credit breakdown. Try changing the period or refreshing.',
  'agentCosts.error.detail': 'Could not load the billed lines. Try changing the period or refreshing.',
  'agentCosts.error.azure': 'Could not load the Azure cost breakdown. Try changing the period or refreshing.',
  'agentCosts.error.export': 'Could not export the billed lines.',
  'agentCosts.notice.exportedTruncated': 'Exported the first {rows} of {totalRows} billed lines. Narrow the filters or shorten the period to export the rest.',
  'agentCosts.notice.exportedRows': 'Exported {rows} billed line(s).',
  'agentCosts.warning.copilotStudioImportFailing': 'Copilot Studio credit import is failing.',
  'agentCosts.warning.azureCostImportFailing': 'Azure cost import is failing.',
  'agentCosts.import.reconnectNeeded': 'The billing administrator needs to reconnect: Microsoft no longer accepts the account’s sign-in. In Administration > Copilot Studio billing connection, check the account isn’t disabled or blocked, including by Conditional Access, then reconnect. Azure costs and capacity figures are unaffected.',
  'agentCosts.import.adminRoleRequired': 'Microsoft refused the Copilot Credit usage report (HTTP 403): the connected billing administrator must be a Global Administrator, Power Platform Administrator or Dynamics 365 Administrator. Give the account one of those roles, or reconnect in Administration > Copilot Studio billing connection with an account that has one. Copilot Credits capacity and Azure costs are unaffected.',
  'agentCosts.import.reportsBusy': 'Microsoft’s service protection turned down the request for a Copilot Credit usage report (HTTP 429), so no report was started. The import waits at least as long as Microsoft asked before it requests another; nothing needs doing.',
  'agentCosts.import.reportsUnavailable': 'Microsoft says Copilot Credit usage reports aren’t available for this tenant (HTTP 404), so Copilot Studio usage couldn’t be imported. The reports API is in preview and isn’t offered in sovereign clouds. The import tries again at the next scheduled run.',
  'agentCosts.import.routeRefused':
    'Microsoft refused the Copilot Studio usage routes that earlier versions of this product read (HTTP 403). Microsoft has marked these routes deprecated, and where they were tested they refused every identity tried, including accounts with the Power Platform Administrator role and Microsoft’s own Azure CLI; other customers report the same refusal on a related route. Adding roles or reconnecting doesn’t bring them back. This version reads Microsoft’s Copilot Credit usage reports instead, and the next import replaces this message. Copilot Credits capacity and Azure costs are unaffected.',
  'agentCosts.import.tokenUnavailable': 'Microsoft sign-in was temporarily unavailable, so Copilot Studio usage couldn’t be read. It will be tried again at the next scheduled run; the connection is kept.',
  'agentCosts.import.connectionRequired': 'Copilot Studio usage isn’t being imported because no billing administrator is connected. Connect one in Administration > Copilot Studio billing connection. Capacity figures are unaffected.',
  'agentCosts.import.overlappingAzureScopes': 'Azure costs were not imported because AzureCostScopes overlap or cannot be proven disjoint. Configure non-overlapping subscription or resource-group scopes, or one billing or management-group scope. No billing data was changed.',

  // Server-authored availability messages

  'agentCosts.availability.message.noImports': 'Neither agent cost import is switched on. Ask whoever installed the product to tick "Copilot Studio credits" and/or "Azure costs" in the installer.',
  'agentCosts.availability.message.copilotImportFailing': 'The Copilot Studio credit import is switched on but is failing. If the error says access was refused, reconnect the administrator in Administration > Copilot Studio billing connection. The error was: {error}',
  'agentCosts.availability.message.copilotNoUsage': 'The Copilot Studio credit import ran successfully but found no billed agent usage. That is the expected result for a tenant with no Copilot Studio agents, or none that have consumed credits yet.',
  'agentCosts.availability.message.copilotNotStoredYet': 'The Copilot Studio credit import is switched on but has not stored anything yet. It runs once a day, so allow a cycle before expecting figures.',
  'agentCosts.availability.message.azureImportFailing': 'The Azure cost import is switched on but is failing: {error}',
  'agentCosts.availability.message.azureNoSpend': 'The Azure cost import ran successfully but the query matched no spend. Check the meter filter against a cost export from the same scope - a filter that matches nothing looks exactly like having no spend.',
  'agentCosts.availability.message.azureNotStoredYet': 'The Azure cost import is switched on but has not stored anything yet. Check that a scope is set and allow a cycle before expecting figures.',
  'agentCosts.availability.message.capacityNotUpdating': 'The Copilot Credits capacity snapshot is not updating: {error} Any remaining-capacity figure shown may be out of date.',
  'agentCosts.availability.message.perAgentFromUsageReport': 'Copilot Studio per-agent figures come from Microsoft’s Copilot Credit usage reports (a preview API) - the data the Power Platform admin center shows. Each import refreshes the last four weeks with Microsoft’s latest figures (a day Microsoft reports nothing for keeps what was stored), so recent days can still change, and the capacity tile’s month-to-date total can differ slightly. The reports have no breakdown by person, so nothing on this page is per person.',
  'agentCosts.availability.message.connectionRequired': 'Copilot Studio usage isn’t being imported because no billing administrator is connected. Microsoft only lets a signed-in administrator read it. Connect one in Administration > Copilot Studio billing connection. Capacity figures are unaffected.',
  'agentCosts.availability.message.azureNoPeople': 'Azure costs cannot be attributed to individual people. Azure bills by resource, and no Azure billing report - including the full cost export - records who caused a charge.',
  'agentCosts.availability.message.azureEstimates': 'Azure costs are estimates until Microsoft closes the billing period, which can take a few days after month end. Figures marked as estimates can still change.',

  // Spend summary
  'agentCosts.spend.title': 'Spend in the selected period',
  'agentCosts.spend.importedUtc': 'Imported {when} UTC',
  'agentCosts.kpi.creditsBilled': 'Copilot Credits billed',
  'agentCosts.kpi.creditsBilled.hint': 'Chargeable usage, paid from prepaid credits or pay-as-you-go; not an Azure charge total',
  'agentCosts.kpi.creditsNotCharged': 'Credits not charged',
  'agentCosts.kpi.creditsNotCharged.hint': 'Used but covered by an allowance',
  'agentCosts.kpi.agentsWithSpend': 'Agents with spend',
  'agentCosts.kpi.environments': 'Environments',
  'agentCosts.kpi.unclassifiedHarness': 'Unclassified harness',
  'agentCosts.kpi.unclassifiedHarness.hint': 'Microsoft reported a feature we do not recognise',
  'agentCosts.capacity.availableNow': 'Credits available now',
  'agentCosts.capacity.prepaidUsed': 'Prepaid Copilot Credits used',
  'agentCosts.capacity.usedOfEntitled': '{consumed} of {entitled} used',
  'agentCosts.capacity.status': 'Capacity status',
  'agentCosts.capacity.status.monthToDate': 'Month to date',
  'agentCosts.capacity.status.withinCapacity': 'Within capacity',
  'agentCosts.capacity.status.overage': 'Overage',
  'agentCosts.capacity.status.coveredOverage': 'Covered overage',
  'agentCosts.capacity.consumptionType.monthToDate': 'Month to date',
  'agentCosts.capacity.asAt': 'As at {day}',
  'agentCosts.capacity.payAsYouGo': 'Pay-as-you-go credits',
  'agentCosts.capacity.payAsYouGo.hint': 'Billed on top of pre-purchased capacity',
  'agentCosts.azureSpend.title': 'Azure spend',
  'agentCosts.azureSpend.scopesWithheld': 'Azure costs are withheld because billing scopes may overlap. An administrator must review AzureCostScopes and the stored billing history. No stored billing data has been deleted. Copilot Studio figures are unaffected.',
  'agentCosts.azureSpend.dimension.ariaLabel': 'Break Azure spend down by',
  'agentCosts.azureSpend.meteredUnitsBilled': '{quantity} metered units billed',
  'agentCosts.azureSpend.includesEstimates': 'Includes estimates that can still change',

  // Trend
  'agentCosts.trend.title': 'Credits per day',
  'agentCosts.trend.empty': 'No credit usage in this period.',
  'agentCosts.trend.barTitle': '{day}: {credits} credits',
  'agentCosts.trend.caption': '{from} to {to}, peak {peak} credits in a day',
  'agentCosts.trend.smallDaysLeftOut':
    'Days on which every billed line was left out aren’t shown: lines that Microsoft reported fewer than {count} people on, and lines with no number of people in the same month.',

  // Filters
  'agentCosts.filters.title': 'Narrow the per-agent figures',
  'agentCosts.filter.agent': 'Agent',
  'agentCosts.filter.agent.all': 'All agents',
  'agentCosts.filter.environment': 'Environment',
  'agentCosts.filter.environment.all': 'All environments',
  'agentCosts.filter.harness': 'Harness',
  'agentCosts.filter.harness.all': 'All harnesses',
  'agentCosts.filter.billingFeature': 'Billing feature',
  'agentCosts.filter.billingFeature.all': 'All features',
  'agentCosts.filter.searchAgentName': 'Search agent name',
  'agentCosts.filter.searchAgentName.placeholder': 'Agent name or ID',

  // Credit breakdown
  'agentCosts.breakdown.title': 'Where the credits went',
  'agentCosts.breakdown.hiddenRows': 'Showing the top {count} of this period\u0027s spend. Shares are of the full {credits} credits, so they will not add up to 100%.',
  'agentCosts.breakdown.withheldRow.one':
    'One more, all of whose billed lines were left out (fewer than {min} people, or no number of people in a month with such a line)',
  'agentCosts.breakdown.withheldRow.other':
    '{count} more, each with all of its billed lines left out (fewer than {min} people, or no number of people in a month with such a line)',

  // Billed-line detail
  'agentCosts.detail.title': 'Every billed line',
  'agentCosts.detail.description': 'One row per day, agent and billing dimension - the most detailed view Microsoft\u0027s billing data allows. Click a column heading to sort.',
  'agentCosts.detail.exportPage': 'Export this page',
  'agentCosts.detail.exporting': 'Exporting...',
  'agentCosts.detail.exportAllRows': 'Export all {rows} rows',
  'agentCosts.detail.empty': 'No billed lines match the current filters.',
  'agentCosts.detail.smallLinesLeftOut':
    'Billed lines that Microsoft reported fewer than {count} people on, and lines with no number of people in the same month, aren\u2019t listed, counted or exported.',
  'agentCosts.export.pageFilename': 'agent-credits-{from}-to-{to}-page{page}.csv',
  'agentCosts.export.filteredFilename': 'agent-credits-{from}-to-{to}-filtered.csv',

  // Tables and paging
  'agentCosts.table.value': 'Value',
  'agentCosts.table.creditsBilled': 'Credits billed',
  'agentCosts.table.share': 'Share',
  'agentCosts.table.notCharged': 'Not charged',
  'agentCosts.table.daysWithUsage': 'Days with usage',
  'agentCosts.table.daysWithUsageWhat': 'The number of days on which Microsoft reported any Copilot Studio credit use, including days on which none of it was billed.',
  'agentCosts.table.day': 'Day',
  'agentCosts.table.agent': 'Agent',
  'agentCosts.table.environment': 'Environment',
  'agentCosts.table.harness': 'Harness',
  'agentCosts.table.billingFeature': 'Billing feature',
  'agentCosts.table.credits': 'Credits',
  'agentCosts.table.cost': 'Cost',
  'agentCosts.table.quantity': 'Quantity',
  'agentCosts.table.final': 'Final?',
  'agentCosts.pager.previous': 'Previous',
  'agentCosts.pager.next': 'Next',
  'agentCosts.pager.pageOfBilledLines': 'Page {page} of {totalPages} \u00b7 {rows} billed lines',

  // Azure spend
  'agentCosts.azureSpend.description': 'Daily costs from Microsoft Cost Management for the scopes this deployment is configured to read. Only the date range applies here - the Copilot filters above do not. Azure bills by resource, so these figures cannot be attributed to individual people.',
  'agentCosts.azureSpend.empty.noCosts': 'No Azure costs stored for this period.',
  'agentCosts.azureSpend.empty.importOff': 'The Azure cost import is switched off.',
  'agentCosts.azureSpend.estimate': 'Estimate - can still change',
  'agentCosts.azureSpend.final': 'Final - billing period closed',
} as const;

export default agentCosts;

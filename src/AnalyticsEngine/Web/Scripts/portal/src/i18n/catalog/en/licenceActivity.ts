/**
 * English text for the Licence activity page and its panels.
 *
 * Every key here must have a Spanish counterpart in `../es/licenceActivity.ts`; the type of that module
 * makes a missing one a build failure.
 */
export const licenceActivity = {
  'licenceActivity.users.workloadActivity': '{workload} activity',
  'licenceActivity.licenceFallbackName': 'Licence {id}',
  // Shared vocabulary
  'licenceActivity.common.unknown': 'Unknown',
  'licenceActivity.common.notMeasured': 'Not measured',
  'licenceActivity.common.source': 'Source:',
  'licenceActivity.common.lastImported': 'Last imported {date}',
  'licenceActivity.common.dataFrom': 'Data from {from} \u2013 {to}',
  'licenceActivity.common.measurementsTaken': '{observed} of {expected} measurements taken',
  'licenceActivity.common.peopleCouldNotBeMatched': "{count} people couldn't be matched",
  'licenceActivity.common.service': 'Service',
  'licenceActivity.common.licence': 'Licence',
  'licenceActivity.common.peopleAssigned': 'People assigned',
  'licenceActivity.common.people': 'People',
  'licenceActivity.common.department': 'Department',
  'licenceActivity.common.country': 'Country',
  'licenceActivity.common.average': 'Average',
  'licenceActivity.common.lastActive': 'Last active',
  'licenceActivity.common.activity': 'Activity',
  'licenceActivity.common.data': 'Data',
  'licenceActivity.common.apply': 'Apply',
  'licenceActivity.common.refresh': 'Refresh',
  'licenceActivity.common.search': 'Search',
  'licenceActivity.common.previous': 'Previous',
  'licenceActivity.common.next': 'Next',
  'licenceActivity.note.userMetadataRequired': 'This report needs the user details import turned on, so that licences can be matched to the people who hold them. Ask whoever installed the product to tick "User Entra ID extended metadata" in the installer. The tab stays visible in the meantime.',
  'licenceActivity.note.privacy': 'People are identified by their sign-in address. Staff names are not collected, so search and the user lists show the sign-in address instead. Department and country come from your directory.',
  'licenceActivity.note.assignmentCaveat': 'Past activity is shown against who holds each licence today, not who held it at the time. One person can hold several licences, so adding the assignment figures together will count some people twice. Assigned licences are not the same as the number of licences you have bought.',
  'licenceActivity.note.interpretationCaveat': "Activity by someone who holds a licence does not prove that this licence is what enabled it. These figures do not measure productivity, return on investment or compliance, and are not enough on their own to justify removing anyone's licence.",
  'licenceActivity.note.activityMethod': "Activity levels describe how many of the period's weeks someone was active in: No activity = none, Low = under a quarter, Moderate = a quarter to under three quarters, High = three quarters or more. A week is only counted when every one of its days was imported; where a week could not be measured in full the level is Unknown, not zero. Copilot is measured from Microsoft's 7-day Copilot report, read at the end of each Monday-to-Sunday week, so it needs dates that run from a Monday to a Sunday, as the 7- and 28-day presets do. Where those readings don't cover the dates, 28 days that exactly match Microsoft's 28-day Copilot report are measured from that report instead: it counts days rather than weeks, so its levels compare the days Copilot was used with the period's working days (20 in 28). Other dates, including the 90- and 180-day presets, leave Copilot Unknown.",
  // LicenceActivityRules.Notes (C#): the overview and users drill-down notes, verbatim. serverNotes.ts
  // recognises each by exact match, so these must stay identical to the server's sentences.
  'licenceActivity.note.noLicences': 'No licences have been imported yet.',
  'licenceActivity.note.nobodyHoldsALicence': 'Licences have been imported, but nobody in this selection currently holds one.',
  'licenceActivity.note.noDisplayNames': "Staff names aren't collected by this product, so people are listed by their sign-in address. Search also checks their stored email address.",
  'licenceActivity.note.demographicsCapped': 'The department and country breakdowns show only the 50 largest of each.',
  'licenceActivity.note.usageReportsGroupFiltered': 'This deployment only collects Microsoft 365 usage for people in particular Entra groups, but its licence list can still include people outside them who were imported before the restriction was set. Anyone without recorded activity is shown as Unknown rather than as doing nothing, because they may never have been measured.',
  'licenceActivity.note.rankingMethod': 'The most and least active lists rank people by how often they were active in the chosen service, then by their average activity, then by when they were last active. In the most active list, people with recorded activity across a fully measured period come first, then people with recorded activity whose period was only partly measured, then people measured across the whole period as doing nothing at all. Anyone whose activity could not be measured is left out of the least active list rather than being assumed inactive.',
  'licenceActivity.note.nobodyRankable': 'Nobody could be ranked for this service and date range: there is no recorded activity, and no complete measurement proving there was none.',
  'licenceActivity.note.forService': '{service}: {message}',

  // Activity bands and coverage statuses
  'licenceActivity.band.high': 'High',
  'licenceActivity.band.moderate': 'Moderate',
  'licenceActivity.band.low': 'Low',
  'licenceActivity.band.zero': 'No activity',
  'licenceActivity.band.unknown': 'Unknown',
  'licenceActivity.band.description.high': 'Active in three quarters or more of the weeks that were measured.',
  'licenceActivity.band.description.moderate': 'Active in a quarter to under three quarters of the weeks that were measured.',
  'licenceActivity.band.description.low': 'Active in under a quarter of the weeks that were measured, but active in at least one.',
  'licenceActivity.band.description.zero': 'Complete reporting data shows no activity in any week for this user and period. Every week was measured in full.',
  'licenceActivity.band.description.unknown':
    'At least one week could not be measured in full, so there is not enough reporting data to determine activity for this user and period. Reports or user rows may be missing, coverage may be incomplete, or usage counters may be unavailable. This is not evidence of no activity.',
  'licenceActivity.band.copilotCoverageNote':
    'The official Copilot usage report covers Copilot-licensed users only. These charts can also include people with other licences, so someone without a Copilot licence may appear as Unknown rather than inactive. Unknown alone does not tell you whether someone has a Copilot licence.',
  'licenceActivity.band.method':
    "Activity levels describe how many of the period's weeks someone was active in: High = three quarters or more, Moderate = a quarter to under three quarters, Low = under a quarter, No activity = none. A week is only counted when every one of its days was imported; where a week could not be measured in full the level is Unknown, not zero. Copilot is read from Microsoft's 7-day report at the end of each Monday-to-Sunday week, so it needs dates that run from a Monday to a Sunday; where only its 28-day report matches the dates, Copilot's level compares the days it was used with the period's working days (20 in 28).",
  'licenceActivity.status.available.label': 'Available',
  'licenceActivity.status.available.explanation': 'Measured across the whole period.',
  'licenceActivity.status.partial.label': 'Partial',
  'licenceActivity.status.partial.explanation': 'Part of this period could not be measured in full, so activity here may be understated.',
  'licenceActivity.status.missingCoverage.label': 'Missing coverage',
  'licenceActivity.status.missingCoverage.explanation':
    'Part of the chosen period has no measurement behind it, so nobody can be shown as inactive for this service.',
  'licenceActivity.status.unmatchableIdentity.label': 'Identities could not be matched',
  'licenceActivity.status.unmatchableIdentity.explanation':
    'Microsoft hid the identities in this report, so its activity cannot be tied back to the people holding the licence.',
  'licenceActivity.status.notImported.label': 'Not imported',
  'licenceActivity.status.notImported.explanation': 'This service\u2019s usage data has never been collected on this deployment.',
  'licenceActivity.status.disabled.label': 'Import switched off',
  'licenceActivity.status.disabled.explanation': 'Collection for this service is switched off in the installer.',
  'licenceActivity.status.unknown.label': 'Unknown',
  'licenceActivity.status.unknown.explanation': 'Not measured for this person \u2013 which is not the same as measured as no activity.',

  // Source and sampling labels
  'licenceActivity.source.microsoftGraphUsageReport': 'Microsoft 365 usage reports',
  'licenceActivity.source.microsoftGraphCopilotUsageReport': 'Microsoft 365 Copilot usage report',
  'licenceActivity.source.copilotAudit': 'Copilot audit log',
  'licenceActivity.source.copilotInteractions': 'Copilot chat history',
  'licenceActivity.granularity.weeklySupportingSnapshot': 'one reading per week',
  'licenceActivity.granularity.singleRollingWindow': 'a single rolling report',
  'licenceActivity.granularity.weeklySampleOfRolling7DayReport': 'one 7-day report read per week',
  'licenceActivity.granularity.eventPositiveOnly': 'recorded activity only',
  'licenceActivity.granularity.unknown': 'not applicable',
  'licenceActivity.measure.m365.teams': 'Teams messages and meetings counted by Microsoft, averaged across the readings',
  'licenceActivity.measure.m365.outlook': 'emails sent and read counted by Microsoft, averaged across the readings',
  'licenceActivity.measure.m365.files': 'files viewed or edited counted by Microsoft, averaged across the readings',
  'licenceActivity.measure.m365.published': 'counts published by Microsoft',
  'licenceActivity.measure.copilot.microsoftReportPrompts': 'Copilot prompts counted by Microsoft, averaged across the readings',
  'licenceActivity.measure.copilot.singleRollingReport': 'Copilot prompts and days used, from one rolling report',
  'licenceActivity.measure.copilot.recordedActivity': 'recorded Copilot activity only',
  'licenceActivity.measure.copilot.auditActiveWeeks': 'Copilot use counted per active week',
  'licenceActivity.measure.copilot.interactionActiveWeeks': 'Copilot activity counted per active week',
  'licenceActivity.coverageMessage.m365.disabled': 'The Microsoft 365 usage-report import is switched off, so nothing can be measured for this service. That is not the same as nobody using it.',
  'licenceActivity.coverageMessage.m365.available': "Every day of every week in the period was imported from Microsoft's published reports. Someone counts as active in a week if Microsoft recorded activity for them in that week. Because those reports list only the people who were active, a fully measured week with nothing recorded for someone means they did nothing - not that they could not be measured. The published counts are averaged across the weeks, never added up and never presented as a daily total.",
  'licenceActivity.coverageMessage.m365.partial': "At least one week in the period is missing a day of Microsoft's reports. Those weeks cannot prove either activity or inactivity, so activity levels stay Unknown and nobody is listed as least active for this service.",
  'licenceActivity.coverageMessage.m365.unsettled': 'The end of the selected period is still within the reporting-settlement delay. Weeks ending in that delay are not used yet, even if all their daily reports have arrived. This does not indicate an import failure. Activity levels stay Unknown and nobody is listed as least active for this service.',
  'licenceActivity.coverageMessage.m365.partialUnsettled': 'At least one report day outside the reporting-settlement delay is missing, and the end of the selected period is still within that delay. Incomplete or unsettled weeks cannot establish activity levels for the whole period, so activity levels stay Unknown and nobody is listed as least active for this service.',
  'licenceActivity.coverageMessage.m365.notImported': 'Collection is switched on for this service, but no report has arrived yet.',
  'licenceActivity.coverageMessage.m365.missingCoverage': 'No week in the dates you selected was imported in full.',
  'licenceActivity.coverageMessage.copilotReport.available': "Microsoft's most recent 7-day Copilot report was read once per week; where those reports overlap the counts are averaged, never added up. People Microsoft did not list, and older reports that predate the current counters, stay Unknown. Microsoft only reports on people who hold a Copilot licence.",
  'licenceActivity.coverageMessage.copilotReport.partial': 'At least one week in the period has no Copilot reading on its end date. Earlier readings are still shown as evidence, but activity levels stay Unknown and nobody is listed as least active for Copilot.',
  'licenceActivity.coverageMessage.copilotReport.partialWeekStart': "Every whole week has its Copilot reading, but the dates you selected start part-way through a week. Each of Microsoft's 7-day Copilot reports covers a whole Monday-to-Sunday week, so the days before the first Monday can't be measured. The readings are still shown as evidence, but activity levels stay Unknown and nobody is listed as least active for Copilot. Dates that start on a Monday can be measured in full.",
  'licenceActivity.coverageMessage.copilotReport.singleWindowAvailable': "The dates you selected match one of Microsoft's rolling Copilot reports exactly. That report counts the days Copilot was used, not the weeks, so activity levels compare those days with the working days in the period (20 in 28 days, with any more counted as 20). People Microsoft did not list, and reports that do not record days used, stay Unknown. Microsoft only reports on people who hold a Copilot licence.",
  'licenceActivity.coverageMessage.copilotReport.singleWindowLonger': 'Microsoft only published a longer rolling report inside the dates you selected. It is shown here with the dates it really covers, but activity levels stay Unknown for your custom range.',
  'licenceActivity.coverageMessage.copilotReport.unmatchableIdentity': "Microsoft's Copilot usage report hid every person's identity, so its activity cannot be tied back to the people holding the licence. To fix this, turn off 'Display concealed user, group and site names in all reports' in the Microsoft 365 admin centre (Settings > Org settings > Reports).",
  'licenceActivity.coverageMessage.copilotReport.notImported': "Microsoft's per-person Copilot usage report has never been collected on this deployment.",
  'licenceActivity.coverageMessage.copilotReport.failed': "The last attempt to collect Microsoft's per-person Copilot usage report failed, so Copilot activity is unknown rather than zero.",
  'licenceActivity.coverageMessage.copilotReport.missingCoverage': "None of Microsoft's Copilot usage reports fits entirely inside the dates you selected.",
  'licenceActivity.coverageMessage.copilotAudit.unmatchableIdentity': "Microsoft's Copilot report hid every person's identity, so Copilot audit records are used instead. They prove who DID use Copilot, but cannot prove that anybody else did not.",
  'licenceActivity.coverageMessage.copilotAudit.partial': 'Copilot audit records prove who DID use Copilot, but nothing confirms that every Copilot event was captured, so anyone absent stays Unknown rather than inactive.',
  'licenceActivity.coverageMessage.copilotAudit.missingCoverage': 'Copilot audit records exist, but none fall inside the dates you selected. That is not the same as nobody using Copilot.',
  'licenceActivity.coverageMessage.copilotInteractions.unmatchableIdentity': "Microsoft's Copilot report hid every person's identity, so Copilot chat history is used instead. It proves who DID use Copilot, but cannot prove that anybody else did not.",
  'licenceActivity.coverageMessage.copilotInteractions.partial': 'Copilot chat history proves who DID use Copilot, but nothing confirms the history is complete for everybody, so anyone absent stays Unknown rather than inactive.',
  'licenceActivity.coverageMessage.copilotInteractions.missingCoverage': 'Copilot chat history exists, but none of it falls inside the dates you selected. That is not the same as nobody using Copilot.',
  'licenceActivity.coverageMessage.copilot.notImported': 'Collection is switched on for Copilot, but no Copilot activity has arrived for these dates yet.',
  'licenceActivity.coverageMessage.copilot.disabled': 'Copilot collection is switched off on this deployment, so nothing can be measured. That is not the same as nobody using Copilot.',

  // ActivityCoverageHelp
  'licenceActivity.activityCoverage.summary':
    'Unknown means insufficient data, not no activity. No activity means complete reporting data shows no usage.',
  'licenceActivity.activityCoverage.whyUnknown': 'Why is activity Unknown?',
  'licenceActivity.activityCoverage.recordedEventsOnly':
    'When the source contains only recorded events, finding no events does not prove that the person was inactive.',
  'licenceActivity.activityCoverage.showSourcesHelp':
    'Under Where these figures come from, select Show data sources for the source, reporting dates and import status for each service.',

  // Coverage and data sources
  'licenceActivity.coverage.title': 'Where these figures come from',
  'licenceActivity.coverage.preparedHeld': 'Prepared {prepared} ({age}); held for up to {expires}',
  'licenceActivity.coverage.noSourceInfo': 'No source information was reported for these figures.',
  'licenceActivity.coverage.mostRecentDataDaysOld': 'most recent data is {days} days old',
  'licenceActivity.coverage.coversDays': 'covers {days} days',
  'licenceActivity.dataSource.servicesMeasuredAria': '{available} of {total} services measured in full',
  'licenceActivity.dataSource.prepared': '\u00b7 prepared {age}',
  'licenceActivity.dataSource.hide': 'Hide data sources',
  'licenceActivity.dataSource.show': 'Show data sources',

  // Date range
  'licenceActivity.dateRange.preset.lastSettledWeek': 'Last settled week',
  'licenceActivity.dateRange.preset.last4FullySettledWeeks': 'Last 4 fully settled weeks',
  'licenceActivity.dateRange.preset.last90SettledDays': 'Last 90 settled days',
  'licenceActivity.dateRange.preset.last180SettledDays': 'Last 180 settled days',
  'licenceActivity.dateRange.customRange': 'Custom range',
  'licenceActivity.dateRange.daysEnding': '{days} days ending {date}',
  'licenceActivity.dateRange.from': 'From',
  'licenceActivity.dateRange.startDate': 'Start date',
  'licenceActivity.dateRange.to': 'To',
  'licenceActivity.dateRange.endDate': 'End date',
  'licenceActivity.dateRange.error.enterBothDates': 'Enter both a start and end date.',
  'licenceActivity.dateRange.error.earliestSupportedDate': 'The earliest supported date is {date}.',
  'licenceActivity.dateRange.error.startOnOrBeforeEnd': 'The start date must be on or before the end date.',
  'licenceActivity.dateRange.error.endBeforeToday':
    'The end date must be before today (reporting covers whole past days).',
  'licenceActivity.dateRange.error.rangeAtLeastDays': 'The range must be at least {days} days.',
  'licenceActivity.dateRange.error.rangeNoLongerThanDays': 'The range cannot be longer than {days} days.',

  // Overview headline figures
  'licenceActivity.overview.peopleWithLicence': 'People with a licence',
  'licenceActivity.overview.countingEachPersonOnce': 'in this selection, counting each person once',
  'licenceActivity.overview.assignedMany': 'assigned, each measured separately',
  'licenceActivity.overview.licencesHeld': 'Licences held',
  'licenceActivity.overview.licencesNobodyHolds': 'plus {count} that nobody holds',
  'licenceActivity.overview.scoreAcrossEveryone': 'across everyone holding a licence',

  // Assignments and demographic breakdowns
  'licenceActivity.assignments.empty': 'No licence assignments were found for this selection.',
  'licenceActivity.assignments.showingOf': 'Showing {shown} of {total}.',
  'licenceActivity.assignments.filterPlaceholder': 'Filter by licence name or code',
  'licenceActivity.assignments.filterAria': 'Filter licences',
  'licenceActivity.assignments.noMatches': 'No licences match \u201c{filter}\u201d.',
  'licenceActivity.demographics.description':
    'People with any imported licence, not necessarily a licence for every service, by {segment}, largest first.',
  'licenceActivity.demographics.capped':
    'Showing only the {count} largest by number of people assigned \u2014 this is not the full list.',
  'licenceActivity.demographics.unknownBucket': 'Unknown',
  'licenceActivity.demographics.otherRow.one': '1 smaller group, combined',
  'licenceActivity.demographics.otherRow.other': '{count} smaller groups, combined',
  'licenceActivity.demographics.otherNote':
    'Groups of fewer than {count} people are combined into one row, so that nobody can be singled out.',

  // What a reader without See PII sees in place of a handful of people's activity
  'licenceActivity.withheld.cell': 'Hidden: fewer than {count} people hold this licence',
  'licenceActivity.withheld.detail':
    'Fewer than {count} people hold this licence, so how much they use their services is hidden to protect their privacy.',
  'licenceActivity.withheld.revealsFewPeople.cell':
    'Hidden: with the other figures in this table, it would reveal the activity of fewer than {count} people',
  'licenceActivity.withheld.revealsFewPeople.detail':
    'Enough people hold this licence, but with the other figures in this report its figures would reveal how much fewer than {count} people use their services, so they are hidden to protect those people\u2019s privacy.',
  'licenceActivity.withheld.other.cell': 'Hidden to protect the privacy of the people who hold it',
  'licenceActivity.withheld.other.detail':
    'How much the people holding this licence use their services is hidden to protect their privacy.',
  'licenceActivity.suppressed.title': 'Figures hidden',
  'licenceActivity.suppressed.body':
    'So few people hold a licence in this selection that every figure would describe individuals, so the figures are hidden to protect their privacy.',

  // Workload distributions
  'licenceActivity.distribution.activeOfMeasured': '{active} of {measured} active ({rate})',
  'licenceActivity.distribution.aria': '{label} activity distribution',
  'licenceActivity.distribution.noActivity': 'No activity is available for this licence.',
  'licenceActivity.distribution.activeCountExplanation':
    'The "active" count is everyone with any measured activity, out of the people whose whole period could be measured.',
  'licenceActivity.distribution.bandTitle': '{label}: {count}. {description}',
  'licenceActivity.distribution.bandLegendLabel': '{label} {count}',

  // Users drill-down and table
  'licenceActivity.users.sort.mostActive': 'Most active first',
  'licenceActivity.users.sort.leastActive': 'Least active first',
  'licenceActivity.users.sort.mostRecentlyActive': 'Most recently active',
  'licenceActivity.users.sort.longestSinceActive': 'Longest since active',
  'licenceActivity.users.sort.upnAsc': 'Sign-in address (A\u2013Z)',
  'licenceActivity.users.sort.upnDesc': 'Sign-in address (Z\u2013A)',
  'licenceActivity.users.topCountAria': 'Number of people in each list',
  'licenceActivity.users.holdLicenceChooseService':
    '{count} people hold this licence. Choose a service to rank them by how much they use it.',
  'licenceActivity.users.holdAnyLicenceChooseService':
    '{count} people hold at least one licence. Choose a service to find your most and least active people, whichever licence they hold.',
  'licenceActivity.users.showTop': 'Show top',
  'licenceActivity.users.ofEach': 'of each',
  'licenceActivity.users.refreshAria': 'Refresh the list',
  'licenceActivity.users.clearSearch': 'Clear search and try again',
  'licenceActivity.users.incompleteWarning':
    'People with recorded activity still appear as most active; nobody is listed as least active for this service.',
  'licenceActivity.users.loading': 'Loading people...',
  'licenceActivity.users.mostActive': 'Most active',
  'licenceActivity.users.topN': 'top {count}',
  'licenceActivity.users.leastActive': 'Least active',
  'licenceActivity.users.bottomN': 'bottom {count}',
  'licenceActivity.users.everyoneWithLicence': 'Everyone with this licence',
  'licenceActivity.users.everyoneWithAnyLicence': 'Everyone holding a licence',
  'licenceActivity.users.peopleCount': '{count} people',
  'licenceActivity.users.noStaffNames':
    'Staff names aren\u2019t collected by this product, so people are listed and searched by their sign-in address.',
  'licenceActivity.users.searchPlaceholder': 'Search by sign-in address',
  'licenceActivity.users.searchAria': 'Search users',
  'licenceActivity.users.sortAria': 'Sort users',
  'licenceActivity.users.showingRange': 'Showing {from}\u2013{to} of {total} people',
  'licenceActivity.users.pageOf': 'Page {page} of {totalPages}',
  'licenceActivity.users.rankUnavailableIncomplete':
    "{workload} activity isn't fully measured, so people can't be ranked here - see the note above.",
  'licenceActivity.users.rankUnavailableEmpty': 'Nobody can be ranked for this service.',
  'licenceActivity.users.noSearchMatches': 'Nobody matches your search.',
  'licenceActivity.users.nobodyToShow': 'Nobody to show for this selection.',
  'licenceActivity.users.couldNotLoad': "Couldn't load the people holding this licence.",
  'licenceActivity.users.expandAria': 'Expand',
  'licenceActivity.users.everyServiceFor': 'Every service for {user}',
  'licenceActivity.users.whereItComesFrom': 'Where it comes from',
  'licenceActivity.users.activeMeasuredExpected': 'Active / measured (expected)',
  'licenceActivity.users.person': 'Person',
  'licenceActivity.users.averageActions': 'Average actions',
  'licenceActivity.users.activeMeasured': 'Active / measured',
  'licenceActivity.users.showAllServicesFor': 'Show all services for {user}',
  'licenceActivity.users.accountDisabled': 'Account disabled',
  'licenceActivity.users.samplesMeasured': '{observed} of {expected} measured',
  'licenceActivity.users.activeObservedOfExpected': '{base} of {expected}',

  // Page
  'licenceActivity.page.title': 'Licence activity',
  'licenceActivity.page.preview': 'Preview',
  'licenceActivity.page.intro':
    'Which licences are assigned, and how much the people who hold them actually use each Microsoft 365 service. Compare licences side by side by their adoption score and service by service, then find your most and least active people. Missing or incomplete reporting data is shown as "Unknown", not proof of no activity.',
  'licenceActivity.page.previewNote':
    "This report is in preview. Figures are kept for up to 5 minutes before being worked out again, so a very recent import may not appear straight away, and the first look at a new date range takes longer. Nothing here is a judgement of anyone's productivity, or a recommendation to take a licence away \u2014 it is evidence of activity only.",
  'licenceActivity.page.checkingAvailability': 'Checking availability...',
  'licenceActivity.page.availabilityFailed': 'Failed to check licence activity availability.',
  'licenceActivity.page.reload': 'Reload',
  'licenceActivity.page.notAvailable': 'Licence activity reporting is not available on this deployment.',
  'licenceActivity.page.reportingWindow': 'Reporting window',
  'licenceActivity.page.filterByDepartment': 'Filter by department',
  'licenceActivity.page.allDepartments': 'All departments',
  'licenceActivity.page.recentOptionsHidden': 'Showing up to {count} recent options; some may be hidden.',
  'licenceActivity.page.filterByCountry': 'Filter by country',
  'licenceActivity.page.allCountries': 'All countries',
  'licenceActivity.page.demographicFilterNeedsSeePii':
    'Filtering by department or country needs the {role} app role, because a filter can narrow the figures down to a single person.',
  'licenceActivity.page.exportSummaryAndPeopleTooltip':
    'An Excel copy of the summary plus the exact people currently listed in the People tab. Built from the figures already on screen, so it matches what you can see.',
  'licenceActivity.page.exportSummaryTooltip':
    'An Excel copy of the licence and service summary (totals only). Built from the figures already on screen.',
  'licenceActivity.page.exportUnavailableTooltip': 'Available once the report has loaded.',
  'licenceActivity.page.exporting': 'Exporting...',
  'licenceActivity.page.exportToExcel': 'Export to Excel',
  'licenceActivity.page.exportFailed': "Couldn't export the workbook.",
  'licenceActivity.page.tryAgain': 'Try again',
  'licenceActivity.page.loading': 'Loading licence activity...',
  'licenceActivity.page.overviewFailed': 'Failed to load the licence activity overview.',
  'licenceActivity.page.tabLicences': 'Licences',
  'licenceActivity.page.tabByDemographic': 'By department & country',
  'licenceActivity.page.tabPeople': 'People',
  'licenceActivity.page.activityByService': 'Activity by service',
  'licenceActivity.page.activityByServiceSubtitle':
    'Each Microsoft 365 service on its own, read against everyone holding a licence or against another licence',
  'licenceActivity.page.activityByDemographic': 'Activity by department and country',
  'licenceActivity.page.activityByDemographicSubtitle':
    'Where the licences sit in the organisation, and how much they are being used',
  'licenceActivity.page.demographicCapped':
    'The department and country lists are capped, so they may not show every one.',
  'licenceActivity.page.byDepartment': 'By department',
  'licenceActivity.page.byCountry': 'By country',
  'licenceActivity.page.noDemographicBreakdown':
    'No department or country breakdown is available for this selection.',
  'licenceActivity.page.peopleTitle': 'Most and least active people',
  'licenceActivity.page.peopleSubtitle': "Who is and isn't using their licences - across everyone holding a licence, or for one licence",

  // Licence scope: everyone holding a licence, or one licence
  'licenceActivity.scope.allLicensedUsers': 'Everyone holding a licence',
  'licenceActivity.scope.allLicensedUsersCaption': 'Each person counted once, whichever licences they hold',
  'licenceActivity.scope.optionWithCount': '{name} ({count})',

  // Licence comparison table and adoption score
  'licenceActivity.compare.title': 'Compare licences',
  'licenceActivity.compare.description':
    'Sort by any column to find the licences whose holders use each service the most and the least. Select a licence to see its services below.',
  'licenceActivity.compare.sortBy': 'Sort by {column}',
  'licenceActivity.compare.hideEmpty': 'Hide licences nobody holds ({count})',
  'licenceActivity.compare.rateTitle': '{rate} of the holders measured for {service} were active',
  'licenceActivity.compare.adoptionScore': 'Adoption score',
  'licenceActivity.compare.adoptionScoreWhat':
    'How much the people holding a licence use their Microsoft 365 services, from 0 to 100, so that licences of very different sizes can be compared with each other.',
  'licenceActivity.compare.adoptionScoreHow':
    'The average share of measured weeks in which the holders were active, across every service that could be measured for them, with each service counting equally. 100 means every holder used every measured service in every week of the period; 0 means no recorded activity at all. A service that could not be measured for someone is left out of their score rather than counted as unused. It measures use, not value or productivity.',
  'licenceActivity.compare.adoptionScoreFormula':
    'Adoption score = 100 \u00d7 average of (weeks active \u00f7 weeks measured)\n(over every holder and every service that could be measured, each service counting once)',
  'licenceActivity.compare.scoreAria': 'Adoption score {score} out of 100',
  'licenceActivity.compare.scoreWithBaselineAria':
    'Adoption score {score} out of 100; everyone holding a licence scores {baseline}',
  'licenceActivity.compare.compareWith': 'Compare with',
  'licenceActivity.compare.comparisonBarAria': '{label} activity distribution for {comparison}',
  'licenceActivity.compare.comparisonRate': '{comparison}: {rate} active',
  'licenceActivity.compare.comparisonNotMeasured': '{comparison}: not measured',
  'licenceActivity.compare.points': '{points} pts',
  'licenceActivity.compare.rank': 'Ranks {rank} of {of} licences for {service}',

  // The selected licence's (or everyone's) detail
  'licenceActivity.detail.showPeople': 'See who holds it',
  'licenceActivity.detail.showChampions': 'See the most active people',
  'licenceActivity.detail.holdThisLicence': 'hold this licence',
  'licenceActivity.detail.holdAnyLicence': 'hold at least one licence',
  'licenceActivity.detail.scoreAgainstEveryone': 'Everyone holding a licence: {score}',
  'licenceActivity.detail.scoreOutOf100': 'out of 100',
  'licenceActivity.detail.scoreRank': 'ranks {rank} of {of} licences',
  'licenceActivity.detail.servicesFor': 'Each service for {name}',
} as const;

export default licenceActivity;

/**
 * English text for the Agent profile page: one agent's usage, people and costs (milestone 28).
 *
 * Every key here must have a Spanish counterpart in `../es/agentProfile.ts`; the type of that module
 * makes a missing one a build failure.
 */
export const agentProfile = {
  'agentProfile.title': 'Agent profile',
  'agentProfile.intro':
    'How one agent was used and what it was billed in the period you choose. The agent is identified by its id, not its name, so a renamed agent keeps its history.',
  'agentProfile.period': '{from} to {to} (UTC)',

  'agentProfile.window.ariaLabel': 'Period',
  'agentProfile.window.last7Days': 'Last 7 days',
  'agentProfile.window.last28Days': 'Last 28 days',
  'agentProfile.window.last90Days': 'Last 90 days',
  'agentProfile.window.last180Days': 'Last 180 days',

  // What the stored rows say about the agent
  'agentProfile.identity.origin': 'Origin',
  'agentProfile.identity.kind': 'Kind',
  'agentProfile.identity.agentId': 'Agent id',
  'agentProfile.identity.otherNames': 'Also recorded as',
  'agentProfile.identity.otherNames.what':
    'Older imports stored this agent under other names. They share its id, so every figure on this page includes them.',

  // Opened with no agent named
  'agentProfile.noAgent.title': 'No agent chosen',
  'agentProfile.noAgent.body':
    'A profile describes one agent. Open one from the agent inventory on the {adoption} page, or from the breakdown by agent on the {costs} page.',

  // Usage
  'agentProfile.usage.title': 'Usage',
  'agentProfile.usage.loading': 'Loading how the agent was used…',
  'agentProfile.usage.notFound':
    'No Copilot interaction record names an agent with this id, so there is no usage to show. Billing can carry an id that interaction records don’t: any Copilot Studio credits billed under this id are shown below.',
  'agentProfile.usage.withheld':
    'Fewer than {count} people used this agent in this period, or none could be matched to its turns, so its usage is withheld rather than shown: figures for so few people could single someone out. They are shown only to people with the See PII permission.',
  'agentProfile.usage.none': 'No counted turns were imported for this period.',
  'agentProfile.usage.noneScoped': 'No counted turns were imported for this period for the people the global filter selects.',

  'agentProfile.kpi.turns': 'Counted turns',
  'agentProfile.kpi.turns.what':
    'How many times people used this agent in the period. A prompt and the agent’s answer are one turn.',
  'agentProfile.kpi.turns.how':
    'Copilot interaction records that name this agent, counted as every agent report counts them: a turn recorded twice counts once, and a maker trying the agent out in the Copilot Studio test pane doesn’t count. The agent inventory on Copilot Adoption counts its Interactions by the same rules, over the inventory’s own period. Turns no person could be matched to are included.',
  'agentProfile.kpi.people': 'People',
  'agentProfile.kpi.people.what': 'The different people with at least one counted turn with this agent in the period.',
  'agentProfile.kpi.people.how':
    'Each person counts once however many turns they had. Turns no person could be matched to count in the turns but not here.',
  'agentProfile.kpi.activeDays': 'Active days',
  'agentProfile.kpi.activeDays.hint': 'of {days} days in the period',
  'agentProfile.kpi.activeDays.what': 'The dates in the period on which anyone used the agent.',
  'agentProfile.kpi.activeDays.how': 'A date counts once however many people used the agent on it. Dates are UTC.',
  'agentProfile.kpi.lastUsed': 'Last used',
  'agentProfile.kpi.lastUsed.hint': 'First used in the period: {date}',
  'agentProfile.kpi.lastUsed.hintWithheld': 'First used in the period: withheld',
  'agentProfile.kpi.lastUsed.withheld': 'Withheld',
  'agentProfile.kpi.lastUsed.what': 'The latest date in the period on which anyone used the agent.',
  'agentProfile.kpi.lastUsed.how':
    'Only the period is read, so the first date shown is the first in the period, not the first ever. For a reader without the See PII permission, a date in a week where every day the agent was used on had too few people is withheld here too; the chart greys that week’s days in the period.',

  'agentProfile.trend.title': 'Counted turns per day',
  'agentProfile.trend.bar': '{day} - counted turns: {turns}; people: {users}',
  'agentProfile.trend.barTurnsOnly': '{day} - counted turns: {turns}',
  'agentProfile.trend.barWithheld': '{day} - withheld',
  'agentProfile.trend.barNone': '{day} - no counted turns imported',
  'agentProfile.trend.caption.one': 'From {from} to {to}. The busiest day had {peak} counted turn.',
  'agentProfile.trend.caption.other': 'From {from} to {to}. The busiest day had {peak} counted turns.',
  'agentProfile.trend.captionShown.one': 'From {from} to {to}. The busiest day shown had {peak} counted turn.',
  'agentProfile.trend.captionShown.other': 'From {from} to {to}. The busiest day shown had {peak} counted turns.',
  'agentProfile.trend.withheldNote':
    'Grey days are withheld: fewer than {count} people used the agent on them, or none could be matched to their turns, or they protect such a day, which the period’s total, or its week’s total in the Copilot agents report, less the days shown would otherwise give back. When every day of a week the agent was used on had too few people, the whole week is grey, days it was not used included, so the chart does not show which of that week’s days its total in the Copilot agents report came from.',

  // Departments
  'agentProfile.departments.title': 'Top departments',
  'agentProfile.departments.intro':
    'The departments of the people who used the agent, most people first. Each person counts in one department.',
  'agentProfile.departments.col.department': 'Department',
  'agentProfile.departments.col.people': 'People',
  'agentProfile.departments.col.turns': 'Counted turns',
  'agentProfile.departments.more': 'Only the {count} departments with the most people are listed.',
  'agentProfile.departments.turnsWithheld':
    'Counted turns per department are shown only to people with the See PII permission: next to the turns per day, they could give back the turns of a day withheld for having too few people.',
  'agentProfile.departments.floor':
    'Departments of fewer than {count} people are left out, and so is the smallest department listed with them, so that no department left out can be worked out from the totals. The smallest department is also left out while some turns couldn’t be matched to a person.',
  'agentProfile.departments.empty': 'No department has enough people to list without singling someone out.',

  // People
  'agentProfile.people.title': 'Top people',
  'agentProfile.people.intro':
    'The people who used the agent most in the period, by counted turns. No cost is shown for a person: Microsoft doesn’t bill an agent per person.',
  'agentProfile.people.loading': 'Loading the people who used the agent…',
  'agentProfile.people.col.person': 'Person',
  'agentProfile.people.col.department': 'Department',
  'agentProfile.people.col.jobTitle': 'Job title',
  'agentProfile.people.col.turns': 'Counted turns',
  'agentProfile.people.col.activeDays': 'Active days',
  'agentProfile.people.col.lastUsed': 'Last used',
  'agentProfile.people.more': 'Only the {count} people with the most counted turns are listed.',
  'agentProfile.people.empty': 'Nobody to list: no counted turn with this agent in this period was matched to a person.',

  // Costs
  'agentProfile.costs.title': 'What this agent was billed',
  'agentProfile.costs.intro':
    'Only costs a billing source attributes to this agent by its id. Costs cover the whole organisation, because they belong to the agent rather than to people.',
  'agentProfile.costs.loading': 'Loading the agent’s costs…',
  'agentProfile.costs.neverPerPerson':
    'Costs are never divided between the people who used the agent: Microsoft doesn’t bill an agent per person, and an even split would be a guess.',

  'agentProfile.costs.studio.title': 'Copilot Studio credits',
  'agentProfile.costs.studio.matched':
    'From the imported Copilot Studio billing lines whose agent id is this agent’s id. Matched by id, never by name.',
  'agentProfile.costs.studio.noMatchingLines':
    'No Copilot Studio billing line in this period carries this agent’s id. That doesn’t mean it cost nothing: use covered by Microsoft 365 Copilot licences isn’t billed per agent, and an agent’s billing lines can carry a different id from its interaction records.',
  'agentProfile.costs.studio.notImported':
    'No Copilot Studio billing has been imported for this period, so there is nothing to match this agent against. An administrator sets up the import on the {page} page.',
  'agentProfile.costs.studio.withheld':
    'Withheld. Every billing line for this agent in this period is one Microsoft reported fewer than {count} people on, or one with no number of people in a month that has such a line, so its figures could single someone out. They are shown only to people with the See PII permission.',
  'agentProfile.costs.studio.someWithheld':
    'Your access doesn’t include the See PII permission, so these figures leave out this agent’s billing lines that Microsoft reported fewer than {count} people on, and the lines with no number of people in a month that has such a line.',
  'agentProfile.costs.kpi.billed': 'Copilot Credits billed',
  'agentProfile.costs.kpi.billed.hint': 'Chargeable usage, paid from prepaid credits or pay-as-you-go',
  'agentProfile.costs.kpi.billed.what': 'The Copilot Credits Microsoft billed for this agent in the period.',
  'agentProfile.costs.kpi.billed.howFloored':
    'The sum of the billed credits on the billing lines shown to you: the imported Copilot Studio lines, for the dates in the period, whose agent id is this agent’s id, less the lines withheld because they could single out fewer than {count} people.',
  'agentProfile.costs.kpi.billed.how':
    'The sum of the billed credits on every imported Copilot Studio billing line, for the dates in the period, whose agent id is this agent’s id.',
  'agentProfile.costs.kpi.days': 'Days billed',
  'agentProfile.costs.kpi.days.what': 'The dates in the period on which this agent was billed more than 0 Copilot Credits.',
  'agentProfile.costs.kpi.days.whatFloored':
    'The dates in the period on which the billing lines shown to you billed this agent more than 0 Copilot Credits.',
  'agentProfile.costs.trend.title': 'Credits per day',
  'agentProfile.costs.trend.bar': '{day}: {credits} credits',
  'agentProfile.costs.trend.barNone': '{day}: no billed credits shown',
  'agentProfile.costs.environments.title': 'By environment',
  'agentProfile.costs.environments.col.environment': 'Environment',
  'agentProfile.costs.environments.col.credits': 'Credits billed',
  'agentProfile.costs.environments.unnamed': 'Name not recorded',

  'agentProfile.costs.azure.title': 'Azure spend',
  'agentProfile.costs.azure.notAttributable':
    'Not attributed to this agent. No imported Azure cost names an agent’s id, so no share of it is shown here. The {page} page breaks Azure spend down by resource and tag.',
} as const;

export default agentProfile;

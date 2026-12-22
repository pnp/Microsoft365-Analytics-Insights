/**
 * The agent profile API (`api/AgentProfile`, milestone 28). Keep in step with
 * `Common/Entities/AgentProfile/AgentProfileModels.cs`.
 *
 * One agent is its stable key, `copilot_agents.agent_id`: the id Copilot interaction records carry. Usage, people and
 * cost are three separate calls, so each section loads, fails and is permitted on its own.
 */

/** The rolling windows the API offers, in days. Any other number is snapped server-side to the nearest. */
export const AGENT_PROFILE_WINDOWS = [7, 28, 90, 180] as const;
export type AgentProfileWindowDays = (typeof AGENT_PROFILE_WINDOWS)[number];
export const DEFAULT_AGENT_PROFILE_WINDOW: AgentProfileWindowDays = 28;

/** What the stored rows say about the agent. */
export interface AgentProfileAgent {
  agentKey: string;
  /** The newest display name imported. Data, never translated; null when no record named the agent. */
  name: string | null;
  /** Other names stored against the same key by older builds. Data, never translated. */
  otherNames: string[];
  /** `customerBuilt`, `microsoft` or `unknown` (`CopilotAgentOriginKeys`). */
  originKey: string;
  /** `customEngine`, `declarative` or `unknown` (`CopilotSpendAgentKindKeys`). */
  kindKey: string;
}

/** One date with at least one counted turn. A date missing from the trend had none. */
export interface AgentProfileDay {
  date: string;
  /** Null when withheld. */
  turns: number | null;
  /** Null when withheld. */
  users: number | null;
  /** Withheld from a reader without See PII: too few people, or the date that protects such a date. */
  withheld: boolean;
}

export interface AgentProfileDepartment {
  /** Null for people with no department. Data, never translated. */
  name: string | null;
  users: number;
  /**
   * Null for a reader without See PII: beside the turns per date, a department's turns could give back the turns of a
   * date withheld for too few people. Such a reader is given people per department, as a date gives turns only.
   */
  turns: number | null;
}

export interface AgentProfileSummary {
  /** Sent, as true, only when every figure is rounded: a reader without See PII, in any period but the default one. */
  rounded?: boolean;
  agent: AgentProfileAgent;
  from: string;
  to: string;
  /** The administrator's global filter narrowed the figures. */
  scoped: boolean;
  /** The smallest group a figure may describe for this reader; null for a reader with See PII. */
  minPeople: number | null;
  /** Between one and minPeople - 1 people used the agent, so every figure is withheld (never zero). */
  withheld: boolean;
  turns: number | null;
  users: number | null;
  activeDays: number | null;
  firstActiveDate: string | null;
  lastActiveDate: string | null;
  trend: AgentProfileDay[];
  departments: AgentProfileDepartment[];
  moreDepartments: boolean;
}

/** One person who used the agent. No cost: nothing Microsoft bills for an agent is per person. */
export interface AgentProfilePerson {
  userPrincipalName: string;
  department: string | null;
  jobTitle: string | null;
  turns: number;
  activeDays: number;
  lastActiveDate: string;
}

/** Given only to a reader with See PII. */
export interface AgentProfilePeople {
  agentKey: string;
  from: string;
  to: string;
  scoped: boolean;
  people: AgentProfilePerson[];
  morePeople: boolean;
}

/** `AgentProfileCreditStates`. */
export type AgentProfileCreditState = 'matched' | 'noMatchingLines' | 'notImported';

export interface AgentProfileCreditDay {
  date: string;
  billedCredits: number;
}

export interface AgentProfileCreditEnvironment {
  environmentId: string | null;
  /** Data, never translated; null when the environment lookup was unavailable at import. */
  environmentName: string | null;
  billedCredits: number;
}

export interface AgentProfileStudioCredits {
  state: AgentProfileCreditState | string;
  /** Null when withheld or when nothing matched. */
  billedCredits: number | null;
  /** Lines matched, but the privacy floor withholds every one of them from this reader. */
  withheld: boolean;
  /** The privacy floor withholds some of the matched lines, so the figures leave them out. */
  someLinesWithheld: boolean;
  days: AgentProfileCreditDay[];
  environments: AgentProfileCreditEnvironment[];
}

/** `AgentProfileAzureStates`. */
export type AgentProfileAzureState = 'notAttributable';

export interface AgentProfileCosts {
  agentKey: string;
  from: string;
  to: string;
  minPeople: number | null;
  studioCredits: AgentProfileStudioCredits;
  azureSpend: { state: AgentProfileAzureState | string };
}

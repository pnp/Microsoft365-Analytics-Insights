// @vitest-environment node
import { describe, it, expect } from 'vitest';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';

import { EN_CATALOG } from '../catalog';
import {
  AGENT_PROFILE_AZURE_STATE_KEYS,
  AGENT_PROFILE_CREDIT_STATE_KEYS,
  AGENT_PROFILE_KIND_KEYS,
} from '../../pages/AgentProfilePage';
import { AGENT_PROFILE_ERROR_CODE_KEYS } from '../../api/agentProfileApi';

/**
 * The agent profile writes every sentence itself from codes `api/AgentProfile` sends: the state of the agent's Copilot
 * Studio credits and Azure spend, the agent's kind, and the code of a refusal. A code the server can send that the page
 * doesn't map would show a Spanish reader nothing, or a bare English code, so this reads the C# and fails when the two
 * drift - in either direction. The agent's origin is held in step by `serverAuthoredText.test.ts`.
 */
const ENGINE = join(process.cwd(), '..', '..', '..');

function read(...path: string[]): string {
  return readFileSync(join(ENGINE, ...path), 'utf8');
}

/** The values of a static class's <c>public const string</c> fields. */
function constantsOf(source: string, className: string): string[] {
  const body = source.match(new RegExp(`public static class ${className}\\s*\\{([\\s\\S]*?)\\n    \\}`))?.[1];
  if (!body) throw new Error(`No static class ${className}.`);
  return [...body.matchAll(/public const string \w+ = "([^"]+)";/g)].map((m) => m[1]).sort();
}

const sorted = (values: Iterable<string>) => [...values].sort();

const CONTROLLER = ['Web', 'Controllers', 'AgentProfileAPIController.cs'];

describe('Agent profile: codes the server sends', () => {
  it('maps every state of the credits and the Azure spend, and no state the server no longer has', () => {
    const models = read('Common', 'Entities', 'AgentProfile', 'AgentProfileModels.cs');

    expect(sorted(Object.keys(AGENT_PROFILE_CREDIT_STATE_KEYS))).toEqual(constantsOf(models, 'AgentProfileCreditStates'));
    expect(sorted(Object.keys(AGENT_PROFILE_AZURE_STATE_KEYS))).toEqual(constantsOf(models, 'AgentProfileAzureStates'));
  });

  it('maps every kind of agent', () => {
    const spend = read('Common', 'Entities', 'CopilotSpend', 'CopilotSpendModels.cs');

    expect(sorted(Object.keys(AGENT_PROFILE_KIND_KEYS))).toEqual(constantsOf(spend, 'CopilotSpendAgentKindKeys'));
  });

  it('maps every code the controller refuses a request with, and no code it no longer sends', () => {
    const controller = read(...CONTROLLER);
    const codes = sorted(new Set([...controller.matchAll(/\bcode = "([^"]+)"/g)].map((m) => m[1])));
    expect(codes.length).toBeGreaterThanOrEqual(3);

    expect(sorted(Object.keys(AGENT_PROFILE_ERROR_CODE_KEYS))).toEqual(codes);
  });

  it("words a refusal as the controller does, where the server's own message is fixed", () => {
    const controller = read(...CONTROLLER);

    // The page never shows the server's English, but the two describe one failure: when one is reworded, so is the other.
    for (const key of ['errors.agentProfile.agentNotFound', 'errors.agentProfile.loadFailed'] as const) {
      expect(controller, key).toContain(`"${EN_CATALOG[key]}"`);
    }
  });

  it('points every code at a catalog entry', () => {
    const keys = [AGENT_PROFILE_CREDIT_STATE_KEYS, AGENT_PROFILE_AZURE_STATE_KEYS, AGENT_PROFILE_KIND_KEYS, AGENT_PROFILE_ERROR_CODE_KEYS]
      .flatMap((map) => Object.values(map));
    expect(keys.filter((key) => !(key in EN_CATALOG))).toEqual([]);
  });
});

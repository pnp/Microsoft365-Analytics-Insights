import { beforeEach, describe, expect, it, vi } from 'vitest';
import { apiFetch } from './http';
import {
  AGENT_PROFILE_PATH,
  agentProfileHref,
  fetchAgentProfileCosts,
  fetchAgentProfilePeople,
  fetchAgentProfileSummary,
  isAgentNotFound,
  snapAgentProfileWindow,
} from './agentProfileApi';
import { loadCatalog } from '../i18n';
import { setActiveLanguage } from '../i18n/runtime';

vi.mock('./http', () => ({ apiFetch: vi.fn() }));

const mockedFetch = vi.mocked(apiFetch);

function jsonResponse(body: unknown, status: number): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

beforeEach(() => {
  mockedFetch.mockReset();
  setActiveLanguage('en');
});

describe('agentProfileApi', () => {
  it('snaps any period to the nearest window the profile offers, the shorter on a tie, as the server does', () => {
    expect(snapAgentProfileWindow(1)).toBe(7);
    expect(snapAgentProfileWindow(30)).toBe(28);
    expect(snapAgentProfileWindow(60)).toBe(90);
    expect(snapAgentProfileWindow(59)).toBe(28);
    expect(snapAgentProfileWindow(135)).toBe(90);
    expect(snapAgentProfileWindow(365)).toBe(180);
  });

  it('links to a profile by the agent key, encoded, with the snapped period', () => {
    expect(agentProfileHref('CopilotStudio.contoso-env-agent&x', 30)).toBe(
      `#${AGENT_PROFILE_PATH}?agentKey=CopilotStudio.contoso-env-agent%26x&days=28`,
    );
    expect(agentProfileHref('P_00000000-0000-0000-0000-000000000000')).toBe(
      `#${AGENT_PROFILE_PATH}?agentKey=P_00000000-0000-0000-0000-000000000000`,
    );
    expect(agentProfileHref('T_contoso', Number.NaN)).toBe(`#${AGENT_PROFILE_PATH}?agentKey=T_contoso`);
  });

  it('asks each section for the agent and window with a GET', async () => {
    mockedFetch.mockImplementation(async () => jsonResponse({}, 200));

    await fetchAgentProfileSummary('T_contoso.agent', 90);
    await fetchAgentProfilePeople('T_contoso.agent', 90);
    await fetchAgentProfileCosts('T_contoso.agent', 90);

    const urls = mockedFetch.mock.calls.map(([url]) => String(url));
    expect(urls[0]).toMatch(/\/api\/AgentProfile\/summary\?agentKey=T_contoso\.agent&days=90$/);
    expect(urls[1]).toMatch(/\/api\/AgentProfile\/people\?agentKey=T_contoso\.agent&days=90$/);
    expect(urls[2]).toMatch(/\/api\/AgentProfile\/costs\?agentKey=T_contoso\.agent&days=90$/);
    expect(mockedFetch.mock.calls.every(([, init]) => init?.method === 'GET')).toBe(true);
  });

  it("turns the server's code into a sentence in the reader's language, and tells an unknown agent apart", async () => {
    mockedFetch.mockResolvedValue(jsonResponse({ code: 'agentNotFound', message: 'server English' }, 404));
    const notFound = await fetchAgentProfileSummary('T_missing', 28).catch((e: unknown) => e);
    expect(isAgentNotFound(notFound)).toBe(true);
    expect((notFound as Error).message).toBe('No Copilot interaction record has named an agent with this id.');

    await loadCatalog('es');
    setActiveLanguage('es');
    mockedFetch.mockResolvedValue(jsonResponse({ code: 'agentProfileLoadFailed', message: 'server English' }, 500));
    const failed = await fetchAgentProfileCosts('T_contoso', 28).catch((e: unknown) => e);
    expect(isAgentNotFound(failed)).toBe(false);
    expect((failed as Error).message).not.toContain('server English');
    expect((failed as Error).message).toMatch(/perfil del agente/);
  });

  it('falls back to the section and status for a code it does not know, or no code at all', async () => {
    mockedFetch.mockResolvedValue(jsonResponse({ code: 'constructor' }, 409));
    const unknown = await fetchAgentProfileSummary('T_contoso', 28).catch((e: unknown) => e);
    expect((unknown as Error).message).toBe("Couldn't load how the agent was used (409).");
    expect(isAgentNotFound(unknown)).toBe(false);

    mockedFetch.mockResolvedValue(new Response('', { status: 404 }));
    const bare = await fetchAgentProfilePeople('T_contoso', 28).catch((e: unknown) => e);
    expect(isAgentNotFound(bare)).toBe(false);
    expect((bare as Error).message).toBe("Couldn't load the people who used the agent (404).");
  });
});

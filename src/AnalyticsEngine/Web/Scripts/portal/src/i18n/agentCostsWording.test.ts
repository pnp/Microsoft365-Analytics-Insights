import { describe, expect, it } from 'vitest';
import { agentCosts as en } from './catalog/en/agentCosts';
import es from './catalog/es/agentCosts';

describe('Copilot Studio per-agent figures come from the usage reports and are never per person', () => {
  const key = 'agentCosts.availability.message.perAgentFromUsageReport';

  it('names the source and says nothing on the page is per person', () => {
    expect(en[key]).toContain('Copilot Credit usage reports');
    expect(en[key]).toContain('nothing on this page is per person');
  });

  it('says the same in Spanish, without promising a per-person view', () => {
    // Placeholder and key parity cannot catch a translation that drops the "never per person" caveat.
    expect(es[key]).toContain('informes de uso de Copilot Credits');
    expect(es[key]).toContain('nada de esta página es por persona');
    expect(es[key]).not.toMatch(/total autorizado/i);
  });
});

import { describe, it, expect, vi } from 'vitest';
import { screen } from '@testing-library/react';
import { loadCatalog } from '../../i18n';
import { renderWithProvider } from '../../test/renderWithProvider';
import CollaborationPanel from './CollaborationPanel';
import type { TeamsCollaboration, TeamsWindow } from '../../types/teamsExplorer';

const window28: TeamsWindow = {
  days: 28,
  fromUtc: '2026-02-21T00:00:00Z',
  toUtc: '2026-03-20T00:00:00Z',
  usageFromUtc: '2026-02-18T00:00:00Z',
  usageToUtc: '2026-03-17T00:00:00Z',
  workingDays: 20,
};

const data = (over: Partial<TeamsCollaboration> = {}): TeamsCollaboration => ({
  window: window28,
  queries: [],
  kpis: {
    totalTeams: 3,
    activeTeams: 1,
    dormantTeams: 1,
    ownerlessTeams: 2,
    authorisedTeams: 2,
    totalChannels: 4,
    activeChannels: 1,
    channelMessages: 40,
    reactions: 6,
  },
  teams: [
    {
      id: 1,
      name: 'Contoso Engineering',
      members: 12,
      owners: 1,
      channels: 3,
      tabs: 2,
      messages: 40,
      reactions: 6,
      sentiment: 0.75,
      activeDays: 9,
      authorised: true,
    },
    {
      id: 2,
      name: 'Contoso Unauthorised',
      members: 0,
      owners: 0,
      channels: 1,
      tabs: 0,
      messages: 0,
      reactions: 0,
      sentiment: null,
      activeDays: 0,
      authorised: false,
    },
  ],
  channels: [],
  ownerlessTeams: [{ name: 'Contoso Unauthorised', count: 50, sharePct: null }],
  dormantTeams: [{ name: 'Contoso Dormant', count: 1, sharePct: null }],
  reactionMix: [],
  tabUsage: [],
  membershipTrend: [],
  ...over,
});

const noop = () => undefined;

describe('CollaborationPanel', () => {
  it('explains the import rather than showing an empty leaderboard when it is off', () => {
    renderWithProvider(
      <CollaborationPanel
        data={data()}
        analyticsAvailable={false}
        authorisedTeams={0}
        onExportTeams={noop}
        onExportChannels={noop}
        exporting={false}
      />,
    );

    expect(screen.getByText(/Teams deep analytics is switched off/)).toBeInTheDocument();
    expect(screen.queryByText('Contoso Engineering')).not.toBeInTheDocument();
  });

  it.each([
    ['en', 'Messages hidden to protect privacy', /fewer than 5 people/],
    ['es', 'Mensajes ocultos para proteger la privacidad', /menos de 5 personas/],
  ] as const)('says in %s that the message and reaction totals of too few people are withheld, not zero', async (language, messages, reactions) => {
    await loadCatalog(language);
    renderWithProvider(
      <CollaborationPanel
        data={data({ minimumGroupSize: 5, kpis: { ...data().kpis, channelMessages: null, reactions: null } })}
        analyticsAvailable
        authorisedTeams={2}
        onExportTeams={noop}
        onExportChannels={noop}
        exporting={false}
      />,
      { language },
    );

    expect(await screen.findByText(messages)).toBeInTheDocument();
    expect(screen.getByRole('img', { name: reactions })).toBeInTheDocument();
    expect(screen.queryByText(/^0 (messages|mensajes)$/)).not.toBeInTheDocument();
  });

  it('warns when no team has been authorised, because nothing can ever appear', () => {
    renderWithProvider(
      <CollaborationPanel
        data={data()}
        analyticsAvailable
        authorisedTeams={0}
        onExportTeams={noop}
        onExportChannels={noop}
        exporting={false}
      />,
    );

    expect(screen.getByText(/No team has been authorised for deep analytics/)).toBeInTheDocument();
  });

  it('marks an unauthorised team as not measured rather than letting its zero read as quiet', () => {
    renderWithProvider(
      <CollaborationPanel
        data={data()}
        analyticsAvailable
        authorisedTeams={2}
        onExportTeams={noop}
        onExportChannels={noop}
        exporting={false}
      />,
    );

    expect(screen.getByText('not measured')).toBeInTheDocument();
    expect(screen.getAllByText('ownerless').length).toBeGreaterThan(0);
  });

  it('renders sentiment as a traffic light, never as a percentage', () => {
    const { container } = renderWithProvider(
      <CollaborationPanel
        data={data()}
        analyticsAvailable
        authorisedTeams={2}
        onExportTeams={noop}
        onExportChannels={noop}
        exporting={false}
      />,
    );

    // 0.75 is above the neutral band, so the green lamp is the lit one and neither of the others is.
    const lit = container.querySelectorAll('[data-lit="true"]');
    expect(lit.length).toBe(1);
    expect(lit[0].getAttribute('data-lamp')).toBe('positive');

    // The exact figure is still quotable - it moved to the hover, not out of the page - and it is
    // still on its own 0-1 scale rather than restated as a percentage.
    expect(lit[0].closest('[title]')?.getAttribute('title')).toContain('Sentiment 0.75 (positive)');
    expect(screen.queryByText('75%')).not.toBeInTheDocument();

    // The second team was never scored. It must show a dash and NO lamps: zero is the most negative
    // possible score, so drawing "unscored" as a lit red lamp would invert its meaning.
    expect(container.querySelectorAll('[data-lamp]').length).toBe(3);
    expect(screen.getByText('\u2014')).toBeInTheDocument();
  });

  it('states that dormant only covers authorised teams', () => {
    renderWithProvider(
      <CollaborationPanel
        data={data()}
        analyticsAvailable
        authorisedTeams={2}
        onExportTeams={noop}
        onExportChannels={noop}
        exporting={false}
      />,
    );

    expect(screen.getByText(/An unauthorised team is unmeasured, not quiet/)).toBeInTheDocument();
  });

  it('shows reactions withheld from a reader without See PII as a dash that says why, and says which rows are held back', () => {
    renderWithProvider(
      <CollaborationPanel
        data={data({
          minimumGroupSize: 5,
          withheldTeams: 1,
          withheldChannels: 1,
          tabUsageWithheld: true,
          teams: [{ ...data().teams[0], reactions: null, reactionsWithheld: true }],
          channels: [
            {
              id: 7,
              name: 'Ideas',
              teamName: 'Contoso Engineering',
              tabs: 0,
              messages: 5,
              reactions: null,
              reactingUsers: null,
              reactionsWithheld: true,
              sentiment: 0.6,
              activeDays: 2,
            },
          ],
          reactionMix: [
            { key: 'like', label: 'like', count: 100, sharePct: 68 },
            { key: null, label: null, count: 46, sharePct: 32, other: true },
          ],
          otherReactions: 2,
        })}
        analyticsAvailable
        authorisedTeams={2}
        onExportTeams={noop}
        onExportChannels={noop}
        exporting={false}
      />,
    );

    // The team's reactions, and the channel's reactions and reacting people: never a 0.
    expect(
      screen.getAllByRole('img', { name: 'Withheld: fewer than 5 people reacted, or showing it would let such a count be worked out' }),
    ).toHaveLength(3);
    expect(screen.getByText(/Teams with fewer than 5 members are not listed/)).toBeInTheDocument();
    expect(screen.getByText(/can be listed, the smallest team that would otherwise be listed is left out too/)).toBeInTheDocument();
    expect(screen.getByText(/Channels of teams with fewer than 5 members are not listed/)).toBeInTheDocument();
    expect(screen.getByText(/the channel of the smallest team that would otherwise be listed is left out too/)).toBeInTheDocument();
    expect(screen.getByText(/a tab can be named anything a member typed/)).toBeInTheDocument();
    expect(screen.getByText(/Reactions used by fewer than 5 people are combined into one bar/)).toBeInTheDocument();
  });

  it('says so in Spanish', async () => {
    await loadCatalog('es');
    renderWithProvider(
      <CollaborationPanel
        data={data({
          minimumGroupSize: 5,
          withheldTeams: 2,
          withheldChannels: 2,
          tabUsageWithheld: true,
          teams: [{ ...data().teams[0], reactions: null, reactionsWithheld: true }],
          channels: [
            {
              id: 7,
              name: 'Ideas',
              teamName: 'Contoso Engineering',
              tabs: 0,
              messages: 5,
              reactions: 12,
              reactingUsers: 9,
              sentiment: 0.6,
              activeDays: 2,
            },
          ],
        })}
        analyticsAvailable
        authorisedTeams={2}
        onExportTeams={noop}
        onExportChannels={noop}
        exporting={false}
      />,
      { language: 'es' },
    );

    expect(
      await screen.findByText(/también se omite el equipo más pequeño que se mostraría/, undefined, { timeout: 5000 }),
    ).toBeInTheDocument();
    expect(screen.getByText(/también se omite el canal del equipo más pequeño que se mostraría/)).toBeInTheDocument();
    expect(
      screen.getAllByRole('img', { name: 'Oculto: reaccionaron menos de 5 personas, o mostrarlo permitiría deducir un recuento así' }),
    ).toHaveLength(1);
    expect(screen.queryByText(/the smallest team that would otherwise be listed/)).not.toBeInTheDocument();
  });

  it('exports the leaderboard on request', () => {
    const onExportTeams = vi.fn();

    renderWithProvider(
      <CollaborationPanel
        data={data()}
        analyticsAvailable
        authorisedTeams={2}
        onExportTeams={onExportTeams}
        onExportChannels={noop}
        exporting={false}
      />,
    );

    screen.getAllByRole('button', { name: 'Export CSV' })[0].click();
    expect(onExportTeams).toHaveBeenCalled();
  });
});

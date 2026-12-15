import { describe, it, expect, vi } from 'vitest';
import type { ComponentProps } from 'react';
import { screen, fireEvent, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { renderWithProvider } from '../../test/renderWithProvider';
import ComparisonTable from './LicenceComparisonTable';
import type {
  LicenceActivityAllLicences,
  LicenceActivityDistribution,
  LicenceActivitySku,
  WorkloadKey,
} from '../../types/licenceActivity';

function dist(workload: WorkloadKey, active: number, zero: number, unknown = 0): LicenceActivityDistribution {
  return { workload, high: active, moderate: 0, low: 0, zero, unknown };
}

const licences: LicenceActivitySku[] = [
  {
    licenceTypeId: 10, name: 'E5', skuId: 'ENTERPRISEPREMIUM', assignedUsers: 100, adoptionScore: 40,
    workloads: [dist('teams', 50, 50), dist('outlook', 90, 10)],
  },
  {
    licenceTypeId: 20, name: 'F3', skuId: 'DESKLESSPACK', assignedUsers: 50, adoptionScore: 75.5,
    workloads: [dist('teams', 45, 5), dist('outlook', 10, 40)],
  },
];

const everyone: LicenceActivityAllLicences = {
  assignedUsers: 120,
  adoptionScore: 52,
  workloads: [dist('teams', 80, 40), dist('outlook', 90, 30)],
};

function LicenceComparisonTable(props: Partial<ComponentProps<typeof ComparisonTable>>) {
  return <ComparisonTable
    licences={licences} visible={props.licences ?? licences} allLicences={everyone}
    selected="all" onSelect={vi.fn()} loading={false}
    filter="" onFilter={vi.fn()} hideEmpty onHideEmpty={vi.fn()}
    sort={{ key: 'people', direction: 'desc' }} onSort={vi.fn()} {...props}
  />;
}

/** The licence names in the order the table shows them (each row's selection button, minus the baseline). */
function shownOrder(): string[] {
  return screen
    .getAllByRole('row')
    .slice(1)
    .map((row) => within(row).getAllByRole('button')[0].textContent ?? '')
    .filter((text) => !text.startsWith('Everyone holding a licence'));
}

describe('LicenceComparisonTable', () => {
  it('hides the count and activity of a licence held by too few people', () => {
    const withheld: LicenceActivitySku = {
      licenceTypeId: 30, name: 'Contoso Add-on', skuId: 'CONTOSO_ADDON', assignedUsers: null, withheld: true, workloads: [],
    };
    renderWithProvider(
      <LicenceComparisonTable
        licences={[...licences, withheld]}
        allLicences={everyone}
        selected="all"
        onSelect={vi.fn()}
        minimumGroupSize={5}
      />,
    );

    const row = screen.getAllByRole('row').find((r) => within(r).queryByText('Contoso Add-on'))!;
    expect(within(row).queryByText('2')).not.toBeInTheDocument();
    expect(within(row).getByText('Withheld: fewer than 5 people hold this licence')).toBeInTheDocument();
    // One cell spans the score and every service, so nothing reads as "not measured" or "no activity".
    expect(within(row).getAllByRole('cell')).toHaveLength(3);
    expect(within(row).getByText('\u2014')).toBeInTheDocument();

    const e5 = screen.getAllByRole('row').find((r) => within(r).queryByText('E5'))!;
    expect(within(e5).queryByText(/Hidden/)).not.toBeInTheDocument();
  });

  /** A reader without See PII: a licence of three, and a larger one that with the rest of the table would give it back. */
  const complement: LicenceActivitySku[] = [
    ...licences,
    { licenceTypeId: 30, name: 'Contoso B', skuId: 'CONTOSO_B', assignedUsers: null, withheld: true, withheldReason: 'fewHolders', workloads: [] },
    { licenceTypeId: 40, name: 'Contoso C', skuId: 'CONTOSO_C', assignedUsers: null, withheld: true, withheldReason: 'revealsFewPeople', workloads: [] },
  ];

  /** The one cell spanning a withheld licence's score and services. */
  function withheldCell(name: string): HTMLElement {
    const row = screen.getAllByRole('row').find((r) => within(r).queryByText(name))!;
    const cells = within(row).getAllByRole('cell');
    expect(cells).toHaveLength(3);
    return cells[2];
  }

  it('says why a licence enough people hold is hidden too, never showing 0 for it', () => {
    renderWithProvider(
      <LicenceComparisonTable licences={complement} allLicences={everyone} selected="all" onSelect={vi.fn()} minimumGroupSize={5} />,
    );

    expect(withheldCell('Contoso C')).toHaveTextContent(
      /^Withheld: combined with other figures in this report, it could reveal a group of fewer than 5 people$/,
    );
    expect(withheldCell('Contoso B')).toHaveTextContent(/^Withheld: fewer than 5 people hold this licence$/);
    const c = screen.getAllByRole('row').find((r) => within(r).queryByText('Contoso C'))!;
    expect(within(c).getByText('\u2014')).toBeInTheDocument();
    // Everyone holding a licence keeps its figures.
    expect(within(screen.getAllByRole('row')[1]).getByText('66.7%')).toBeInTheDocument();
  });

  it('says the same in Spanish without showing the withheld assignment count', async () => {
    renderWithProvider(
      <LicenceComparisonTable licences={complement} allLicences={everyone} selected="all" onSelect={vi.fn()} minimumGroupSize={5} />,
      { language: 'es' },
    );

    // The Spanish catalog arrives after the first render.
    expect(
      await screen.findByText(
        'Oculto: al combinarse con otras cifras del informe, podría revelar un grupo de menos de 5 personas',
        undefined,
        { timeout: 5000 },
      ),
    ).toBeInTheDocument();
    expect(withheldCell('Contoso C')).toHaveTextContent(
      /^Oculto: al combinarse con otras cifras del informe, podría revelar un grupo de menos de 5 personas$/,
    );
    expect(withheldCell('Contoso B')).toHaveTextContent(/^Oculto: menos de 5 personas tienen esta licencia$/);
    const c = screen.getAllByRole('row').find((r) => within(r).queryByText('Contoso C'))!;
    expect(within(c).getByText('\u2014')).toBeInTheDocument();
  });

  it('claims no reason it was not given when the server withholds a licence for a reason this build does not know', () => {
    const unknown: LicenceActivitySku = {
      licenceTypeId: 50, name: 'Contoso D', skuId: 'CONTOSO_D', assignedUsers: 40, withheld: true, withheldReason: 'someFutureReason', workloads: [],
    };
    renderWithProvider(
      <LicenceComparisonTable licences={[...licences, unknown]} allLicences={everyone} selected="all" onSelect={vi.fn()} minimumGroupSize={5} />,
    );

    expect(withheldCell('Contoso D')).toHaveTextContent(/^Hidden to protect the privacy of the people who hold it$/);
  });

  it('leads with everyone holding a licence, then each licence with its people, score and service shares', () => {
    renderWithProvider(<LicenceComparisonTable licences={licences} allLicences={everyone} selected="all" onSelect={vi.fn()} />);

    const rows = screen.getAllByRole('row');
    expect(rows).toHaveLength(4); // header + baseline + two licences
    const baseline = rows[1];
    expect(within(baseline).getByRole('button', { name: /Everyone holding a licence/ })).toHaveAttribute('aria-pressed', 'true');
    expect(within(baseline).getByText('120')).toBeInTheDocument();
    expect(within(baseline).getByText('52')).toBeInTheDocument();
    // 80 of 120 measured holders active in Teams.
    expect(within(baseline).getByText('66.7%')).toBeInTheDocument();

    const f3 = rows.find((r) => within(r).queryByText('F3'))!;
    expect(within(f3).getByText('75.5')).toBeInTheDocument();
    expect(within(f3).getByText('90%')).toBeInTheDocument(); // 45 of 50 in Teams
  });

  it('renders the server order and requests the next sort from each column', () => {
    const onSort = vi.fn();
    renderWithProvider(<LicenceComparisonTable visible={[...licences].reverse()} sort={{ key: 'outlook', direction: 'desc' }} onSort={onSort} />);
    expect(shownOrder()).toEqual(['F3DESKLESSPACK', 'E5ENTERPRISEPREMIUM']);
    expect(screen.getByRole('columnheader', { name: /Outlook/ })).toHaveAttribute('aria-sort', 'descending');

    fireEvent.click(screen.getByRole('button', { name: /^Adoption score/ }));
    expect(onSort).toHaveBeenLastCalledWith({ key: 'score', direction: 'desc' });
    fireEvent.click(screen.getByRole('button', { name: /^Outlook/ }));
    expect(onSort).toHaveBeenLastCalledWith({ key: 'outlook', direction: 'asc' });
    fireEvent.click(screen.getByRole('button', { name: /^Licence/ }));
    expect(onSort).toHaveBeenLastCalledWith({ key: 'name', direction: 'asc' });
  });

  it('hides licences nobody holds by default, with a switch to show them', () => {
    const withEmpty = [...licences, { licenceTypeId: 40, name: 'VISIO ONLINE PLAN 2', skuId: 'VISIOCLIENT', assignedUsers: 0, workloads: [] }];
    const onHideEmpty = vi.fn();
    const { rerender } = renderWithProvider(<LicenceComparisonTable licences={withEmpty} visible={licences} onHideEmpty={onHideEmpty} />);

    expect(screen.queryByText('VISIO ONLINE PLAN 2')).not.toBeInTheDocument();
    const toggle = screen.getByRole('switch', { name: 'Hide licences nobody holds (1)' });
    expect(toggle).toBeChecked();
    fireEvent.click(toggle);
    expect(onHideEmpty).toHaveBeenCalledWith(false);
    rerender(<LicenceComparisonTable licences={withEmpty} visible={withEmpty} hideEmpty={false} />);
    expect(screen.getByText('VISIO ONLINE PLAN 2')).toBeInTheDocument();
  });

  it('keeps a selected licence on screen even when it would be hidden', () => {
    const withEmpty = [...licences, { licenceTypeId: 40, name: 'VISIO ONLINE PLAN 2', skuId: null, assignedUsers: 0, workloads: [] }];
    renderWithProvider(<LicenceComparisonTable licences={withEmpty} allLicences={everyone} selected={40} onSelect={vi.fn()} />);
    expect(screen.getByRole('button', { name: /VISIO ONLINE PLAN 2/ })).toHaveAttribute('aria-pressed', 'true');
  });

  it('selects from anywhere in the row, and the button still fires exactly once', () => {
    const onSelect = vi.fn();
    renderWithProvider(<LicenceComparisonTable licences={licences} allLicences={everyone} selected="all" onSelect={onSelect} />);

    fireEvent.click(screen.getByText('50'));
    expect(onSelect).toHaveBeenCalledTimes(1);
    expect(onSelect).toHaveBeenCalledWith(20);

    onSelect.mockClear();
    fireEvent.click(screen.getByRole('button', { name: /E5/ }));
    expect(onSelect).toHaveBeenCalledTimes(1);
    expect(onSelect).toHaveBeenCalledWith(10);

    onSelect.mockClear();
    fireEvent.click(screen.getByRole('button', { name: /Everyone holding a licence/ }));
    expect(onSelect).toHaveBeenCalledTimes(1);
    expect(onSelect).toHaveBeenCalledWith('all');
  });

  it('keeps native table-row semantics, with a concise, pressed selection button', () => {
    renderWithProvider(<LicenceComparisonTable licences={licences} allLicences={everyone} selected={10} onSelect={vi.fn()} />);

    screen.getAllByRole('row').forEach((r) => expect(r).not.toHaveAttribute('role'));
    const e5 = screen.getByRole('button', { name: /E5/ });
    expect(e5).toHaveAttribute('aria-pressed', 'true');
    expect(screen.getByRole('button', { name: /F3/ })).toHaveAttribute('aria-pressed', 'false');
    expect(e5).not.toHaveTextContent('High');
  });

  it('selects with the keyboard via the real button', async () => {
    const user = userEvent.setup();
    const onSelect = vi.fn();
    renderWithProvider(<LicenceComparisonTable licences={licences} allLicences={everyone} selected="all" onSelect={onSelect} />);
    screen.getByRole('button', { name: /F3/ }).focus();
    await user.keyboard('{Enter}');
    expect(onSelect).toHaveBeenCalledWith(20);
  });

  it('renders a non-Latin (Greek) licence name without corruption', () => {
    renderWithProvider(
      <LicenceComparisonTable
        licences={[{ licenceTypeId: 30, name: 'Άδεια Καλημέρα', skuId: 'GREEK_SKU', assignedUsers: 5, workloads: [] }]}
        allLicences={null}
        selected="all"
        onSelect={vi.fn()}
      />,
    );
    expect(screen.getByText('Άδεια Καλημέρα')).toBeInTheDocument();
  });

  it('requests a search, and keeps the returned row selectable', () => {
    const many: LicenceActivitySku[] = Array.from({ length: 12 }, (_, i) => ({
      licenceTypeId: i + 1,
      name: `SKU ${i + 1}`,
      skuId: `PART${i + 1}`,
      assignedUsers: (i + 1) * 10,
      workloads: [],
    }));
    many.push({ licenceTypeId: 99, name: 'Άδεια σπάνια', skuId: 'RARE', assignedUsers: 1, workloads: [] });

    const onSelect = vi.fn();
    const onFilter = vi.fn();
    const { rerender } = renderWithProvider(<LicenceComparisonTable licences={many} allLicences={null} onSelect={onSelect} onFilter={onFilter} />);

    fireEvent.change(screen.getByLabelText('Filter licences'), { target: { value: 'σπάνια' } });
    expect(onFilter).toHaveBeenCalledWith('σπάνια');
    rerender(<LicenceComparisonTable licences={many} visible={many.slice(-1)} filter="σπάνια" onSelect={onSelect} />);
    expect(screen.getByText('Άδεια σπάνια')).toBeInTheDocument();
    expect(screen.queryByText('SKU 12')).not.toBeInTheDocument();
    fireEvent.click(screen.getByText('Άδεια σπάνια'));
    expect(onSelect).toHaveBeenCalledWith(99);

    rerender(<LicenceComparisonTable licences={many} visible={[]} filter="nothing like this" />);
    expect(screen.getByText('No licences match \u201cnothing like this\u201d.')).toBeInTheDocument();
  });
});

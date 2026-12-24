import { beforeEach, describe, expect, it, vi } from 'vitest';
import { saveBlob } from './download';
import { apiFetch } from './http';
import { downloadTeamsExport } from './teamsExplorerApi';
import { downloadWebActivityExport } from './webActivityApi';
import type { ReportCsvExportOptions } from './reportCsvExport';

vi.mock('./http', () => ({ apiFetch: vi.fn() }));
vi.mock('./download', async (importOriginal) => {
  const original = await importOriginal<typeof import('./download')>();
  return { ...original, saveBlob: vi.fn() };
});

const fetchMock = vi.mocked(apiFetch);

beforeEach(() => {
  vi.clearAllMocks();
});

describe.each([
  {
    path: '/api/TeamsExplorer/export/teams',
    query: { days: '90', groupBy: 'department', top: '500' },
    download: (options?: ReportCsvExportOptions) => downloadTeamsExport('teams', 90, 'department', options),
  },
  {
    path: '/api/WebActivity/export/flows',
    query: { days: '28', top: '500' },
    download: (options?: ReportCsvExportOptions) => downloadWebActivityExport('flows', 28, options),
  },
])('report download $path', ({ path, query, download }) => {
  it('only sends excelLocale for an explicit Excel download, without changing the normal URL or attachment handling', async () => {
    fetchMock.mockImplementation(async () => new Response('Contoso,1\r\n', {
      headers: { 'content-disposition': 'attachment; filename=contoso.csv' },
    }));

    await download();
    await download({ excelLocale: 'es-ES' });

    const [standard, excel] = fetchMock.mock.calls.map(([url]) => new URL(String(url)));
    expect(standard.pathname).toBe(path);
    expect(excel.pathname).toBe(path);
    expect(Object.fromEntries(standard.searchParams)).toEqual(query);
    expect(Object.fromEntries(excel.searchParams)).toEqual({ ...query, excelLocale: 'es-ES' });
    expect(saveBlob).toHaveBeenCalledTimes(2);
    expect(saveBlob).toHaveBeenLastCalledWith(expect.objectContaining({ size: 11 }), 'contoso.csv');
  });
});

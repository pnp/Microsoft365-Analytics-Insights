import { beforeEach, describe, expect, it, vi } from 'vitest';
import { saveBlob } from './download';
import { apiFetch } from './http';
import { downloadTeamsWorkbook } from './teamsExplorerApi';

vi.mock('./http', () => ({ apiFetch: vi.fn() }));
vi.mock('./download', async (importOriginal) => {
  const original = await importOriginal<typeof import('./download')>();
  return { ...original, saveBlob: vi.fn() };
});

const mime = 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet';
const response = () => new Response('PK', { headers: {
  'Content-Type': mime,
  'Content-Disposition': 'attachment; filename=explorador-de-teams.xlsx',
} });

describe('Teams Explorer workbook', () => {
  beforeEach(() => { vi.clearAllMocks(); });

  it('uses apiFetch with the selected grouping, language and period, not the CSV route or its larger top', async () => {
    vi.mocked(apiFetch).mockResolvedValueOnce(response());
    const { signal } = new AbortController();
    await downloadTeamsWorkbook('adoption', 90, 'jobTitle', 'es', signal);
    const [url, init] = vi.mocked(apiFetch).mock.calls[0];
    const request = new URL(String(url));
    expect(request.pathname).toBe('/api/TeamsExplorer/workbook/adoption');
    expect(Object.fromEntries(request.searchParams)).toEqual({ days: '90', groupBy: 'jobTitle', language: 'es' });
    expect(init).toMatchObject({ headers: { Accept: mime }, signal });
    expect(saveBlob).toHaveBeenCalledWith(expect.objectContaining({ size: 2 }), 'explorador-de-teams.xlsx');
  });

  it('never saves an error, sign-in page or late response from an abandoned tab', async () => {
    const controller = new AbortController();
    const download = () => downloadTeamsWorkbook('overview', 28, 'company', 'en', controller.signal);
    vi.mocked(apiFetch).mockResolvedValueOnce(new Response('', { status: 503 }))
      .mockResolvedValueOnce(new Response('<html>')).mockResolvedValueOnce(response());
    await expect(download()).rejects.toThrow(/workbook/);
    await expect(download()).rejects.toThrow(/workbook/);
    const pending = download();
    controller.abort();
    await pending;
    expect(saveBlob).not.toHaveBeenCalled();
  });
});

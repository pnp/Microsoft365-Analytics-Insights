import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import { apiFetch, PortalPermissionError, ReportScopeError, SessionExpiredError, UnexpectedServerError } from './http';
import {
  AdoptionGenerationChangedError, AdoptionRequestError, adoptionFailure, adoptionFailureText, canRetryAdoptionRequest,
  fetchAdoptionFilters, fetchAdoptionSummary, fetchCowork, coworkExportUrl, licensedUsersExportUrl, opportunitiesExportUrl,
  rebuildAdoption, workbookExportUrl,
} from './copilotAdoptionApi';
import { loadCatalog, setActiveLanguage, translateActive, translateStatic } from '../i18n';

vi.mock('./http', async importOriginal => ({
  ...await importOriginal<typeof import('./http')>(),
  apiFetch: vi.fn(),
}));

const mockedFetch = vi.mocked(apiFetch);

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

function lastUrl(): string {
  const calls = mockedFetch.mock.calls;
  return String(calls[calls.length - 1][0]);
}

beforeEach(() => {
  mockedFetch.mockReset();
});

describe('copilotAdoptionApi query building', () => {
  /**
   * The Copilot Adoption report deliberately carries no money.
   *
   * It used to take per-SKU seat prices from the page header and turn idle seats into an "idle
   * licence spend" figure. That was withdrawn: the product reports what it can observe - who is and
   * is not using a seat - and the only value estimate it makes is the Cowork time saving, in hours.
   * A price typed into a report header is not a source of truth about what a tenant pays, and a
   * money figure derived from one gets quoted as though it were.
   *
   * This asserts the request surface stays clean, because that is where it would come back first.
   */
  it('never sends a seat price or a currency to the server', async () => {
    mockedFetch.mockImplementation(async () => jsonResponse({ generatedUtc: '2026-09-01T00:00:00Z' }));

    await fetchAdoptionSummary(28, [1]);

    const query = new URL(lastUrl(), 'https://contoso.example').searchParams;
    expect(query.get('windowDays')).toBe('28');
    expect(query.get('seatLicenceTypeIds')).toBe('1');
    expect(query.get('seatCosts')).toBeNull();
    expect([...query.keys()].some((k) => /cost|currency|price/i.test(k))).toBe(false);
  });

  it('keeps the workbook export on the same scope, with no cost or comparison parameters', () => {
    const query = new URL(workbookExportUrl(90, [2]), 'https://contoso.example').searchParams;

    expect(query.get('windowDays')).toBe('90');
    expect(query.get('seatLicenceTypeIds')).toBe('2');
    // Comparison is done by diffing two exported workbooks, so the export takes no comparison
    // parameter and the server stores no period to compare against.
    expect(query.get('comparisonMode')).toBeNull();
    expect([...query.keys()].some((k) => /cost|currency|price/i.test(k))).toBe(false);
  });

  it('keeps the non-user ceiling list and CSV on the same prospective population and page-wide scope', async () => {
    mockedFetch.mockResolvedValue(jsonResponse({ total: 0, skip: 0, take: 50, rows: [], warnings: [] }));
    const filters = {
      search: '', tiers: [], userFilter: 'synthetic-filter', recommendedOnly: false,
      coworkUsersOnly: false, prospectiveOnly: true, sortBy: 'load', sortDesc: true,
    };
    await fetchCowork(28, filters, 0, 50, [1]);
    const list = new URL(lastUrl(), 'https://contoso.example').searchParams;
    const csv = new URL(coworkExportUrl(28, filters, [1]), 'https://contoso.example').searchParams;
    for (const query of [list, csv]) {
      expect(query.get('prospectiveOnly')).toBe('true');
      expect(query.get('userFilter')).toBe('synthetic-filter');
      expect(query.get('seatLicenceTypeIds')).toBe('1');
      expect(query.has('coworkUsersOnly')).toBe(false);
      expect(query.has('recommendedOnly')).toBe(false);
    }
    expect(new URL(coworkExportUrl(28, { ...filters, prospectiveOnly: false }), 'https://contoso.example')
      .searchParams.has('prospectiveOnly')).toBe(false);
  });

  it('adds only the explicit locale to each people-list CSV URL', () => {
    const scope = { search: 'Contoso & team', userFilter: 'synthetic-filter', sortBy: 'score', sortDesc: true };
    const range = { from: '2026-09-01', to: '2026-09-30' };
    const exports = [
      (locale?: string) => licensedUsersExportUrl(28, {
        ...scope, bands: [], actions: [], reclaimEligibility: '', coworkOnly: true, disabledOnly: false,
      }, [2], range, locale),
      (locale?: string) => opportunitiesExportUrl(28, {
        ...scope, recommendedOnly: true, existingCopilotUsersOnly: false,
      }, [2], range, locale),
      (locale?: string) => coworkExportUrl(28, {
        ...scope, tiers: [], recommendedOnly: false, coworkUsersOnly: false, prospectiveOnly: true,
      }, [2], range, locale),
    ];

    for (const exportUrl of exports) {
      const standard = new URL(exportUrl());
      expect(standard.searchParams.get('search')).toBe(scope.search);
      expect(standard.searchParams.get('from')).toBe(range.from);
      expect(standard.searchParams.get('userFilter')).toBe(scope.userFilter);
      expect(standard.searchParams.get('seatLicenceTypeIds')).toBe('2');
      expect(standard.searchParams.has('excelLocale')).toBe(false);
      for (const locale of ['en-GB', 'es-ES']) {
        const excel = new URL(exportUrl(locale));
        expect(excel.pathname).toBe(standard.pathname);
        expect(excel.searchParams.get('excelLocale')).toBe(locale);
        excel.searchParams.delete('excelLocale');
        expect(excel.href).toBe(standard.href);
      }
    }
  });
});

describe('copilotAdoptionApi polling', () => {
  const runId = '00000000000000000000000000000009';

  beforeEach(() => {
    vi.useFakeTimers();
  });

  afterEach(() => {
    vi.useRealTimers();
    setActiveLanguage('en');
  });

  /** Polls a still-building analysis until the client's ten-minute ceiling, and returns the error. */
  async function giveUpError(body: Record<string, unknown>): Promise<Error> {
    mockedFetch.mockImplementation(async () => jsonResponse(body, 202));

    const pending = fetchAdoptionSummary(28).then(
      () => new Error('the poll should have given up'),
      (error: Error) => error,
    );
    await vi.advanceTimersByTimeAsync(11 * 60 * 1000);
    return pending;
  }

  it('quotes the run the server named, so a screenshot identifies it in telemetry', async () => {
    const error = await giveUpError({ status: 'building', retryAfterSeconds: 5, runId });

    expect(error.message).toContain(runId);
    expect(mockedFetch.mock.calls.length).toBeGreaterThan(1);
  });

  it('keeps the plain message when the server names no run', async () => {
    const error = await giveUpError({ status: 'building', retryAfterSeconds: 5 });

    expect(error.message).not.toContain('{runId}');
    expect(error.message).toMatch(/still running/i);
  });

  it('quotes the reference in Spanish too', async () => {
    // Loaded before the fake clock matters: the Spanish catalog is a lazily imported chunk, and until it
    // is in memory translateActive falls back to English.
    await loadCatalog('es');
    setActiveLanguage('es');
    const error = await giveUpError({ status: 'building', retryAfterSeconds: 5, runId });

    expect(error.message).toContain(runId);
    expect(error.message).toMatch(/referencia/);
  });

  it('reports real progress and retains the after-generation hint without starting another rebuild', async () => {
    const onProgress = vi.fn();
    const progress = { generationId: runId, phase: 'analysing', elapsedMs: 5000, percentComplete: 40, steps: [] };
    mockedFetch.mockResolvedValueOnce(jsonResponse({ retryAfterSeconds: 1, progress }, 202))
      .mockResolvedValueOnce(jsonResponse({ generatedUtc: '2026-01-01T00:00:00Z' }));
    const result = fetchAdoptionSummary(28, undefined, undefined, null, null, null, { after: runId, onProgress });
    await vi.advanceTimersByTimeAsync(1000);
    await result;
    expect(onProgress).toHaveBeenCalledWith(progress);
    for (const [url, init] of mockedFetch.mock.calls) {
      expect(new URL(String(url)).searchParams.get('after')).toBe(runId);
      expect(new URL(String(url)).searchParams.get('includeProgress')).toBe('true');
      expect(init?.method).toBe('GET');
    }
  });

  it('aborts progress polling without issuing a new request', async () => {
    mockedFetch.mockResolvedValue(jsonResponse({ retryAfterSeconds: 5 }, 202));
    const controller = new AbortController();
    const result = fetchAdoptionSummary(28, undefined, controller.signal).catch(error => error);
    await vi.advanceTimersByTimeAsync(0);
    controller.abort();
    expect((await result).name).toBe('AbortError');
    await vi.advanceTimersByTimeAsync(10_000);
    expect(mockedFetch).toHaveBeenCalledTimes(1);
  });

  it('uses a one-shot POST for rebuild and preserves typed cooldown errors', async () => {
    mockedFetch.mockResolvedValueOnce(jsonResponse({ generationId: runId }, 202));
    await rebuildAdoption(28, runId);
    expect(mockedFetch).toHaveBeenCalledTimes(1);
    expect(mockedFetch.mock.calls[0][1]).toMatchObject({
      method: 'POST', body: JSON.stringify({ expectedGenerationId: runId }),
    });
    mockedFetch.mockResolvedValueOnce(jsonResponse({ code: 'copilotAdoption.error.rebuildCooldown', retryAfterSeconds: 45 }, 429));
    const error = await rebuildAdoption(28, runId).catch(error => error);
    expect(error).toBeInstanceOf(AdoptionRequestError);
    expect(error.retryAfterSeconds).toBe(45);
    expect(canRetryAdoptionRequest(error)).toBe(true);
    expect(canRetryAdoptionRequest(new PortalPermissionError('seePii', 'Portal.SeePII'))).toBe(false);
  });

  it.each([200, 503])('returns a safe retryable error for non-JSON rebuild responses (HTTP %i)', async status => {
    mockedFetch.mockResolvedValueOnce(new Response('<html>Temporary failure</html>', { status }));
    const error = await rebuildAdoption(28, runId).catch(error => error);
    expect(error).toBeInstanceOf(AdoptionRequestError);
    expect(error.message).not.toContain('<html>');
    expect(canRetryAdoptionRequest(error)).toBe(true);
    expect(mockedFetch).toHaveBeenCalledTimes(1);
  });

  it('rejects a supporting response from a different report generation', async () => {
    const response = jsonResponse({ emailDomains: ['contoso.com'] });
    response.headers.set('X-CopilotAdoption-GenerationId', '00000000000000000000000000000010');
    mockedFetch.mockResolvedValueOnce(response);
    await expect(fetchAdoptionFilters(28, undefined, undefined, null, { generationId: runId }))
      .rejects.toBeInstanceOf(AdoptionGenerationChangedError);
  });

  it('reports a replacement that ended unpublished when the summary is still the generation it was to replace', async () => {
    const kept = jsonResponse({ generatedUtc: '2026-01-01T00:00:00Z' });
    kept.headers.set('X-CopilotAdoption-GenerationId', runId);
    mockedFetch.mockResolvedValueOnce(kept);
    const error = await fetchAdoptionSummary(28, undefined, undefined, null, null, null, { after: runId }).catch(e => e);
    expect(error).toBeInstanceOf(AdoptionRequestError);
    expect(adoptionFailure(error, 'copilotAdoption.loading.state.failed')).toEqual({ key: 'copilotAdoption.error.rebuildNotCompleted' });
    expect(canRetryAdoptionRequest(error)).toBe(true);

    const replaced = jsonResponse({ generatedUtc: '2026-01-02T00:00:00Z' });
    replaced.headers.set('X-CopilotAdoption-GenerationId', '00000000000000000000000000000010');
    mockedFetch.mockResolvedValueOnce(replaced);
    await expect(fetchAdoptionSummary(28, undefined, undefined, null, null, null, { after: runId }))
      .resolves.toMatchObject({ generatedUtc: '2026-01-02T00:00:00Z' });
  });
});

describe('copilotAdoptionApi failures a page keeps', () => {
  afterEach(() => setActiveLanguage('en'));

  it('keeps the catalog key a failed request was worded from, so the page can word it in another language', async () => {
    await loadCatalog('es');
    mockedFetch.mockResolvedValueOnce(jsonResponse({}, 500));
    const error = await fetchAdoptionFilters(28).catch((e: unknown) => e);
    expect((error as Error).message).toBe("Couldn't load the Copilot adoption filters (500).");

    const failure = adoptionFailure(error, 'copilotAdoption.loading.state.failed');
    expect(failure).toEqual({ key: 'errors.copilotAdoption.filtersFailed', values: { status: 500 } });
    expect(adoptionFailureText((key, values) => translateStatic('es', key, values), failure))
      .toBe('No se han podido cargar los filtros de adopci\u00f3n de Copilot (500).');
  });

  it('words each apiFetch failure from the same catalog key its own message comes from, in every language', async () => {
    await loadCatalog('es');
    for (const language of ['en', 'es'] as const) {
      setActiveLanguage(language);
      for (const error of [
        new SessionExpiredError(),
        new PortalPermissionError('administration', 'Portal.Administration'),
        new PortalPermissionError('seePii', 'Portal.SeePII'),
        new ReportScopeError('globalFilterUnavailable', 'errors.globalFilter.unavailable'),
        new UnexpectedServerError('00000000-0000-0000-0000-000000000000'),
        new AdoptionGenerationChangedError(),
      ]) {
        const failure = adoptionFailure(error, 'copilotAdoption.page.errors.loadSummary');
        expect('key' in failure, `${error.name} kept as text`).toBe(true);
        expect(adoptionFailureText(translateActive, failure)).toBe(error.message);
      }
    }
  });

  it('keeps the text of an error the portal did not word, and words anything else from the fallback', () => {
    expect(adoptionFailure(new TypeError('Failed to fetch'), 'copilotAdoption.page.errors.loadSummary'))
      .toEqual({ text: 'Failed to fetch' });
    expect(adoptionFailure('not an error', 'copilotAdoption.page.errors.loadSummary'))
      .toEqual({ key: 'copilotAdoption.page.errors.loadSummary' });
  });
});

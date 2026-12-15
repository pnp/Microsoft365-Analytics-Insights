import { useCallback, useEffect, useState } from 'react';

/** Only the result for the current request may supply an export ID. */
export function useReportSnapshot<P, T>(
  params: P | null,
  fetchSnapshot: (params: P, signal: AbortSignal) => Promise<T>,
  refreshToken = 0,
  delayMs = 0,
) {
  const key = params === null ? null : JSON.stringify(params);
  const [revision, setRevision] = useState(0);
  const request = JSON.stringify([key, refreshToken, revision]);
  const [result, setResult] = useState<{ key: string; request: string; data: T | null; error: unknown } | null>(null);
  const reload = useCallback(() => setRevision((n) => n + 1), []);

  useEffect(() => {
    if (params === null || key === null) return;
    const controller = new AbortController();
    const load = () => fetchSnapshot(params, controller.signal)
      .then((data) => {
        if (!controller.signal.aborted) setResult({ key, request, data, error: null });
      })
      .catch((error: unknown) => {
        if (!controller.signal.aborted) setResult({ key, request, data: null, error });
      });
    const timer = delayMs > 0 ? setTimeout(load, delayMs) : null;
    if (timer === null) void load();
    return () => {
      if (timer !== null) clearTimeout(timer);
      controller.abort();
    };
    // Depend on the parameter values, not the caller's object identity.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key, request, fetchSnapshot, delayMs]);

  const current = key !== null && result?.request === request;
  return {
    data: result?.key === key ? result.data : null,
    error: current ? result.error : null,
    loading: key !== null && !current,
    reload,
  };
}

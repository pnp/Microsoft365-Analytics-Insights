export type ReportCsvExportOptions = {
  excelLocale?: string;
  top?: number;
  signal?: AbortSignal;
};

export function reportCsvQuery(params: Record<string, string>, { top = 500, excelLocale }: ReportCsvExportOptions) {
  const query = new URLSearchParams({ ...params, top: String(top) });
  if (excelLocale) query.set('excelLocale', excelLocale);
  return query;
}

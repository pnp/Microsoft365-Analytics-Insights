export type ReportCsvExportOptions = {
  excelLocale?: string;
  top?: number;
  signal?: AbortSignal;
};

export function reportCsvQuery(params: Record<string, string>, { top = 500, excelLocale }: ReportCsvExportOptions) {
  return withExcelCsvLocale(new URLSearchParams({ ...params, top: String(top) }), excelLocale);
}

export function withExcelCsvLocale(query: URLSearchParams, excelLocale?: string) {
  if (excelLocale) query.set('excelLocale', excelLocale);
  return query;
}

export function reportCsvDialect(excelLocale?: string) {
  const locale = excelLocale?.toLowerCase();
  if (locale === 'es-es') return { separator: ';', decimalSeparator: ',', excel: true } as const;
  return { separator: ',', decimalSeparator: '.', excel: locale === 'en-gb' } as const;
}

export function reportCsvFileName(filename: string, excelLocale?: string) {
  return reportCsvDialect(excelLocale).excel ? filename.replace(/\.csv$/, '-excel.csv') : filename;
}

/** Neutralise tenant text before quoting; quotes alone do not stop spreadsheet formulas. */
export function reportCsvCell(value: string | number, separator: ',' | ';', decimalSeparator: '.' | ',' = '.'): string {
  if (typeof value === 'number') return String(value).replace('.', decimalSeparator);
  const text = /^[=+\-@\t\r]/.test(value) ? `'${value}` : value;
  return /[",\r\n]/.test(text) || text.includes(separator)
    ? `"${text.replace(/"/g, '""')}"`
    : text;
}

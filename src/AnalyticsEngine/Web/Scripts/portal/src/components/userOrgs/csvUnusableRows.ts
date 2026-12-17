import { saveBlob } from '../../api/download';
import type { UserOrgCsvUnusableRow } from '../../types/userOrgs';

export interface UnusableRowsCsvText {
  lineHeader: string;
  userHeader: string;
  valueHeader: string;
  reasonHeader: string;
}

type CsvSeparator = ',' | ';';

export function csvCell(value: string, separator: CsvSeparator = ','): string {
  const neutralised = /^[=+\-@\t\r]/.test(value) ? `'${value}` : value;
  return /[",\r\n]/.test(neutralised) || neutralised.includes(separator)
    ? `"${neutralised.replace(/"/g, '""')}"`
    : neutralised;
}

function csvRecord(row: string[], separator: CsvSeparator = ','): string {
  return row.map((field) => csvCell(field, separator)).join(separator);
}

/** A whole CSV document - UTF-8 with a byte order mark, so Excel reads accents and non-Latin names correctly. */
export function csvDocument(rows: string[][], separator: CsvSeparator = ','): string {
  return `\uFEFF${rows.map((row) => csvRecord(row, separator)).join('\r\n')}\r\n`;
}

/** More rows for the comma-delimited import change log, built a page at a time. */
export function csvRows(rows: string[][]): string {
  return rows.map((row) => `${csvRecord(row)}\r\n`).join('');
}

/** Builds the Excel-friendly UTF-8 CSV listing rows the server refused to import. */
export function buildUnusableRowsCsv(
  rows: UserOrgCsvUnusableRow[],
  text: UnusableRowsCsvText,
  reasonForCode: (code: string) => string,
  separator: CsvSeparator = ',',
): string {
  return csvDocument([
    [text.lineHeader, text.userHeader, text.valueHeader, text.reasonHeader],
    ...rows.map((row) => [String(row.lineNumber), row.upn ?? '', row.orgValue ?? '', reasonForCode(row.code)]),
  ], separator);
}

/** A download name derived from the uploaded file's, with a suffix saying what it is. */
export function derivedFileName(originalName: string | null | undefined, fallbackBase: string, suffix: string): string {
  const base = (originalName?.trim() || fallbackBase).replace(/\.[^.\\\/]*$/, '');
  return `${base}-${suffix}.csv`;
}

export function unusableRowsFileName(originalName: string | null | undefined, fallbackBase: string): string {
  return derivedFileName(originalName, fallbackBase, 'rows-to-fix');
}

/** Hands a CSV document to the browser as a download: one string, or its pieces in order. */
export function downloadCsv(csv: string | string[], fileName: string): void {
  saveBlob(new Blob(Array.isArray(csv) ? csv : [csv], { type: 'text/csv;charset=utf-8' }), fileName);
}

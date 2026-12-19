using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Common.Entities.CopilotAdoption
{
    /// <summary>
    /// One column of a CSV export: its heading and how to get the value out of a row.
    /// </summary>
    public class CsvColumn<T>
    {
        public CsvColumn(string header, Func<T, object> value)
        {
            Header = header;
            Value = value;
        }

        public string Header { get; }

        public Func<T, object> Value { get; }
    }

    /// <summary>
    /// CSV writing shared by the report exports. By default, writes RFC 4180 CSV.
    ///
    /// Written by hand rather than pulled from a library because the three things that actually go
    /// wrong with exported user lists all need deliberate handling, and all three are invisible until a
    /// customer hits them:
    ///
    /// <list type="number">
    ///   <item><b>Unicode.</b> Real tenants have users, departments and file names in Greek, Cyrillic,
    ///   Japanese and so on. The output is UTF-8 <i>with a BOM</i>, because Excel on Windows assumes the
    ///   local ANSI code page for a BOM-less CSV and will render "Καλημέρα" as mojibake - in a document
    ///   that is about to be sent to an executive.</item>
    ///
    ///   <item><b>CSV injection.</b> Values that begin with <c>=</c>, <c>+</c>, <c>-</c>, <c>@</c> or a
    ///   control character are treated as formulas by Excel and Google Sheets. Job titles and department
    ///   names come from the customer's own directory and are not trusted input, so they are prefixed
    ///   with an apostrophe, which Excel strips on display.</item>
    ///
    ///   <item><b>Culture.</b> The default format is invariant. An explicit Excel locale uses that
    ///   locale's list and decimal separators, without changing the column schema or date format.</item>
    /// </list>
    /// </summary>
    public static class CsvSerialiser
    {
        /// <summary>Characters that make a spreadsheet treat a cell as a formula.</summary>
        private static readonly char[] FormulaTriggers = { '=', '+', '-', '@', '\t', '\r' };

        private static readonly char[] StandardQuoteTriggers = { ',', '"', '\r', '\n' };

        /// <summary>
        /// Only an explicit, supported portal locale selects the Excel dialect. Ignore server culture,
        /// browser request language and Windows user overrides.
        /// </summary>
        public static CultureInfo ExcelCulture(string locale)
        {
            if (string.Equals(locale, "es-ES", StringComparison.OrdinalIgnoreCase))
                return CultureInfo.GetCultureInfo("es-ES");
            if (string.Equals(locale, "en-GB", StringComparison.OrdinalIgnoreCase))
                return CultureInfo.GetCultureInfo("en-GB");
            return null;
        }

        /// <summary>
        /// Serialises rows to an RFC 4180 CSV document (CRLF line endings, quoted where required).
        /// Does not include a byte-order mark - see <see cref="ToBytes{T}"/> for the file payload.
        /// </summary>
        public static string ToCsv<T>(IEnumerable<T> rows, IReadOnlyList<CsvColumn<T>> columns) =>
            ToCsv(rows, columns, null);

        private static string ToCsv<T>(IEnumerable<T> rows, IReadOnlyList<CsvColumn<T>> columns, CultureInfo excelCulture)
        {
            if (columns == null) throw new ArgumentNullException(nameof(columns));

            var sb = new StringBuilder();
            var separator = excelCulture?.TextInfo.ListSeparator ?? ",";
            var numberCulture = excelCulture ?? CultureInfo.InvariantCulture;
            var quoteTriggers = separator == "," ? StandardQuoteTriggers : new[] { separator[0], '"', '\r', '\n' };

            sb.Append(string.Join(separator, columns.Select(c => Escape(c.Header, quoteTriggers))));
            sb.Append("\r\n");

            foreach (var row in rows ?? Enumerable.Empty<T>())
            {
                sb.Append(string.Join(separator, columns.Select(c => Escape(Format(SafeValue(c, row), numberCulture), quoteTriggers))));
                sb.Append("\r\n");
            }

            return sb.ToString();
        }

        /// <summary>
        /// The bytes to hand back as a downloadable file: UTF-8 with a BOM so Excel reads non-ASCII
        /// user and department names correctly.
        /// </summary>
        public static byte[] ToBytes<T>(IEnumerable<T> rows, IReadOnlyList<CsvColumn<T>> columns) =>
            ToBytes(rows, columns, null);

        /// <summary>Writes the same columns for an explicit <see cref="ExcelCulture"/>, or the standard CSV when null.</summary>
        public static byte[] ToBytes<T>(IEnumerable<T> rows, IReadOnlyList<CsvColumn<T>> columns, CultureInfo excelCulture)
        {
            var csv = ToCsv(rows, columns, excelCulture);
            var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
            return encoding.GetPreamble().Concat(encoding.GetBytes(csv)).ToArray();
        }

        /// <summary>
        /// A download file name that is stable, sortable and safe on every OS, e.g.
        /// <c>copilot-licensed-users-2026-08-20.csv</c>.
        /// </summary>
        public static string FileName(string prefix, DateTime generatedUtc)
        {
            var safePrefix = new string((prefix ?? "export")
                .Select(ch => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' ? ch : '-')
                .ToArray());

            return $"{safePrefix}-{generatedUtc:yyyy-MM-dd}.csv";
        }

        /// <summary>
        /// Reads one cell, turning an accessor failure into an empty cell rather than a failed export.
        /// A 20,000-row licence report should not be lost to one null navigation property.
        /// </summary>
        private static object SafeValue<T>(CsvColumn<T> column, T row)
        {
            try
            {
                return column.Value(row);
            }
            catch (NullReferenceException)
            {
                return null;
            }
        }

        /// <summary>Render fractional numbers for the selected dialect; dates remain invariant.</summary>
        private static string Format(object value, CultureInfo numberCulture)
        {
            switch (value)
            {
                case null:
                    return string.Empty;

                case string s:
                    return s;

                case bool b:
                    // "Yes"/"No" rather than "True"/"False": these files are read by people, and Excel
                    // does not coerce them into anything unexpected.
                    return b ? "Yes" : "No";

                case DateTime dt:
                    return dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

                case double d:
                    return d.ToString("0.##", numberCulture);

                case float f:
                    return f.ToString("0.##", numberCulture);

                case decimal m:
                    return m.ToString("0.##", numberCulture);

                case IFormattable formattable:
                    return formattable.ToString(null, CultureInfo.InvariantCulture);

                default:
                    return value.ToString();
            }
        }

        /// <summary>
        /// Quotes and escapes a single field per RFC 4180, and neutralises spreadsheet formula
        /// injection. Internal so the behaviour can be asserted directly by unit tests.
        /// </summary>
        internal static string Escape(string value) => Escape(value, StandardQuoteTriggers);

        private static string Escape(string value, char[] quoteTriggers)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            var text = value;

            // Defuse formulas before quoting. The apostrophe is inside the quoted field, which is what
            // Excel and Sheets look for; they strip it when displaying the cell.
            if (FormulaTriggers.Contains(text[0]))
            {
                text = "'" + text;
            }

            var mustQuote = text.IndexOfAny(quoteTriggers) >= 0
                            || text != text.Trim();

            if (!mustQuote)
            {
                return text;
            }

            return "\"" + text.Replace("\"", "\"\"") + "\"";
        }
    }
}

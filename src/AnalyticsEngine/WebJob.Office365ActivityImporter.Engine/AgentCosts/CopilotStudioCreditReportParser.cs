using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace WebJob.Office365ActivityImporter.Engine.AgentCosts
{
    /// <summary>
    /// Reads a downloaded Copilot Credit usage report (<c>FeatureDetailsPerResource</c>) row by row.
    /// </summary>
    /// <remarks>
    /// <para><b>Formats.</b> Microsoft's REST reference documents the download as a gzip-compressed CSV; its tutorial
    /// documents a <c>format: "json"</c> request option, which is what the importer asks for, and a JSON array is what a
    /// live tenant returned. Both are read: a body that starts with <c>[</c> is JSON, anything else is CSV with a header
    /// row. The compression arrives either as <c>Content-Encoding: gzip</c> or as an <c>application/gzip</c> body, so the
    /// bytes are sniffed for the gzip signature (0x1F 0x8B) rather than trusting a header, at most
    /// <see cref="MaxGzipLayers"/> times.</para>
    /// <para><b>Shape.</b> Column names are Microsoft's (<c>ConsumptionDate</c>, <c>EnvironmentID</c>,
    /// <c>ResourceID</c>, <c>ResourceName</c>, <c>Feature</c>, <c>BilledCredits</c>, <c>NonBilledCredits</c>, ...), matched
    /// without regard to case; repeated names fail the read. Unpopulated text arrives as an empty string, which is read as "not reported" (null).
    /// <c>ConsumptionDate</c> has no offset ("2026-11-01T00:00:00") and is a UTC day. The credit columns are required
    /// numbers: a row without them fails the read rather than counting as zero.</para>
    /// <para><b>Streaming.</b> Rows are handed to a callback as they are parsed, so memory stays flat however large the
    /// report is; only the importer's per-slice totals are kept.</para>
    /// </remarks>
    public static class CopilotStudioCreditReportParser
    {
        public const int MaxGzipLayers = 2;

        /// <summary>
        /// A ceiling on rows read from one report. A month of a very large tenant's agents, features, channels, tools and
        /// models is far below it; reaching it means something is wrong, and nothing is stored.
        /// </summary>
        public const int MaxRows = 5000000;

        // Microsoft sends no offset today; an explicit 'Z' would mean the same UTC day, so it is accepted too. Any other offset
        // is not: it would move the row to a different day.
        private static readonly string[] DateFormats =
        {
            "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", "yyyy-MM-dd",
            "yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'",
        };

        /// <summary>Reads every row of <paramref name="body"/>. Returns how many there were.</summary>
        public static int Read(Stream body, Action<CopilotStudioReportRow> onRow)
        {
            if (body == null) throw new ArgumentNullException(nameof(body));
            if (onRow == null) throw new ArgumentNullException(nameof(onRow));

            try
            {
                var decoded = Decompress(body, 0);
                using (var reader = new StreamReader(decoded, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true))
                {
                    while (reader.Peek() >= 0 && (char.IsWhiteSpace((char)reader.Peek()) || reader.Peek() == '\uFEFF')) reader.Read();
                    if (reader.Peek() < 0)
                    {
                        // Not the documented empty answers (an empty JSON array, or a CSV with only its header): no body at all.
                        throw new AgentCostIncompleteReadException(
                            "The Copilot Credit usage report Microsoft returned was empty - not even a header or an empty list - so "
                            + "what it holds is unknown. Nothing was stored; a new report will be requested.");
                    }

                    return reader.Peek() == '[' ? ReadJson(reader, onRow) : ReadCsv(reader, onRow);
                }
            }
            catch (InvalidDataException ex)
            {
                throw new AgentCostIncompleteReadException(
                    "The Copilot Credit usage report could not be decompressed (" + ex.Message + "). Nothing was stored.");
            }
            catch (JsonException ex)
            {
                throw new AgentCostIncompleteReadException(
                    "The Copilot Credit usage report is not complete, valid JSON (" + ex.Message + "). Nothing was stored.");
            }
        }

        private static Stream Decompress(Stream stream, int layers)
        {
            var head = new byte[2];
            var read = 0;
            while (read < head.Length)
            {
                var n = stream.Read(head, read, head.Length - read);
                if (n == 0) break;
                read += n;
            }

            var replay = new PrefixedStream(head, read, stream);
            if (read == 2 && head[0] == 0x1F && head[1] == 0x8B && layers < MaxGzipLayers)
            {
                return Decompress(new GZipStream(replay, CompressionMode.Decompress), layers + 1);
            }

            return replay;
        }

        private static int ReadJson(TextReader text, Action<CopilotStudioReportRow> onRow)
        {
            var count = 0;
            var settings = new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error };
            var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var json = new JsonTextReader(text)
            {
                // Dates stay strings (they carry no offset and are parsed below as UTC days), and numbers are read as
                // decimals so two-decimal credit values are never rounded through a double.
                DateParseHandling = DateParseHandling.None,
                FloatParseHandling = FloatParseHandling.Decimal,
                CloseInput = false,
            })
            {
                if (!json.Read() || json.TokenType != JsonToken.StartArray)
                {
                    throw new AgentCostIncompleteReadException("The Copilot Credit usage report is JSON but not a list of rows. Nothing was stored.");
                }

                while (true)
                {
                    if (!json.Read())
                    {
                        throw new AgentCostIncompleteReadException(
                            "The Copilot Credit usage report ended part-way through its list of rows. Nothing was stored.");
                    }

                    if (json.TokenType == JsonToken.EndArray) break;
                    if (json.TokenType != JsonToken.StartObject)
                    {
                        throw new AgentCostIncompleteReadException(
                            $"Row {count + 1} of the Copilot Credit usage report is not a JSON object. Nothing was stored.");
                    }

                    count++;
                    EnsureWithinCeiling(count);
                    JObject row;
                    try
                    {
                        row = JObject.Load(json, settings);
                    }
                    catch (JsonReaderException)
                    {
                        // The parser error may include a field name from the response.
                        throw new AgentCostIncompleteReadException(
                            $"Row {count} of the Copilot Credit usage report has invalid JSON or repeated fields. Nothing was stored.");
                    }

                    fields.Clear();
                    foreach (var property in row.Properties())
                    {
                        if (!fields.Add(property.Name))
                        {
                            throw new AgentCostIncompleteReadException(
                                $"Row {count} of the Copilot Credit usage report repeats a JSON field. Nothing was stored.");
                        }
                    }

                    onRow(Map(name => Value(row, name), count));
                }

                // Anything but whitespace after the list means the body is not the report we think it is.
                if (json.Read())
                {
                    throw new AgentCostIncompleteReadException(
                        "The Copilot Credit usage report has content after its list of rows. Nothing was stored.");
                }
            }

            return count;
        }

        private static int ReadCsv(TextReader text, Action<CopilotStudioReportRow> onRow)
        {
            var header = ReadCsvRecord(text);
            if (header == null)
            {
                throw new AgentCostIncompleteReadException("The Copilot Credit usage report has no header row. Nothing was stored.");
            }

            var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < header.Count; i++)
            {
                var name = header[i].Trim().Trim('\uFEFF');
                if (name.Length == 0) continue;
                if (columns.ContainsKey(name))
                {
                    throw new AgentCostIncompleteReadException(
                        "The Copilot Credit usage report repeats a CSV column name. Nothing was stored.");
                }
                columns.Add(name, i);
            }

            foreach (var required in new[] { "ConsumptionDate", "BilledCredits", "NonBilledCredits" })
            {
                if (!columns.ContainsKey(required))
                {
                    throw new AgentCostIncompleteReadException(
                        $"The Copilot Credit usage report has no '{required}' column, so it is not the daily per-agent report the "
                        + "importer asked for. Nothing was stored.");
                }
            }

            var count = 0;
            List<string> record;
            while ((record = ReadCsvRecord(text)) != null)
            {
                if (record.Count == 1 && string.IsNullOrWhiteSpace(record[0])) continue;
                count++;
                EnsureWithinCeiling(count);

                if (record.Count != header.Count)
                {
                    // A record cut short is what a truncated download looks like.
                    throw new AgentCostIncompleteReadException(
                        $"Row {count} of the Copilot Credit usage report has {record.Count} values for {header.Count} columns, so the "
                        + "file is incomplete or malformed. Nothing was stored.");
                }

                var values = record;
                onRow(Map(name => columns.TryGetValue(name, out var index) ? new JValue(values[index]) : null, count));
            }

            return count;
        }

        private static void EnsureWithinCeiling(int count)
        {
            if (count > MaxRows)
            {
                throw new AgentCostIncompleteReadException(
                    $"The Copilot Credit usage report has more than {MaxRows:N0} rows, the importer's safety limit. Nothing was stored.");
            }
        }

        private static CopilotStudioReportRow Map(Func<string, JToken> value, int rowNumber)
        {
            return new CopilotStudioReportRow
            {
                ConsumptionDate = ParseDate(value("ConsumptionDate"), rowNumber),
                EnvironmentId = Text(value("EnvironmentID")),
                EnvironmentName = Text(value("EnvironmentName")),
                ResourceId = Text(value("ResourceID")),
                ResourceName = Text(value("ResourceName")),
                Feature = Text(value("Feature")),
                BilledCredits = RequiredDecimal(value("BilledCredits"), "BilledCredits", rowNumber),
                NonBilledCredits = RequiredDecimal(value("NonBilledCredits"), "NonBilledCredits", rowNumber),
            };
        }

        private static JToken Value(JObject row, string name) => row.GetValue(name, StringComparison.OrdinalIgnoreCase);

        /// <summary>Unpopulated text arrives as an empty string; it is "not reported", so it is stored as null.</summary>
        private static string Text(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return null;
            var s = token.Type == JTokenType.String ? token.Value<string>() : token.ToString(Formatting.None);
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }

        private static DateTime? ParseDate(JToken token, int rowNumber)
        {
            var s = Text(token);
            if (s == null) return null;

            // No offset is sent, and the day is a UTC day: parsed exactly, never through the host's time zone or calendar.
            if (DateTime.TryParseExact(s, DateFormats, CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
            {
                return DateTime.SpecifyKind(parsed.Date, DateTimeKind.Utc);
            }

            throw new AgentCostIncompleteReadException(
                $"Row {rowNumber} of the Copilot Credit usage report has a ConsumptionDate the importer cannot read. Nothing was stored.");
        }

        private static decimal RequiredDecimal(JToken token, string column, int rowNumber)
        {
            if (token != null && (token.Type == JTokenType.Float || token.Type == JTokenType.Integer))
            {
                return token.Value<decimal>();
            }

            // A CSV value, or a number sent quoted: read in the invariant culture so "1.50" is never one thousand five hundred.
            var s = token == null || token.Type == JTokenType.Null ? null : token.ToString(Formatting.None).Trim('"').Trim();
            if (!string.IsNullOrEmpty(s) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }

            throw new AgentCostIncompleteReadException(
                $"Row {rowNumber} of the Copilot Credit usage report has no numeric {column}. A missing credit figure is not zero, "
                + "so nothing was stored.");
        }

        /// <summary>
        /// One RFC 4180 record: fields separated by commas, optionally double-quoted, a doubled quote inside quotes is a
        /// quote, and a quoted field may span lines. Null at the end of the input.
        /// </summary>
        internal static List<string> ReadCsvRecord(TextReader text)
        {
            if (text.Peek() < 0) return null;

            var fields = new List<string>();
            var field = new StringBuilder();
            var quoted = false;
            var wasQuoted = false;

            while (true)
            {
                var next = text.Read();
                if (next < 0)
                {
                    if (quoted)
                    {
                        throw new AgentCostIncompleteReadException(
                            "The Copilot Credit usage report ended inside a quoted value, so it is incomplete. Nothing was stored.");
                    }
                    fields.Add(field.ToString());
                    return fields;
                }

                var c = (char)next;
                if (quoted)
                {
                    if (c == '"')
                    {
                        if (text.Peek() == '"') { text.Read(); field.Append('"'); }
                        else quoted = false;
                    }
                    else field.Append(c);
                    continue;
                }

                if (c == '"' && field.Length == 0 && !wasQuoted) { quoted = true; wasQuoted = true; continue; }
                if (c == ',') { fields.Add(field.ToString()); field.Clear(); wasQuoted = false; continue; }
                if (c == '\r') { if (text.Peek() == '\n') text.Read(); fields.Add(field.ToString()); return fields; }
                if (c == '\n') { fields.Add(field.ToString()); return fields; }
                field.Append(c);
            }
        }

        /// <summary>Replays the bytes already read to sniff the format, then the rest of the stream.</summary>
        private sealed class PrefixedStream : Stream
        {
            private readonly byte[] _prefix;
            private readonly int _prefixLength;
            private readonly Stream _inner;
            private int _position;

            public PrefixedStream(byte[] prefix, int prefixLength, Stream inner)
            {
                _prefix = prefix;
                _prefixLength = prefixLength;
                _inner = inner;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_position < _prefixLength)
                {
                    var n = Math.Min(count, _prefixLength - _position);
                    Array.Copy(_prefix, _position, buffer, offset, n);
                    _position += n;
                    return n;
                }
                return _inner.Read(buffer, offset, count);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) _inner.Dispose();
                base.Dispose(disposing);
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}

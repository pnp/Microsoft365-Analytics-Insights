using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Common.Entities.ConversationContent
{
    /// <summary>A stored message exactly as Graph returned it, and the form it is stored in.</summary>
    public sealed class ConversationContentOriginal
    {
        public ConversationContentFormat Format { get; set; }
        public string Text { get; set; }
    }

    /// <summary>
    /// Builds the original form of a message for storage, and renders a stored original as the plain text a reader or the
    /// summary model is given.
    /// </summary>
    /// <remarks>
    /// <para>Graph's <c>aiInteraction</c> carries a message in <c>body</c> (an <c>itemBody</c>, text or HTML) and, for some
    /// responses, in <c>attachments</c> (<c>aiInteractionAttachment</c>: <c>attachmentId</c>, <c>contentType</c>,
    /// <c>content</c>, <c>contentUrl</c>, <c>name</c>). A Microsoft 365 Copilot Chat response's body can be nothing but an
    /// <c>&lt;attachment id="…"&gt;&lt;/attachment&gt;</c> marker, with the answer in that attachment's inline
    /// <c>content</c>: an Adaptive Card as a JSON string. Storing the body alone would store the marker, so a message whose
    /// body holds an attachment marker, or that has an attachment with inline content, is stored as a versioned JSON
    /// envelope: the body, every attachment that has inline content, and in <c>references</c> the ids (only the ids, never
    /// a name or URL) of the attachments that have none. A reference attachment (a <c>contentUrl</c>, no inline content) is
    /// never fetched or stored.</para>
    /// <para>The envelope is what tells a marker from text that only looks like one. Rendering replaces a marker that names
    /// an inline attachment with that attachment's text, once; drops a marker that names a reference attachment; and keeps
    /// any other marker as the text it is, because a person can type the same syntax into a prompt. A Text or Html original
    /// has no marker by construction, so it is rendered as it is.</para>
    /// <para>Nothing here renders HTML. HTML is converted to text, and every caller shows the result as text.</para>
    /// </remarks>
    public static class ConversationContentRendering
    {
        public const int EnvelopeVersion = 1;
        public const string AdaptiveCardContentType = "application/vnd.microsoft.card.adaptive";

        /// <summary>The card element that holds a Copilot answer's text, without its markdown links.</summary>
        public const string MessageTextBlockId = "MessageTextField";

        private const string AttachmentMarkerPattern =
            @"<attachment\b[^>]*?\bid\s*=\s*""([^""]*)""[^>]*?(?:/>|>\s*</attachment\s*>)" +
            @"|&lt;attachment\b(?:(?!&gt;).)*?\bid\s*=\s*(?:&quot;|"")((?:(?!&quot;|"").)*)(?:&quot;|"")(?:(?!&gt;).)*?(?:/&gt;|&gt;\s*&lt;/attachment\s*&gt;)";
        private const RegexOptions AttachmentMarkerOptions =
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline;
        private static readonly TimeSpan SearchRegexTimeout = TimeSpan.FromMilliseconds(100);
        private static readonly TimeSpan SearchBodyRegexBudget = TimeSpan.FromMilliseconds(250);
        private static readonly Regex AttachmentMarker = new Regex(AttachmentMarkerPattern, AttachmentMarkerOptions);
        private static readonly Regex SearchAttachmentMarker = new Regex(AttachmentMarkerPattern, AttachmentMarkerOptions, SearchRegexTimeout);

        /// <summary>
        /// The original of one message: the body itself when it holds no attachment marker and no attachment has inline
        /// content, otherwise a <see cref="ConversationContentFormat.Envelope"/> of the body, the attachments that have
        /// inline content and the ids of those that do not.
        /// </summary>
        public static ConversationContentOriginal BuildOriginal(string bodyContentType, string bodyContent, IEnumerable<JToken> attachments)
        {
            var inline = new JArray();
            var references = new JArray();
            var referenceIds = new HashSet<string>(StringComparer.Ordinal);
            if (attachments != null)
            {
                foreach (var attachment in attachments.OfType<JObject>())
                {
                    var content = Str(attachment["content"]);
                    // Empty or blank content is no content: the attachment is a reference, kept as its id alone, never its name.
                    if (string.IsNullOrWhiteSpace(content))
                    {
                        var id = Str(attachment["attachmentId"]);
                        if (id != null && referenceIds.Add(id)) references.Add(id);
                        continue;
                    }
                    inline.Add(new JObject
                    {
                        ["attachmentId"] = Str(attachment["attachmentId"]),
                        ["contentType"] = Str(attachment["contentType"]),
                        ["name"] = Str(attachment["name"]),
                        ["content"] = content
                    });
                }
            }

            if (inline.Count == 0 && !AttachmentMarker.IsMatch(bodyContent ?? string.Empty))
            {
                return new ConversationContentOriginal
                {
                    Format = IsHtml(bodyContentType) ? ConversationContentFormat.Html : ConversationContentFormat.Text,
                    Text = bodyContent ?? string.Empty
                };
            }

            var envelope = new JObject
            {
                ["v"] = EnvelopeVersion,
                ["body"] = new JObject { ["contentType"] = bodyContentType, ["content"] = bodyContent },
                ["attachments"] = inline
            };
            if (references.Count > 0) envelope["references"] = references;
            return new ConversationContentOriginal
            {
                Format = ConversationContentFormat.Envelope,
                Text = envelope.ToString(Formatting.None)
            };
        }

        /// <summary>
        /// Plain text for a stored original: HTML converted to text and, in an envelope, each attachment marker replaced by
        /// the text of the inline attachment it names, dropped when it names a reference attachment, and otherwise kept as
        /// typed. Inline attachments no marker names are added at the end, so no stored text is hidden. Null when the
        /// original cannot be read.
        /// </summary>
        public static string ToPlainText(ConversationContentFormat format, string original) => ToPlainText(format, original, null);

        /// <summary>Use the same rendering for search, without letting pathological markup block a candidate page.</summary>
        public static string ToPlainTextForSearch(ConversationContentFormat format, string original)
        {
            try
            {
                return ToPlainText(format, original, format == ConversationContentFormat.Text ? null : Stopwatch.StartNew());
            }
            catch (RegexMatchTimeoutException)
            {
                // The exception contains the original. Do not log it or mark this as a verified match.
                return null;
            }
        }

        private static string ToPlainText(ConversationContentFormat format, string original, Stopwatch search)
        {
            if (original == null) return null;
            switch (format)
            {
                case ConversationContentFormat.Text:
                    // Typed text keeps its spacing and indentation, as in code pasted into a prompt: only line endings and
                    // the blank ends change. Text derived from HTML is normalised in full.
                    return TrimEnds(NormaliseLineEndings(original));
                case ConversationContentFormat.Html:
                    return Normalise(HtmlToText(original, search));
                case ConversationContentFormat.Envelope:
                    var envelope = Parse(original) as JObject;
                    if (envelope == null) return null;
                    var body = envelope["body"] as JObject;
                    var html = IsHtml(Str(body?["contentType"]));
                    var texts = new Dictionary<string, string>(StringComparer.Ordinal);
                    var order = new List<string>();
                    var unnamed = new List<string>();
                    foreach (var attachment in (envelope["attachments"] as JArray ?? new JArray()).OfType<JObject>())
                    {
                        var text = AttachmentText(Str(attachment["contentType"]), Str(attachment["content"]));
                        var id = Str(attachment["attachmentId"]);
                        if (id == null || texts.ContainsKey(id)) { unnamed.Add(text); continue; }
                        texts[id] = text;
                        order.Add(id);
                    }
                    var references = new HashSet<string>(
                        (envelope["references"] as JArray ?? new JArray()).Select(Str).Where(id => id != null), StringComparer.Ordinal);
                    var used = new HashSet<string>(StringComparer.Ordinal);
                    var result = new StringBuilder(ReplaceMarkers(Str(body?["content"]) ?? string.Empty, html, texts, used, references, search));
                    foreach (var extra in order.Where(id => !used.Contains(id)).Select(id => texts[id]).Concat(unnamed))
                    {
                        if (string.IsNullOrWhiteSpace(extra)) continue;
                        result.Append("\n\n").Append(extra);
                    }
                    // A text body keeps its spacing, as a Text original does; an HTML body is normalised in full.
                    return html ? Normalise(result.ToString()) : TrimEnds(NormaliseLineEndings(result.ToString()));
                default:
                    return null;
            }
        }

        /// <summary>
        /// The readable text of one inline attachment. An Adaptive Card gives the text of its
        /// <see cref="MessageTextBlockId"/> TextBlock, or else of all its TextBlocks; any other content is text already.
        /// </summary>
        internal static string AttachmentText(string contentType, string content)
        {
            if (content == null) return string.Empty;
            if (!string.Equals(contentType, AdaptiveCardContentType, StringComparison.OrdinalIgnoreCase)) return content;
            var card = Parse(content);
            if (card == null) return content;
            var blocks = new List<JObject>();
            CollectTextBlocks(card, blocks);
            var message = blocks.FirstOrDefault(b => string.Equals(Str(b["id"]), MessageTextBlockId, StringComparison.Ordinal));
            if (message != null) return Str(message["text"]) ?? string.Empty;
            return string.Join("\n\n", blocks.Select(b => Str(b["text"])).Where(t => !string.IsNullOrWhiteSpace(t)));
        }

        /// <summary>HTML as readable text: block ends become line breaks, tags are dropped and entities decoded.</summary>
        internal static string HtmlToText(string html) => HtmlToText(html, null);

        private static string HtmlToText(string html, Stopwatch search)
        {
            if (string.IsNullOrEmpty(html)) return string.Empty;
            var text = Regex.Replace(html, @"<(script|style)\b[^>]*>.*?</\1\s*>", " ",
                RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, RegexTimeout(search));
            text = Regex.Replace(text, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout(search));
            text = Regex.Replace(text, @"</(p|div|li|tr|h[1-6]|blockquote|pre|table|ul|ol)\s*>", "\n",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout(search));
            text = Regex.Replace(text, @"<li\b[^>]*>", "- ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout(search));
            text = Regex.Replace(text, @"<[^>]*>", string.Empty, RegexOptions.None, RegexTimeout(search));
            return WebUtility.HtmlDecode(text);
        }

        private static TimeSpan RegexTimeout(Stopwatch search)
        {
            CheckSearchBudget(search);
            return search == null ? Regex.InfiniteMatchTimeout : SearchRegexTimeout;
        }

        private static void CheckSearchBudget(Stopwatch search)
        {
            if (search != null && search.Elapsed >= SearchBodyRegexBudget) throw new RegexMatchTimeoutException();
        }

        private static string ReplaceMarkers(string content, bool html, IDictionary<string, string> texts, ISet<string> used,
            ISet<string> references, Stopwatch search)
        {
            var result = new StringBuilder(content.Length);
            var at = 0;
            var dropped = false;
            CheckSearchBudget(search);
            foreach (Match marker in (search == null ? AttachmentMarker : SearchAttachmentMarker).Matches(content))
            {
                CheckSearchBudget(search);
                AppendSegment(result, content.Substring(at, marker.Index - at), html, dropped, search);
                var id = marker.Groups[1].Success ? marker.Groups[1].Value : WebUtility.HtmlDecode(marker.Groups[2].Value);
                dropped = false;
                if (texts.TryGetValue(id, out var text))
                {
                    // Each attachment is rendered once, at its first marker: a body that repeats a marker must not repeat its text.
                    if (used.Add(id)) result.Append(text); else dropped = true;
                }
                else if (references.Contains(id))
                {
                    dropped = true;
                }
                else
                {
                    // No attachment of this message has that id, so it is text the person typed, not a marker, and it is kept
                    // as literal text. In an HTML body a raw marker is decoded but not stripped as markup, so it reads as the
                    // escaped form does.
                    result.Append(!html ? marker.Value : marker.Groups[1].Success ? WebUtility.HtmlDecode(marker.Value) : HtmlToText(marker.Value, search));
                }
                at = marker.Index + marker.Length;
            }
            AppendSegment(result, content.Substring(at), html, dropped, search);
            return result.ToString();
        }

        /// <summary>Appends body text; a marker dropped from between two spaces leaves one space, not two.</summary>
        private static void AppendSegment(StringBuilder result, string segment, bool html, bool afterDroppedMarker, Stopwatch search)
        {
            if (html)
            {
                result.Append(HtmlToText(segment, search));
                return;
            }
            if (afterDroppedMarker && segment.Length > 0 && segment[0] == ' ' && result.Length > 0 && result[result.Length - 1] == ' ')
                segment = segment.Substring(1);
            result.Append(segment);
        }

        private static string Normalise(string text)
        {
            text = NormaliseLineEndings(text);
            text = Regex.Replace(text, @"[ \t\f\v\u00a0]+", " ");
            text = Regex.Replace(text, @" *\n *", "\n");
            text = Regex.Replace(text, @"\n{3,}", "\n\n");
            return text.Trim();
        }

        private static string NormaliseLineEndings(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

        /// <summary>Drops blank lines at the start and white space at the end, and keeps the first line's indentation.</summary>
        private static string TrimEnds(string text) => LeadingBlankLines.Replace(text, string.Empty).TrimEnd();

        private static readonly Regex LeadingBlankLines = new Regex(@"\A(?:[^\S\n]*\n)+", RegexOptions.CultureInvariant);

        private static void CollectTextBlocks(JToken token, List<JObject> blocks)
        {
            if (token is JObject obj)
            {
                if (string.Equals(Str(obj["type"]), "TextBlock", StringComparison.Ordinal) && Str(obj["text"]) != null)
                    blocks.Add(obj);
                foreach (var property in obj.Properties()) CollectTextBlocks(property.Value, blocks);
            }
            else if (token is JArray array)
            {
                foreach (var item in array) CollectTextBlocks(item, blocks);
            }
        }

        private static bool IsHtml(string contentType) => string.Equals(contentType, "html", StringComparison.OrdinalIgnoreCase);

        /// <summary>A string value, or null. Dates stay exactly as written: see <see cref="Parse"/>.</summary>
        private static string Str(JToken token)
        {
            if (token == null) return null;
            if (token.Type == JTokenType.String) return (string)token;
            if (token.Type == JTokenType.Date) return ((DateTime)token).ToString("o", System.Globalization.CultureInfo.InvariantCulture);
            return null;
        }

        /// <summary>JSON without date parsing, so a value that looks like a date is kept as the string it is.</summary>
        private static JToken Parse(string json)
        {
            try
            {
                using (var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None, MaxDepth = 128 })
                    return JToken.ReadFrom(reader);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}

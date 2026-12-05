using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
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
    /// <c>content</c>: an Adaptive Card as a JSON string. Storing the body alone would store the marker, so a message
    /// with inline attachment content is stored as a versioned JSON envelope of the body and every attachment that has
    /// inline content. A reference attachment (a <c>contentUrl</c>, no inline content) is never fetched or stored.</para>
    /// <para>Nothing here renders HTML. HTML is converted to text, and every caller shows the result as text.</para>
    /// </remarks>
    public static class ConversationContentRendering
    {
        public const int EnvelopeVersion = 1;
        public const string AdaptiveCardContentType = "application/vnd.microsoft.card.adaptive";

        /// <summary>The card element that holds a Copilot answer's text, without its markdown links.</summary>
        public const string MessageTextBlockId = "MessageTextField";

        private static readonly Regex AttachmentMarker = new Regex(
            @"<attachment\b[^>]*?\bid\s*=\s*""([^""]*)""[^>]*?(?:/>|>\s*</attachment\s*>)" +
            @"|&lt;attachment\b(?:(?!&gt;).)*?\bid\s*=\s*(?:&quot;|"")((?:(?!&quot;|"").)*)(?:&quot;|"")(?:(?!&gt;).)*?(?:/&gt;|&gt;\s*&lt;/attachment\s*&gt;)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);

        /// <summary>
        /// The original of one message: the body itself when no attachment has inline content, otherwise a
        /// <see cref="ConversationContentFormat.Envelope"/> of the body and the attachments that have inline content.
        /// </summary>
        public static ConversationContentOriginal BuildOriginal(string bodyContentType, string bodyContent, IEnumerable<JToken> attachments)
        {
            var inline = new JArray();
            if (attachments != null)
            {
                foreach (var attachment in attachments.OfType<JObject>())
                {
                    var content = Str(attachment["content"]);
                    if (content == null) continue;
                    inline.Add(new JObject
                    {
                        ["attachmentId"] = Str(attachment["attachmentId"]),
                        ["contentType"] = Str(attachment["contentType"]),
                        ["name"] = Str(attachment["name"]),
                        ["content"] = content
                    });
                }
            }

            if (inline.Count == 0)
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
            return new ConversationContentOriginal
            {
                Format = ConversationContentFormat.Envelope,
                Text = envelope.ToString(Formatting.None)
            };
        }

        /// <summary>
        /// Plain text for a stored original: HTML converted to text, and each attachment marker replaced by the text of
        /// the attachment it names. Inline attachments no marker names are added at the end, so no stored text is hidden.
        /// Null when the original cannot be read.
        /// </summary>
        public static string ToPlainText(ConversationContentFormat format, string original)
        {
            if (original == null) return null;
            switch (format)
            {
                case ConversationContentFormat.Text:
                    // Typed text keeps its spacing and indentation, as in code pasted into a prompt: only line endings and
                    // the blank ends change. Text derived from HTML or an envelope is normalised in full.
                    return TrimEnds(NormaliseLineEndings(ReplaceMarkers(original, false, null, null)));
                case ConversationContentFormat.Html:
                    return Normalise(ReplaceMarkers(original, true, null, null));
                case ConversationContentFormat.Envelope:
                    var envelope = Parse(original) as JObject;
                    if (envelope == null) return null;
                    var body = envelope["body"] as JObject;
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
                    var used = new HashSet<string>(StringComparer.Ordinal);
                    var result = new StringBuilder(ReplaceMarkers(Str(body?["content"]) ?? string.Empty,
                        IsHtml(Str(body?["contentType"])), texts, used));
                    foreach (var extra in order.Where(id => !used.Contains(id)).Select(id => texts[id]).Concat(unnamed))
                    {
                        if (string.IsNullOrWhiteSpace(extra)) continue;
                        result.Append("\n\n").Append(extra);
                    }
                    return Normalise(result.ToString());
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
        internal static string HtmlToText(string html)
        {
            if (string.IsNullOrEmpty(html)) return string.Empty;
            var text = Regex.Replace(html, @"<(script|style)\b[^>]*>.*?</\1\s*>", " ",
                RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);
            text = Regex.Replace(text, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            text = Regex.Replace(text, @"</(p|div|li|tr|h[1-6]|blockquote|pre|table|ul|ol)\s*>", "\n",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            text = Regex.Replace(text, @"<li\b[^>]*>", "- ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            text = Regex.Replace(text, @"<[^>]*>", string.Empty);
            return WebUtility.HtmlDecode(text);
        }

        private static string ReplaceMarkers(string content, bool html, IDictionary<string, string> texts, ISet<string> used)
        {
            var result = new StringBuilder(content.Length);
            var at = 0;
            foreach (Match marker in AttachmentMarker.Matches(content))
            {
                var segment = content.Substring(at, marker.Index - at);
                result.Append(html ? HtmlToText(segment) : segment);
                var id = marker.Groups[1].Success ? marker.Groups[1].Value : WebUtility.HtmlDecode(marker.Groups[2].Value);
                // Each attachment is rendered once, at its first marker: a body that repeats a marker must not repeat its text.
                if (texts != null && texts.TryGetValue(id, out var text) && (used == null || used.Add(id)))
                    result.Append(text);
                at = marker.Index + marker.Length;
            }
            var rest = content.Substring(at);
            result.Append(html ? HtmlToText(rest) : rest);
            return result.ToString();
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

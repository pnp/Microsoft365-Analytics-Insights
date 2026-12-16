using Common.Entities.ConversationContent;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Web.AnalyticsWeb.Models.ConversationContent
{
    /// <summary>
    /// What a list of threads shows of each conversation before it is opened: its opening line and, in a search, the words
    /// around the match.
    /// </summary>
    /// <remarks>
    /// <c>list_threads</c> searches the stored originals. A match in plain text or in a response summary is certain. One in
    /// HTML or an envelope can be in markup, a JSON key or a reference no reader sees, so it is checked here against the text
    /// a reader is shown (<see cref="ConversationContentRendering.ToPlainText"/>), ignoring case, accents, kana type and
    /// width as the database's <c>Latin1_General_100_CI_AI</c> comparison does. A thread none of whose matches survives
    /// that check is left out of the page. A certain match is never dropped: when this server cannot place it, its snippet
    /// is the start of the message, with nothing marked.
    /// </remarks>
    internal static class ConversationThreadText
    {
        /// <summary>Longest search text, in UTF-16 code units, as <c>list_threads</c> counts it.</summary>
        internal const int MaximumSearch = 100;

        /// <summary>Longest opening line, in characters.</summary>
        internal const int OpeningLength = 300;

        /// <summary>Characters kept either side of a match, before a word cut in two is dropped.</summary>
        internal const int SnippetContext = 80;

        /// <summary><c>list_threads</c> cuts a plain-text opening at this many characters.</summary>
        internal const int StoredPreviewLength = 2000;

        internal const string FoundInMessage = "message";
        internal const string FoundInSummary = "summary";

        private const CompareOptions Comparison =
            CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreKanaType | CompareOptions.IgnoreWidth;

        private static readonly CompareInfo Compare = CultureInfo.InvariantCulture.CompareInfo;
        private static readonly Regex Whitespace = new Regex(@"\s+", RegexOptions.CultureInvariant);

        /// <summary>
        /// The text to look for: whitespace collapsed and trimmed, in Unicode normalisation form C. Null when blank. False
        /// when it is longer than <see cref="MaximumSearch"/> or is not valid text.
        /// </summary>
        internal static bool TryNormaliseSearch(string value, out string search)
        {
            search = null;
            if (string.IsNullOrWhiteSpace(value)) return true;

            string normalised;
            try
            {
                normalised = Whitespace.Replace(value, " ").Trim().Normalize(NormalizationForm.FormC);
            }
            catch (ArgumentException)
            {
                // A lone surrogate: not text anyone typed.
                return false;
            }

            if (normalised.Length > MaximumSearch) return false;
            search = normalised;
            return true;
        }

        /// <summary>
        /// The page's threads in the store's order. In a search, each with the first of its matches that holds the text as a
        /// reader sees it; a thread with none is left out.
        /// </summary>
        internal static List<ConversationThreadModel> Threads(ConversationThreadListResult result, string search,
            IReadOnlyDictionary<int, string> names, string app = null)
        {
            // GroupBy keeps each thread's matches in the store's order: newest first, ending at its first certain one.
            var matches = result.Matches
                .GroupBy(m => m.SessionId)
                .ToDictionary(g => g.Key, g => g.ToList());
            var threads = new List<ConversationThreadModel>();
            foreach (var row in result.Threads)
            {
                ConversationMatchModel match = null;
                if (search != null)
                {
                    matches.TryGetValue(row.SessionId, out var candidates);
                    match = FirstMatch(candidates, search);
                    if (match == null) continue;
                }
                else if (app != null && matches.TryGetValue(row.SessionId, out var appCandidates) && appCandidates.Count > 0)
                {
                    var candidate = appCandidates[0];
                    var body = candidate.BodyText != null && candidate.BodyFormat.HasValue
                        ? ConversationContentRendering.ToPlainText(candidate.BodyFormat.Value, candidate.BodyText)
                        : null;
                    var summaryOnly = string.IsNullOrWhiteSpace(body) && candidate.SummaryText != null;
                    match = Snippet(Match(candidate, summaryOnly ? FoundInSummary : FoundInMessage),
                        summaryOnly ? candidate.SummaryText : body ?? string.Empty, -1, 0);
                }
                threads.Add(Thread(row, match, names, app));
            }
            return threads;
        }

        /// <summary>One message of an open thread, as plain text.</summary>
        internal static ConversationThreadMessageModel Message(ConversationThreadMessageRow row) => new ConversationThreadMessageModel
        {
            InteractionId = row.InteractionId,
            App = row.AppClass,
            CreatedUtc = DateTime.SpecifyKind(row.CreatedUtc, DateTimeKind.Utc),
            Kind = ConversationWireNames.Kind(row.Kind),
            Turn = row.Turn,
            OriginalFormat = row.BodyText == null ? null : ConversationWireNames.Format(row.BodyFormat),
            CharCount = row.BodyText == null ? null : row.BodyCharCount,
            Text = row.BodyText == null || !row.BodyFormat.HasValue
                ? null
                : ConversationContentRendering.ToPlainText(row.BodyFormat.Value, row.BodyText),
            Summary = row.SummaryOutcome.HasValue
                ? new ConversationSummaryModel { Outcome = ConversationWireNames.Outcome(row.SummaryOutcome.Value), Text = row.SummaryText }
                : null,
        };

        private static ConversationThreadModel Thread(ConversationThreadRow row, ConversationMatchModel match,
            IReadOnlyDictionary<int, string> names, string app)
        {
            string upn = null;
            if (names != null && row.UserId.HasValue && names.TryGetValue(row.UserId.Value, out var name)) upn = name;
            return new ConversationThreadModel
            {
                ConversationId = row.SessionId,
                PersonKey = row.UserId.HasValue ? ConversationPseudonyms.For(row.UserId.Value) : null,
                UserPrincipalName = upn,
                App = row.AppClass,
                Apps = row.AppClasses,
                MatchedApp = app == null ? null : match?.App,
                StartedUtc = row.ThreadStartedUtc,
                FirstKeptUtc = row.FirstKeptUtc,
                LastKeptUtc = row.LastKeptUtc,
                MessageCount = row.MessageCount,
                PromptCount = row.PromptCount,
                EarlierNotKept = row.EarlierNotKept,
                Opening = Opening(row),
                Match = match,
            };
        }

        internal static ConversationOpeningModel Opening(ConversationThreadRow row)
        {
            var opening = new ConversationOpeningModel
            {
                InteractionId = row.PreviewInteractionId,
                Kind = row.PreviewKind.HasValue ? ConversationWireNames.Kind(row.PreviewKind.Value) : null,
            };
            var text = row.PreviewText != null && row.PreviewFormat.HasValue
                ? ConversationContentRendering.ToPlainText(row.PreviewFormat.Value, row.PreviewText)
                : null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                opening.Text = Line(text, OpeningLength, out var clipped);
                opening.Clipped = clipped
                    || (row.PreviewFormat == ConversationContentFormat.Text && row.PreviewText.Length >= StoredPreviewLength);
            }
            else if (!string.IsNullOrWhiteSpace(row.PreviewSummary))
            {
                opening.Summary = Line(row.PreviewSummary, OpeningLength, out var clipped);
                opening.Clipped = clipped;
            }
            return opening;
        }

        /// <summary>Text as one line, whitespace collapsed, cut at a word boundary to at most <paramref name="length"/> characters.</summary>
        internal static string Line(string text, int length, out bool clipped)
        {
            clipped = false;
            if (text == null) return null;

            // Only a window comfortably longer than the line is collapsed: the rest of a long message would never be shown.
            var window = length * 8;
            var longer = text.Length > window;
            if (longer && char.IsHighSurrogate(text[window - 1])) window--;
            var line = Whitespace.Replace(longer ? text.Substring(0, window) : text, " ").Trim();
            if (line.Length <= length)
            {
                clipped = longer;
                return line;
            }

            clipped = true;
            var cut = length;
            if (char.IsHighSurrogate(line[cut - 1])) cut--;
            if (line[cut] != ' ')
            {
                var space = line.LastIndexOf(' ', cut - 1);
                if (space >= length / 2) cut = space;
            }
            return line.Substring(0, cut).TrimEnd();
        }

        /// <summary>
        /// Where <paramref name="search"/> is in <paramref name="text"/>, ignoring case, accents, kana type and width, and how
        /// long the match is there: with accents ignored it need not be as long as the search. -1 when it is not there.
        /// </summary>
        internal static int Find(string text, string search, out int length)
        {
            length = 0;
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(search)) return -1;
            var index = Compare.IndexOf(text, search, Comparison);
            if (index < 0) return -1;
            length = MatchLength(text, index, search);
            return index;
        }

        private static int MatchLength(string text, int index, string search)
        {
            var longest = Math.Min(text.Length - index, search.Length * 4 + 16);
            for (var length = 1; length <= longest; length++)
            {
                if (Compare.Compare(text, index, length, search, 0, search.Length, Comparison) != 0) continue;

                // Combining marks that follow belong to the match's last letter.
                while (index + length < text.Length
                       && CharUnicodeInfo.GetUnicodeCategory(text[index + length]) == UnicodeCategory.NonSpacingMark)
                {
                    length++;
                }
                return length;
            }
            return Math.Min(search.Length, text.Length - index);
        }

        private static ConversationMatchModel FirstMatch(List<ConversationThreadMatchRow> candidates, string search)
        {
            if (candidates == null) return null;
            foreach (var candidate in candidates)
            {
                var match = Verify(candidate, search);
                if (match != null) return match;
            }
            return null;
        }

        private static ConversationMatchModel Verify(ConversationThreadMatchRow row, string search)
        {
            string body = null;
            if (row.InBody && row.BodyText != null && row.BodyFormat.HasValue)
            {
                body = ConversationContentRendering.ToPlainText(row.BodyFormat.Value, row.BodyText);
                var index = Find(body, search, out var length);
                if (index >= 0) return Snippet(Match(row, FoundInMessage), body, index, length);
            }

            if (row.InSummary && row.SummaryText != null)
            {
                var index = Find(row.SummaryText, search, out var length);
                return Snippet(Match(row, FoundInSummary), row.SummaryText, index, length);
            }

            // The database matched plain text, which a reader sees as it is stored.
            if (row.Certain && !string.IsNullOrWhiteSpace(body)) return Snippet(Match(row, FoundInMessage), body, -1, 0);
            return null;
        }

        private static ConversationMatchModel Match(ConversationThreadMatchRow row, string foundIn) => new ConversationMatchModel
        {
            InteractionId = row.InteractionId,
            App = row.AppClass,
            CreatedUtc = DateTime.SpecifyKind(row.CreatedUtc, DateTimeKind.Utc),
            Kind = ConversationWireNames.Kind(row.Kind),
            Turn = row.Turn,
            FoundIn = foundIn,
        };

        /// <summary>
        /// The words around the match at <paramref name="index"/>, whitespace collapsed. A word cut in two at either end is
        /// dropped. With no index, the start of the text, with nothing marked.
        /// </summary>
        internal static ConversationMatchModel Snippet(ConversationMatchModel match, string text, int index, int length)
        {
            if (index < 0)
            {
                match.Before = string.Empty;
                match.Text = string.Empty;
                match.After = Line(text, SnippetContext * 2, out var clipped);
                match.ClippedStart = false;
                match.ClippedEnd = clipped;
                return match;
            }

            var start = Math.Max(0, index - SnippetContext);
            if (start > 0 && char.IsLowSurrogate(text[start])) start--;
            var end = Math.Min(text.Length, index + length + SnippetContext);
            if (end < text.Length && char.IsLowSurrogate(text[end])) end++;

            var before = text.Substring(start, index - start);
            var after = text.Substring(index + length, end - index - length);
            if (start > 0 && !char.IsWhiteSpace(text[start - 1]))
            {
                var space = IndexOfWhiteSpace(before);
                if (space >= 0) before = before.Substring(space + 1);
            }
            if (end < text.Length && !char.IsWhiteSpace(text[end]))
            {
                var space = LastIndexOfWhiteSpace(after);
                if (space >= 0) after = after.Substring(0, space);
            }

            match.Before = Whitespace.Replace(before, " ").TrimStart();
            match.Text = Whitespace.Replace(text.Substring(index, length), " ");
            match.After = Whitespace.Replace(after, " ").TrimEnd();
            match.ClippedStart = start > 0;
            match.ClippedEnd = end < text.Length;
            return match;
        }

        private static int IndexOfWhiteSpace(string text)
        {
            for (var i = 0; i < text.Length; i++) if (char.IsWhiteSpace(text[i])) return i;
            return -1;
        }

        private static int LastIndexOfWhiteSpace(string text)
        {
            for (var i = text.Length - 1; i >= 0; i--) if (char.IsWhiteSpace(text[i])) return i;
            return -1;
        }
    }
}

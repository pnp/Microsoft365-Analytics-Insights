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
    /// <c>list_threads</c> supplies stored-text matches and, on upgraded databases, bounded batches of HTML and JSON
    /// originals even when the stored encoding does not match. Every candidate, including those SQL calls certain, is
    /// checked against the text a reader sees (<see cref="ConversationContentRendering.ToPlainText"/>).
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

        private const int MaxRejectedLinguisticMatches = 16;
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
            // GroupBy keeps each thread's raw candidates from this page in the store's order: newest first.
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
                    var summaryOnly = string.IsNullOrWhiteSpace(body) && !string.IsNullOrWhiteSpace(candidate.SummaryText);
                    match = Snippet(Match(candidate, summaryOnly ? FoundInSummary : FoundInMessage),
                        summaryOnly ? candidate.SummaryText : body ?? string.Empty, -1, 0);
                    if (candidate.PreviewOmitted && !summaryOnly) match.ClippedEnd = true;
                }
                threads.Add(Thread(row, match, names, app, searching: search != null));
            }
            return threads;
        }

        /// <summary>One message of an open thread, as plain text.</summary>
        internal static ConversationThreadMessageModel Message(ConversationThreadMessageRow row) => new ConversationThreadMessageModel
        {
            InteractionId = ConversationInteractionId.ToWire(row.InteractionId),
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
            IReadOnlyDictionary<int, string> names, string app, bool searching)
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
                Opening = Opening(row, searching),
                Match = match,
            };
        }

        internal static ConversationOpeningModel Opening(ConversationThreadRow row, bool searching = false)
        {
            var opening = new ConversationOpeningModel
            {
                InteractionId = row.PreviewInteractionId.HasValue ? ConversationInteractionId.ToWire(row.PreviewInteractionId.Value) : null,
                Kind = row.PreviewKind.HasValue ? ConversationWireNames.Kind(row.PreviewKind.Value) : null,
            };
            string text = null;
            if (row.PreviewText != null && row.PreviewFormat.HasValue)
            {
                text = searching
                    ? ConversationContentRendering.ToPlainTextForSearch(row.PreviewFormat.Value, row.PreviewText)
                    : ConversationContentRendering.ToPlainText(row.PreviewFormat.Value, row.PreviewText);
            }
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
            else
            {
                opening.Clipped = row.PreviewOmitted;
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
            // A term made entirely of weightless characters must be located literally, not at every possible index.
            if (Compare.Compare(search, string.Empty, Comparison) == 0)
                return FindLiteral(text, search, 0, out length);

            var searchHasWeightlessText = ContainsIgnoredNonMark(search, 0, search.Length);
            string foldedSearch = null;
            var from = 0;
            // A large candidate may contain many repeated false matches. Bound the work to place them linguistically.
            for (var rejected = 0; rejected < MaxRejectedLinguisticMatches && from < text.Length; rejected++)
            {
                var index = Compare.IndexOf(text, search, from, Comparison);
                if (index < 0 || index >= text.Length)
                    return searchHasWeightlessText ? FindLiteral(text, search, 0, out length) : -1;
                var matchLength = text.Length - index >= search.Length &&
                    string.Compare(text, index, search, 0, search.Length, StringComparison.OrdinalIgnoreCase) == 0
                    ? search.Length : MatchLength(text, index, search);
                if (matchLength > 0 && (!searchHasWeightlessText && !ContainsIgnoredNonMark(text, index, matchLength) ||
                    string.Equals(foldedSearch ?? (foldedSearch = WithoutMarks(search)),
                        WithoutMarks(text.Substring(index, matchLength)), StringComparison.OrdinalIgnoreCase)))
                {
                    // Combining marks that follow belong to the match's last letter; keep the highlighted span bounded.
                    var end = Math.Min(text.Length, index + MaximumSearch * 4 + 16);
                    while (index + matchLength < end && IsMark(text, index + matchLength))
                        matchLength += char.IsSurrogatePair(text, index + matchLength) ? 2 : 1;
                    length = matchLength;
                    return index;
                }

                from = index + (char.IsSurrogatePair(text, index) ? 2 : 1);
            }
            return FindLiteral(text, search, searchHasWeightlessText ? 0 : from, out length);
        }

        private static int FindLiteral(string text, string search, int from, out int length)
        {
            var index = text.IndexOf(search, from, StringComparison.OrdinalIgnoreCase);
            length = index >= 0 ? search.Length : 0;
            return index;
        }

        private static int MatchLength(string text, int index, string search)
        {
            var longest = Math.Min(text.Length - index, search.Length * 4 + 16);
            for (var length = 1; length <= longest; length++)
            {
                if (index + length < text.Length && char.IsSurrogatePair(text, index + length - 1)) continue;
                if (Compare.Compare(text, index, length, search, 0, search.Length, Comparison) == 0) return length;
            }
            return 0;
        }

        private static bool ContainsIgnoredNonMark(string text, int start, int length)
        {
            for (var i = start; i < start + length;)
            {
                var units = char.IsSurrogatePair(text, i) ? 2 : 1;
                if ((text[i] < ' ' || text[i] > '~') && !IsMark(text, i) &&
                    Compare.Compare(text, i, units, string.Empty, 0, 0, Comparison) == 0)
                    return true;
                i += units;
            }
            return false;
        }

        private static string WithoutMarks(string value)
        {
            string decomposed;
            try { decomposed = value.Normalize(NormalizationForm.FormD); }
            catch (ArgumentException) { return value; }
            var result = new StringBuilder(decomposed.Length);
            for (var i = 0; i < decomposed.Length;)
            {
                var units = char.IsSurrogatePair(decomposed, i) ? 2 : 1;
                if (!IsMark(decomposed, i)) result.Append(decomposed, i, units);
                i += units;
            }
            return result.ToString();
        }

        private static bool IsMark(string text, int index)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(text, index);
            return category == UnicodeCategory.NonSpacingMark || category == UnicodeCategory.SpacingCombiningMark
                || category == UnicodeCategory.EnclosingMark;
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
            if (row.InBody && row.BodyText != null && row.BodyFormat.HasValue)
            {
                var body = ConversationContentRendering.ToPlainTextForSearch(row.BodyFormat.Value, row.BodyText);
                var index = Find(body, search, out var length);
                if (index >= 0) return Snippet(Match(row, FoundInMessage), body, index, length);
            }

            if (row.InSummary && row.SummaryText != null)
            {
                var index = Find(row.SummaryText, search, out var length);
                if (index >= 0) return Snippet(Match(row, FoundInSummary), row.SummaryText, index, length);
            }

            return null;
        }

        private static ConversationMatchModel Match(ConversationThreadMatchRow row, string foundIn) => new ConversationMatchModel
        {
            InteractionId = ConversationInteractionId.ToWire(row.InteractionId),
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

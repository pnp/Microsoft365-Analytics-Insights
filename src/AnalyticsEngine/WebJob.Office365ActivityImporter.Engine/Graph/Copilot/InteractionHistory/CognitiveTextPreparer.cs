using System;
using System.Security.Cryptography;
using System.Text;

namespace WebJob.Office365ActivityImporter.Engine.Graph.Copilot.InteractionHistory
{
    /// <summary>
    /// Text handling that decides what a prompt costs to analyse: the cut, the trivial-prompt check and the key
    /// that finds a prompt already analysed this cycle.
    /// </summary>
    internal static class CognitiveTextPreparer
    {
        /// <summary>Characters in one Azure AI Language text record, the unit every operation is billed by.</summary>
        internal const int CharactersPerTextRecord = 1000;

        /// <summary>
        /// Cuts <paramref name="text"/> to at most <paramref name="maxChars"/> UTF-16 characters, ending on a whole
        /// word, and never between the two halves of a surrogate pair (an emoji, or a rarer CJK character).
        /// </summary>
        /// <remarks>
        /// The search for a word boundary stops halfway back through the window. A long unbroken run (a pasted URL,
        /// or a language written without spaces) keeps the hard cut instead of losing most of the text.
        /// </remarks>
        internal static string Cut(string text, int maxChars)
        {
            if (string.IsNullOrEmpty(text) || maxChars <= 0 || text.Length <= maxChars)
                return text;

            // text[cut] is the first character left out. If it is the second half of a pair, the first half
            // would be the last one kept, and half a character is not valid text, so leave both out.
            var cut = maxChars;
            if (char.IsLowSurrogate(text[cut]) && char.IsHighSurrogate(text[cut - 1]))
                cut--;

            for (var i = cut; i > cut / 2; i--)
            {
                if (char.IsWhiteSpace(text[i]))
                {
                    var atWord = text.Substring(0, i).TrimEnd();
                    if (atWord.Length > 0)
                        return atWord;
                    break;
                }
            }

            return text.Substring(0, cut);
        }

        /// <summary>
        /// Counts words, stopping once <paramref name="stopAt"/> is reached. A word is a whitespace-separated run
        /// holding at least one letter or digit, so punctuation and emoji alone ("?", a thumbs-up) are not words.
        /// </summary>
        /// <remarks>
        /// Chinese, Japanese, Thai, Lao, Khmer and Myanmar are written without spaces between words, so there each
        /// letter or digit counts as a word. That over-counts rather than under-counts: a short prompt in those scripts
        /// is analysed rather than skipped, which costs a record but never loses a real question.
        /// </remarks>
        internal static int CountWords(string text, int stopAt)
        {
            if (string.IsNullOrEmpty(text) || stopAt <= 0)
                return 0;

            var words = 0;
            var tokenHasWord = false;
            for (var i = 0; i < text.Length; i++)
            {
                var c = text[i];
                if (char.IsWhiteSpace(c))
                {
                    if (tokenHasWord && ++words >= stopAt)
                        return words;
                    tokenHasWord = false;
                    continue;
                }

                var isPair = char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]);
                var codePoint = isPair ? char.ConvertToUtf32(c, text[i + 1]) : c;

                if (IsWrittenWithoutSpaces(codePoint))
                {
                    // Each letter or digit is a word; the script's punctuation (a middle dot, a full stop) is not.
                    if (char.IsLetterOrDigit(text, i) && ++words >= stopAt)
                        return words;
                }
                else if (char.IsLetterOrDigit(text, i))
                {
                    tokenHasWord = true;
                }

                if (isPair)
                    i++;
            }

            return tokenHasWord ? words + 1 : words;
        }

        private static bool IsWrittenWithoutSpaces(int codePoint) =>
            (codePoint >= 0x0E00 && codePoint <= 0x0EFF)        // Thai, Lao
            || (codePoint >= 0x1000 && codePoint <= 0x109F)     // Myanmar
            || (codePoint >= 0x1780 && codePoint <= 0x17FF)     // Khmer
            || (codePoint >= 0x3040 && codePoint <= 0x30FF)     // Hiragana, Katakana
            || (codePoint >= 0x31F0 && codePoint <= 0x31FF)     // Katakana phonetic extensions
            || (codePoint >= 0x3400 && codePoint <= 0x4DBF)     // CJK extension A
            || (codePoint >= 0x4E00 && codePoint <= 0x9FFF)     // CJK unified ideographs
            || (codePoint >= 0xF900 && codePoint <= 0xFAFF)     // CJK compatibility ideographs
            || (codePoint >= 0xFF66 && codePoint <= 0xFF9D)     // Half-width katakana
            || (codePoint >= 0x20000 && codePoint <= 0x3FFFF);  // CJK extensions B onwards

        /// <summary>
        /// <paramref name="text"/> with every run of whitespace reduced to one character - a line break if the run
        /// holds one, otherwise a space - and both ends trimmed. Applied before the cut, so a prompt's spacing changes
        /// neither where it is cut nor what is sent.
        /// </summary>
        internal static string CollapseWhitespace(string text)
        {
            if (string.IsNullOrEmpty(text))
                return text;

            var collapsed = new StringBuilder(text.Length);
            var inRun = false;
            var runHasLineBreak = false;
            foreach (var c in text)
            {
                if (char.IsWhiteSpace(c))
                {
                    inRun = true;
                    runHasLineBreak |= IsLineBreak(c);
                    continue;
                }

                if (inRun && collapsed.Length > 0)
                    collapsed.Append(runHasLineBreak ? '\n' : ' ');
                inRun = false;
                runHasLineBreak = false;
                collapsed.Append(c);
            }

            return collapsed.ToString();
        }

        /// <summary>
        /// The text sent for analysis: exactly <c>Cut(CollapseWhitespace(text), maxChars)</c>, without collapsing more of
        /// a long prompt than the cut can keep.
        /// </summary>
        /// <remarks>
        /// <see cref="Cut"/> reads no character past index <paramref name="maxChars"/>, and only asks whether the text is
        /// longer than that. Any prefix of the collapsed text holding at least <paramref name="maxChars"/> + 1 characters
        /// is therefore cut exactly as the whole of it would be, so the collapse stops there.
        /// </remarks>
        internal static string PrepareForSending(string text, int maxChars)
        {
            // A text no longer than the cap is never cut, so there is nothing to save; this also keeps maxChars + 1 from overflowing.
            if (string.IsNullOrEmpty(text) || maxChars <= 0 || maxChars >= text.Length)
                return Cut(CollapseWhitespace(text), maxChars);

            return Cut(CollapseWhitespace(text, maxChars + 1), maxChars);
        }

        /// <summary>
        /// The start of <see cref="CollapseWhitespace(string)"/>, stopping once it holds <paramref name="stopAfter"/>
        /// characters (one more when the last step wrote a separator and a character). The same loop, kept separate so
        /// the unbounded form stays an independent check on this one.
        /// </summary>
        private static string CollapseWhitespace(string text, int stopAfter)
        {
            var collapsed = new StringBuilder(Math.Min(text.Length, stopAfter + 1));
            var inRun = false;
            var runHasLineBreak = false;
            foreach (var c in text)
            {
                if (char.IsWhiteSpace(c))
                {
                    inRun = true;
                    runHasLineBreak |= IsLineBreak(c);
                    continue;
                }

                if (inRun && collapsed.Length > 0)
                    collapsed.Append(runHasLineBreak ? '\n' : ' ');
                inRun = false;
                runHasLineBreak = false;
                collapsed.Append(c);
                if (collapsed.Length >= stopAfter)
                    break;
            }

            return collapsed.ToString();
        }

        private static bool IsLineBreak(char c) =>
            c == '\n' || c == '\r' || c == '\u0085' || c == '\u2028' || c == '\u2029';

        /// <summary>
        /// The form two prompts are compared in: trimmed, whitespace runs collapsed to one space, Unicode NFC (so
        /// a composed and a decomposed e-acute match) and case-folded.
        /// </summary>
        internal static string NormaliseForDedupe(string text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;

            var collapsed = new StringBuilder(text.Length);
            var pendingSpace = false;
            foreach (var c in text)
            {
                if (char.IsWhiteSpace(c))
                {
                    pendingSpace = collapsed.Length > 0;
                    continue;
                }

                if (pendingSpace)
                {
                    collapsed.Append(' ');
                    pendingSpace = false;
                }
                collapsed.Append(c);
            }

            var normalised = collapsed.ToString();
            try
            {
                normalised = normalised.Normalize(NormalizationForm.FormC);
            }
            catch (ArgumentException)
            {
                // Malformed text (a lone surrogate) cannot be normalised; it is still compared, just as it is.
            }

            return normalised.ToUpperInvariant();
        }

        /// <summary>
        /// Key that identifies a prompt's text without holding it: a SHA-256 of its normalised form. Results are
        /// cached under this key, so no cache entry ever contains prompt text.
        /// </summary>
        internal static string TextKey(string text)
        {
            using (var sha = SHA256.Create())
            {
                return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(NormaliseForDedupe(text))));
            }
        }

        /// <summary>
        /// Text records one operation is billed for this document: one per started 1,000 characters. An estimate: it
        /// counts UTF-16 units, while the service counts text elements (an emoji or a combining sequence is one).
        /// </summary>
        internal static int BilledRecords(int characters) =>
            characters <= 0 ? 0 : (characters + CharactersPerTextRecord - 1) / CharactersPerTextRecord;
    }
}

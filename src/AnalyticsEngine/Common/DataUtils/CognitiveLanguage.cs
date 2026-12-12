using System;

namespace DataUtils
{
    /// <summary>
    /// Turns what Azure AI Language detection returned into the language to send with sentiment analysis and key
    /// phrase extraction (<c>TextDocumentInput.Language</c>).
    /// </summary>
    /// <remarks>
    /// Without a language, those two operations assume English, so Spanish or Greek text is analysed with the English
    /// model and still billed in full. Detection's codes are not always what the other operations accept, though:
    /// Chinese comes back as <c>zh_chs</c> / <c>zh_cht</c>, which sentiment and key phrases only know as
    /// <c>zh-hans</c> / <c>zh-hant</c>.
    /// </remarks>
    public static class CognitiveLanguage
    {
        /// <summary>
        /// The language to analyse a document in, from detection's ISO 639-1 name; null when detection gave no usable
        /// answer (an empty value, <c>(Unknown)</c> or another no-language marker), so the caller uses its default.
        /// </summary>
        public static string ForAnalysis(string detectedIso6391Name)
        {
            if (string.IsNullOrWhiteSpace(detectedIso6391Name))
            {
                return null;
            }

            var code = detectedIso6391Name.Trim();

            // "(Unknown)" is what detection returns when it cannot tell; "unknown", "und" and "zxx" are the other
            // spellings of "no language".
            if (code.StartsWith("(", StringComparison.Ordinal)
                || code.Equals("unknown", StringComparison.OrdinalIgnoreCase)
                || code.Equals("und", StringComparison.OrdinalIgnoreCase)
                || code.Equals("zxx", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (code.Equals("zh_chs", StringComparison.OrdinalIgnoreCase))
            {
                return "zh-hans";
            }

            if (code.Equals("zh_cht", StringComparison.OrdinalIgnoreCase))
            {
                return "zh-hant";
            }

            return code;
        }
    }
}

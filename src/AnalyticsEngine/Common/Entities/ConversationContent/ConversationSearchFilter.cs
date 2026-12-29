using System;

namespace Common.Entities.ConversationContent
{
    /// <summary>
    /// A negative filter, never proof of a match. In v1 both the rendered text and the probe must be ASCII:
    /// Unicode collation can expand, combine or ignore characters. Unsupported originals keep the old search path.
    /// The bits are sensitive too: keep them only on the protected body row, never in telemetry or a cache.
    /// </summary>
    public static class ConversationSearchFilter
    {
        public const int Bytes = 256;

        /// <summary>Compute before compression, using the portal's search renderer. If that renderer changes,
        /// retire this version in list_threads before relying on the new rendering.</summary>
        public static byte[] Create(ConversationContentFormat format, string original)
        {
            if (original == null || original.Length > 32768) return null;
            string text;
            try
            {
                text = ConversationContentRendering.ToPlainTextForSearch(format, original);
            }
            catch (Exception)
            {
                // A malformed or unrenderable original must not break capture. Exceptions can contain its text.
                return null;
            }
            if (text == null) return null;

            // Project onto letters only: punctuation and spacing can only introduce false positives.
            // list_threads probes the same radix-31 trigrams. Collisions always go to the real matcher.
            var bits = new byte[Bytes];
            int first = 0, second = 0;
            foreach (var c in text)
            {
                if (c > 127) return null;
                var letter = (c | 32) - 'a' + 1;
                if (letter < 1 || letter > 26) continue;
                if (first != 0)
                {
                    var bit = ((first * 31 + second) * 31 + letter) % (Bytes * 8);
                    bits[bit / 8] |= (byte)(1 << (bit % 8));
                }
                first = second;
                second = letter;
            }
            return bits;
        }
    }
}

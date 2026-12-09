using System;
using System.Collections.Generic;
using System.Threading;

namespace Common.Entities.LicenceActivity
{
    /// <summary>
    /// Complementary withholding over the whole overview, not just a table. People whom the published
    /// rows distinguish belong to different cells. Only publish a new slice if it leaves every cell
    /// (inside and outside the slice) empty or at least the minimum. Then no combination of published
    /// totals and buckets can separate a smaller set. Larger rows are offered first.
    /// </summary>
    internal sealed class LicenceActivityComplements
    {
        private readonly int _minimum;
        private readonly int[] _cells;
        private readonly int[] _sizes;
        private readonly int[] _inside;
        private readonly int[] _buckets;
        private readonly List<int> _touched = new List<int>();
        private int _nextCell = 1;
        private const int BandCount = 5;

        internal LicenceActivityComplements(int directorySize, int population, int minimum)
        {
            _minimum = minimum;
            _cells = new int[directorySize];
            // Each live cell has at least 'minimum' people, so its scratch space is bounded too.
            var capacity = Math.Max(1, population / minimum);
            _sizes = new int[capacity];
            _sizes[0] = population;
            _inside = new int[capacity];
            _buckets = new int[capacity * BandCount];
        }

        // 'members' contains distinct, scoped directory indexes. With bands, test every band including
        // Unknown together: dropping just one number still leaves it as the total less the other bands.
        internal bool TryInclude(IReadOnlyList<int> members, CancellationToken token, sbyte[] bands = null)
        {
            if (members.Count == 0) return true;
            if (members.Count < _minimum) return false;

            for (var i = 0; i < members.Count; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                var user = members[i];
                var cell = _cells[user];
                if (_inside[cell]++ == 0) _touched.Add(cell);
                _buckets[Offset(cell, bands, user)]++;
            }

            var width = bands == null ? 1 : BandCount;
            foreach (var cell in _touched)
            {
                if (Small(_sizes[cell] - _inside[cell]))
                {
                    ClearScratch(width);
                    return false;
                }
                for (var bucket = 0; bucket < width; bucket++)
                {
                    if (!Small(_buckets[cell * BandCount + bucket])) continue;
                    ClearScratch(width);
                    return false;
                }
            }

            // Keep the old id for the outside (or one non-empty band if nobody is outside).
            // Once validated, the scratch counts can hold each bucket's destination id.
            foreach (var cell in _touched)
            {
                _sizes[cell] -= _inside[cell];
                for (var bucket = 0; bucket < width; bucket++)
                {
                    var offset = cell * BandCount + bucket;
                    var size = _buckets[offset];
                    if (size == 0) continue;
                    var next = _sizes[cell] == 0 ? cell : _nextCell++;
                    _sizes[next] = size;
                    _buckets[offset] = next;
                }
            }
            for (var i = 0; i < members.Count; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                var user = members[i];
                _cells[user] = _buckets[Offset(_cells[user], bands, user)];
            }
            ClearScratch(width);
            return true;
        }

        private void ClearScratch(int width)
        {
            foreach (var cell in _touched)
            {
                _inside[cell] = 0;
                Array.Clear(_buckets, cell * BandCount, width);
            }
            _touched.Clear();
        }

        private bool Small(int count) => count > 0 && count < _minimum;
        private static int Offset(int cell, sbyte[] bands, int user) =>
            cell * BandCount + (bands == null ? 0 : bands[user] + 1);
    }
}

using Common.Entities.State;
using Microsoft.Extensions.Logging;
using System;
using System.Globalization;
using System.Threading.Tasks;

namespace WebJob.Office365ActivityImporter.Engine.Graph.Email
{
    /// <summary>
    /// Where the next sent-email run starts when the last one ran out of time (<see cref="SentEmailTimeLimit"/>), so mailboxes
    /// late in the list are read too instead of every cycle starting again at the first user.
    /// </summary>
    /// <remarks>
    /// The position is a user ID: the next run reads the users above it, in ID order, then the rest. It is compared rather than
    /// looked up, so users added, removed or skipped in between don't disturb the order. State is one row
    /// (<see cref="StateKey"/>) in the <see cref="StatePartitions.SentEmails"/> partition, present only while a pass is part-way
    /// through, so a tenant whose mailboxes are all read every cycle costs one read and no writes. Fail-open: when the store
    /// can't be read or written, the position this process last knew is used, or the first user when it knows none.
    /// </remarks>
    public sealed class SentEmailImportPosition
    {
        internal const string StateKey = "SentEmailImportPosition";

        private readonly IKeyValueStore _store;
        private readonly ILogger _logger;
        private readonly LastKnown _lastKnown;
        private int? _stored;

        /// <param name="lastKnown">Process-lifetime memory of the position. Null keeps it for this instance only.</param>
        public SentEmailImportPosition(IKeyValueStore store, ILogger logger, LastKnown lastKnown = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _lastKnown = lastKnown ?? new LastKnown();
        }

        /// <summary>The ID of the user the last run got to, or 0 to start at the first user.</summary>
        public async Task<int> LoadAsync()
        {
            try
            {
                int.TryParse(await _store.GetStringAsync(StateKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out var stored);
                _stored = stored;
                if (!_lastKnown.Unsaved)
                {
                    _lastKnown.AfterUserId = stored;
                }
            }
            catch (Exception ex)
            {
                _stored = null;
                _logger.LogWarning("SentEmailPositionUnavailable: stage=load; failure={Failure}. This run starts from the position this process last knew, or from the first user.",
                    FailureClassification.Describe(ex));
            }

            return _lastKnown.AfterUserId;
        }

        /// <param name="afterUserId">The ID of the user this run got to, or 0 when it reached every mailbox.</param>
        public async Task SaveAsync(int afterUserId)
        {
            _lastKnown.AfterUserId = afterUserId;
            _lastKnown.Unsaved = false;
            if (_stored == afterUserId)
            {
                return;
            }

            try
            {
                await _store.SetStringAsync(StateKey, afterUserId == 0 ? null : afterUserId.ToString(CultureInfo.InvariantCulture));
                _stored = afterUserId;
            }
            catch (Exception ex)
            {
                _lastKnown.Unsaved = true;
                _logger.LogWarning("SentEmailPositionUnavailable: stage=save; failure={Failure}. The next run carries on from here only if this process is still running.",
                    FailureClassification.Describe(ex));
            }
        }

        public sealed class LastKnown
        {
            internal int AfterUserId { get; set; }

            /// <summary>The store missed the last write, so what it holds is older than <see cref="AfterUserId"/>.</summary>
            internal bool Unsaved { get; set; }
        }
    }
}

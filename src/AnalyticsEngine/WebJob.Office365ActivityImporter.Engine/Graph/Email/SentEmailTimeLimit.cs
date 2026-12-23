using DataUtils;
using DataUtils.Http;
using System;

namespace WebJob.Office365ActivityImporter.Engine.Graph.Email
{
    /// <summary>
    /// How long one run of the sent-email import may go on starting mailboxes (#847). The import costs at least one Graph call
    /// per mailbox per cycle, so on a very large tenant a complete pass takes hours, and the next cycle - the near-real-time
    /// audit import above all - waits for it.
    /// </summary>
    /// <remarks>
    /// The clock starts with the first mailbox rather than with the section, so however slow the user load is, every run reads
    /// some mailboxes. Reaching the limit is not a failure: mailboxes being read are finished and saved, and the next cycle
    /// carries on with the rest.
    /// </remarks>
    public sealed class SentEmailTimeLimit
    {
        /// <summary>
        /// How long past the limit a mailbox that is already being read has to finish before its Graph call is cancelled. A read
        /// is at most a few pages, so this is only reached when Graph has stopped answering.
        /// </summary>
        internal static readonly TimeSpan InFlightGrace = TimeSpan.FromMinutes(5);

        private readonly IClock _clock;
        private DateTimeOffset _stopAtUtc = DateTimeOffset.MaxValue;
        private volatile bool _stopped;

        /// <param name="minutes">0 or less means no limit.</param>
        public SentEmailTimeLimit(int minutes, IClock clock = null)
        {
            Minutes = Math.Max(0, minutes);
            _clock = clock ?? SystemClock.Instance;
        }

        public int Minutes { get; }

        public bool Enabled => Minutes > 0;

        /// <summary>
        /// The same limit for the Graph client: a throttling wait that would end after the limit isn't started. Null when
        /// there is no limit or it has not started.
        /// </summary>
        public HttpCallTimeLimit HttpCalls { get; private set; }

        /// <summary>True when the run stopped before its time was up, because Graph asked for a wait that would outlast it.</summary>
        public bool StoppedByThrottling { get; private set; }

        /// <summary>True when no further mailbox may be started.</summary>
        public bool Reached => Enabled && (_stopped || UtcNow >= _stopAtUtc);

        private DateTimeOffset UtcNow => new DateTimeOffset(DateTime.SpecifyKind(_clock.UtcNow, DateTimeKind.Utc));

        public void Start()
        {
            if (!Enabled) return;

            _stopAtUtc = UtcNow.AddMinutes(Minutes);
            HttpCalls = new HttpCallTimeLimit(_stopAtUtc, _stopAtUtc + InFlightGrace);
        }

        /// <summary>
        /// Graph asked for a wait that would outlast the limit. Every other mailbox would be told the same, so stop now.
        /// </summary>
        public void StopForThrottling()
        {
            if (UtcNow < _stopAtUtc) StoppedByThrottling = true;
            _stopped = true;
        }
    }
}

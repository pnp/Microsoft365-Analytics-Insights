using Common.Entities;
using System;
using System.Threading.Tasks;

namespace WebJob.Office365ActivityImporter.Engine.Graph.Sections
{
    /// <summary>
    /// An <see cref="IGraphImportSection"/> whose body is a delegate. The section bodies are lifted verbatim
    /// out of <c>GraphImporter.GetAndSaveAllGraphData</c>, so keeping them as lambdas in
    /// <see cref="ProductionGraphImportSectionFactory"/> makes this a pure move rather than six new classes
    /// that would each need their own review against the original.
    ///
    /// Construct via <see cref="Gated"/> / <see cref="Ungated"/> rather than the constructor, so the caller
    /// cannot accidentally build a gated section with no cadence key (or an ungated one with a key that would
    /// then never be read).
    /// </summary>
    public sealed class DelegateGraphImportSection : IGraphImportSection, IFailureBackoffSection, IRetryableFailureSection, IEndOfCycleSection
    {
        private readonly Func<ImportTaskSettings, bool> _isEnabled;
        private readonly Func<Task<bool>> _run;
        private readonly Func<Exception, string> _retryReason;

        private DelegateGraphImportSection(string name, string disabledMessage, string cadenceKey, int intervalHours,
            Func<ImportTaskSettings, bool> isEnabled, Func<Task<bool>> run, bool isDeferred = false, bool backsOffAfterFailure = false,
            Func<Exception, string> retryReason = null, bool runsAtEndOfCycle = false)
        {
            if (isDeferred && runsAtEndOfCycle) throw new InvalidOperationException("A section runs in one pass: deferred or end of cycle, not both.");
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("A section needs a name.", nameof(name));
            if (string.IsNullOrWhiteSpace(disabledMessage)) throw new ArgumentException("A section needs a disabled message.", nameof(disabledMessage));

            Name = name;
            DisabledMessage = disabledMessage;
            CadenceKey = cadenceKey;
            IntervalHours = intervalHours;
            IsDeferred = isDeferred;
            BacksOffAfterFailure = backsOffAfterFailure;
            RunsAtEndOfCycle = runsAtEndOfCycle;
            _retryReason = retryReason;
            _isEnabled = isEnabled ?? throw new ArgumentNullException(nameof(isEnabled));
            _run = run ?? throw new ArgumentNullException(nameof(run));
        }

        /// <summary>
        /// A section gated to at most once per <paramref name="intervalHours"/> via
        /// <see cref="IImportLastRunStore"/>.
        /// </summary>
        public static DelegateGraphImportSection Gated(string name, string disabledMessage, string cadenceKey,
            int intervalHours, Func<ImportTaskSettings, bool> isEnabled, Func<Task<bool>> run)
        {
            if (string.IsNullOrWhiteSpace(cadenceKey)) throw new ArgumentException("A gated section needs a cadence key.", nameof(cadenceKey));
            return new DelegateGraphImportSection(name, disabledMessage, cadenceKey, intervalHours, isEnabled, run);
        }

        /// <summary>
        /// A section that runs on every cycle it is enabled for, because it either has no throttle at all or
        /// owns one of its own (the activity/usage-report phase throttles itself via
        /// <see cref="ISingleDateStore"/>).
        /// </summary>
        public static DelegateGraphImportSection Ungated(string name, string disabledMessage,
            Func<ImportTaskSettings, bool> isEnabled, Func<Task<bool>> run)
        {
            return new DelegateGraphImportSection(name, disabledMessage, null, 0, isEnabled, run);
        }

        /// <summary>
        /// This section, moved to the deferred pass that the WebJob runs in the background (see
        /// <see cref="IGraphImportSection.IsDeferred"/>). Everything else about it - name, message, gating and body -
        /// is unchanged. A method rather than another optional parameter on <see cref="Gated"/> /
        /// <see cref="Ungated"/>, because a trailing optional argument is baked in by the calling compiler and so is
        /// binary-breaking for already-compiled callers.
        /// </summary>
        public DelegateGraphImportSection Deferred()
        {
            return new DelegateGraphImportSection(Name, DisabledMessage, CadenceKey, IntervalHours, _isEnabled, _run,
                isDeferred: true, backsOffAfterFailure: BacksOffAfterFailure, retryReason: _retryReason, runsAtEndOfCycle: RunsAtEndOfCycle);
        }

        /// <summary>
        /// This section, moved to the end-of-cycle pass, which runs once every other import of the cycle is done (see
        /// <see cref="IEndOfCycleSection"/>). Everything else about it is unchanged.
        /// </summary>
        public DelegateGraphImportSection AtEndOfCycle()
        {
            return new DelegateGraphImportSection(Name, DisabledMessage, CadenceKey, IntervalHours, _isEnabled, _run,
                isDeferred: IsDeferred, backsOffAfterFailure: BacksOffAfterFailure, retryReason: _retryReason, runsAtEndOfCycle: true);
        }

        /// <summary>
        /// This gated section, backing off after a failed attempt (see <see cref="ImportFailureBackoff"/>) instead of being
        /// retried on every cycle until it works.
        /// </summary>
        public DelegateGraphImportSection WithFailureBackoff()
        {
            if (CadenceKey == null) throw new InvalidOperationException("Only a cadence-gated section can back off.");
            return new DelegateGraphImportSection(Name, DisabledMessage, CadenceKey, IntervalHours, _isEnabled, _run,
                isDeferred: IsDeferred, backsOffAfterFailure: true, retryReason: _retryReason, runsAtEndOfCycle: RunsAtEndOfCycle);
        }

        internal DelegateGraphImportSection WithRetryableFailures(Func<Exception, string> retryReason)
        {
            if (CadenceKey == null) throw new InvalidOperationException("Only a cadence-gated section can defer a throwing retry.");
            return new DelegateGraphImportSection(Name, DisabledMessage, CadenceKey, IntervalHours, _isEnabled, _run,
                isDeferred: IsDeferred, backsOffAfterFailure: BacksOffAfterFailure,
                retryReason: retryReason ?? throw new ArgumentNullException(nameof(retryReason)), runsAtEndOfCycle: RunsAtEndOfCycle);
        }

        Func<Exception, string> IRetryableFailureSection.RetryReason => _retryReason;

        public string Name { get; }
        public string DisabledMessage { get; }
        public string CadenceKey { get; }
        public int IntervalHours { get; }
        public bool IsDeferred { get; }
        public bool BacksOffAfterFailure { get; }
        public bool RunsAtEndOfCycle { get; }

        public bool IsEnabled(ImportTaskSettings settings) => _isEnabled(settings);

        public Task<bool> RunAsync() => _run();
    }

    /// <summary>
    /// A cadence-gated section that waits longer after each failed attempt, rather than being retried on every cycle. Optional,
    /// so existing <see cref="IGraphImportSection"/> implementations are unaffected.
    /// </summary>
    public interface IFailureBackoffSection
    {
        bool BacksOffAfterFailure { get; }
    }

    /// <summary>
    /// A section that runs in the end-of-cycle pass, <c>GraphImporter.GetAndSaveEndOfCycleGraphData</c>, instead of the main
    /// pass: the WebJob runs it once every other import of the cycle is done, and waits for it. Today that is only the
    /// sent-email import, which costs a Graph call per mailbox and used to hold up everything after it (#847). Optional, so
    /// existing <see cref="IGraphImportSection"/> implementations are unaffected.
    /// </summary>
    public interface IEndOfCycleSection
    {
        bool RunsAtEndOfCycle { get; }
    }

    internal interface IRetryableFailureSection
    {
        // A non-null reason turns only this exception into a failed attempt with backoff; null leaves it fatal.
        Func<Exception, string> RetryReason { get; }
    }
}

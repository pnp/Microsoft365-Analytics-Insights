namespace WebJob.Office365ActivityImporter.Engine.Graph.Copilot.InteractionHistory
{
    /// <summary>
    /// What one import cycle spent on Azure AI Language, and what it saved. Reported on the importer's finish log
    /// line only; nothing here is persisted.
    /// </summary>
    public class InteractionCognitiveCycleStats
    {
        /// <summary>Prompts not analysed because they are shorter than the minimum word count.</summary>
        public int SkippedTrivial { get; set; }

        /// <summary>Prompts that took another prompt's results because the same text was already analysed this cycle.</summary>
        public int Deduplicated { get; set; }

        /// <summary>Prompts older than the scoring window, imported with statistics only.</summary>
        public int OutsideWindow { get; set; }

        /// <summary>Prompts the service rejected because it does not support their language. Never retried.</summary>
        public int UnsupportedLanguage { get; set; }

        /// <summary>
        /// Estimated text records submitted: for every document sent, one record per started 1,000 characters, for
        /// each operation it was sent to, counted as the call is made. An estimate, not the bill: it counts UTF-16
        /// units where the service counts text elements, it counts a call that then fails (which is not usually
        /// billed), and it counts each call once, so an SDK retry after a lost response can add charges it does not show.
        /// </summary>
        public long EstimatedBilledRecords { get; set; }

        /// <summary>True once the per-cycle prompt budget stopped the import calling further users.</summary>
        public bool BudgetReached { get; set; }

        /// <summary>Due users left for this import's next run because the budget was reached, including any a chunk had
        /// carried over unloaded at the conversation-content memory cap.</summary>
        public int UsersDeferred { get; set; }

        public string Describe()
        {
            var summary = $"Azure AI Language: {SkippedTrivial} skipped as trivial, {Deduplicated} deduplicated, " +
                $"{OutsideWindow} outside the scoring window, {UnsupportedLanguage} unsupported language, " +
                $"{EstimatedBilledRecords} estimated text record(s) submitted";

            return BudgetReached
                ? summary + $"; budget reached; {UsersDeferred} due user(s) deferred"
                : summary;
        }
    }

    /// <summary>
    /// Implemented by an enricher that keeps per-cycle counters and caches. The importer starts a cycle at the top
    /// of every run, which also forgets the previous run's results.
    /// </summary>
    public interface IInteractionCognitiveCycleCounters
    {
        InteractionCognitiveCycleStats BeginCycle();
    }
}

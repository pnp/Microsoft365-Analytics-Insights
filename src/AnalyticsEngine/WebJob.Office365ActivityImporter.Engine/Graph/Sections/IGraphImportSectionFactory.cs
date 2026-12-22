using Common.Entities.Config;
using System.Collections.Generic;

namespace WebJob.Office365ActivityImporter.Engine.Graph.Sections
{
    /// <summary>
    /// Builds the ordered list of Graph import sections for one import cycle. This is the composition root
    /// for the Graph import: every <c>new</c> that <see cref="GraphImporter"/> used to do inline lives behind
    /// this interface (issue #376).
    ///
    /// The returned order is the order the sections run in within their pass, and it is significant - see
    /// <see cref="ProductionGraphImportSectionFactory.CreateSections"/>. Sections marked
    /// <see cref="IGraphImportSection.IsDeferred"/> (issue #706) or <see cref="IEndOfCycleSection.RunsAtEndOfCycle"/> (#847)
    /// run in a later pass than the rest.
    /// </summary>
    public interface IGraphImportSectionFactory
    {
        /// <param name="settings">
        /// The settings for this cycle, as passed to the <c>GraphImporter</c> pass being run
        /// (<c>GetAndSaveAllGraphData</c>, <c>GetAndSaveNonDeferredGraphData</c>, <c>GetAndSaveDeferredGraphData</c> or
        /// <c>GetAndSaveEndOfCycleGraphData</c>).
        /// </param>
        IReadOnlyList<IGraphImportSection> CreateSections(AppConfig settings);
    }
}

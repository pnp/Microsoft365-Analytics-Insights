using Common.Entities.Config;
using Common.Entities.UserScope;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace WebJob.Office365ActivityImporter.Engine.Graph.Copilot.InteractionHistory
{
    /// <summary>
    /// Supplies the member UPNs of the group(s) named by <c>CopilotInteractionHistoryGroupsFilter</c>, resolved
    /// group-first by the same <see cref="GroupMembershipResolver"/> as <c>UserGroupsFilter</c>, and read
    /// <b>fail-closed</b> like the pilot scope: a partial member set with the reason when resolution stopped early, and
    /// nobody when it failed outright.
    /// </summary>
    /// <remarks>
    /// It asks the resolver directly rather than through a <see cref="UserImportScopeProvider"/>. A provider's log lines
    /// describe the scope every import applies, which this filter is not, and its fail-open fallback is exactly what
    /// this import must never do. One resolution per cycle, which runs daily by default, needs no caching.
    /// </remarks>
    public class CopilotInteractionHistoryGroupResolver : IPilotGroupMemberResolver
    {
        private readonly IGroupMembershipResolver _groups;

        public CopilotInteractionHistoryGroupResolver(IGroupMembershipResolver groups)
        {
            _groups = groups ?? throw new ArgumentNullException(nameof(groups));
        }

        public async Task<PilotGroupResolution> GetMemberUpnsAsync(UserGroupsFilterModel filter)
        {
            var upns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (filter == null || !filter.IsNarrowing)
                return new PilotGroupResolution(upns);

            UserImportScopeResolution resolution;
            try
            {
                resolution = await _groups.ResolveAsync(filter);
            }
            catch (Exception ex)
            {
                return new PilotGroupResolution(upns, $"the group(s) could not be resolved ({ex.GetType().Name})");
            }

            if (resolution == null)
                return new PilotGroupResolution(upns, "the group resolver returned nothing");

            if (resolution.Members != null)
            {
                foreach (var upn in resolution.Members.UserPrincipalNames)
                    upns.Add(upn);
            }

            return resolution.Status == UserImportScopeStatus.Unavailable
                ? new PilotGroupResolution(upns, resolution.Reason)
                : new PilotGroupResolution(upns);
        }
    }
}

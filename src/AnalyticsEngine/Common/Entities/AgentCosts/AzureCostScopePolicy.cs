using System;
using System.Collections.Generic;
using System.Linq;

namespace Common.Entities.AgentCosts
{
    public static class AzureCostScopePolicy
    {
        public const string ImportErrorKey = "agentCosts.import.overlappingAzureScopes";

        public static bool HasAmbiguousScopes(IEnumerable<string> scopes)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var subscriptions = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var hasOpaqueScope = false;

            foreach (var raw in scopes)
            {
                var scope = raw?.Trim().TrimEnd('/');
                if (string.IsNullOrEmpty(scope) || !seen.Add(scope)) return true;

                var parts = scope.StartsWith("/", StringComparison.Ordinal) ? scope.Substring(1).Split('/') : Array.Empty<string>();
                if ((parts.Length == 2 || parts.Length == 4)
                    && parts[0].Equals("subscriptions", StringComparison.OrdinalIgnoreCase)
                    && parts.All(p => p.Length > 0)
                    && (parts.Length == 2 || parts[2].Equals("resourceGroups", StringComparison.OrdinalIgnoreCase)))
                {
                    if (!subscriptions.TryGetValue(parts[1], out var groups))
                    {
                        groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        subscriptions.Add(parts[1], groups);
                    }
                    groups.Add(parts.Length == 2 ? string.Empty : parts[3]);
                    if (groups.Contains(string.Empty) && groups.Count > 1) return true;
                }
                else
                {
                    // Billing and management-group membership cannot be inferred from unrelated scope paths.
                    hasOpaqueScope = true;
                }
            }

            return hasOpaqueScope && seen.Count > 1;
        }
    }

    public sealed class AzureCostScopeConflictException : InvalidOperationException
    {
        public AzureCostScopeConflictException()
            : base("Azure costs are withheld because billing scopes may overlap. Review AzureCostScopes and the stored "
                + "billing history. No stored billing data has been deleted. Copilot Studio figures are unaffected.")
        {
        }
    }
}

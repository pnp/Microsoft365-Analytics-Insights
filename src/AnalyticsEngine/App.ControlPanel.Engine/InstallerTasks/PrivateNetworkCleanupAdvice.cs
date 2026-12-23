using Azure;
using Azure.Core;
using CloudInstallEngine;
using CloudInstallEngine.Models;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using System;
using System.Collections.Generic;
using System.Linq;

namespace App.ControlPanel.Engine.InstallerTasks
{
    [JsonConverter(typeof(StringEnumConverter))]
    public enum PrivateNetworkCleanupReason
    {
        CreatorUnknown,
        Adopted,
        Unconfirmed,
        Shared,
        NotMatching,
        DnsZoneKept
    }

    /// <summary>What the operator has to do with an item. The order is the only safe order to do it in.</summary>
    internal enum PrivateNetworkCleanupAction
    {
        DeleteEndpoint,
        RemoveRecord,
        UnlinkVNet,
        AllowPublicFallback,
        DisconnectApp,
        RemoveVaultRule,
        DeleteZone
    }

    public sealed class PrivateNetworkCleanupItem
    {
        public string ResourceId { get; set; }
        public string Type { get; set; }
        public string Name { get; set; }
        /// <summary>The DNS zone or key vault the item is part of, or null.</summary>
        public string ParentName { get; set; }
        public string ResourceGroup { get; set; }
        public PrivateNetworkCleanupReason Reason { get; set; }
        public string WhyLeft { get; set; }
        public string EffectIfLeft { get; set; }
        public string HowToRemove { get; set; }
        /// <summary>The existing fail-closed guard refuses to switch to public access while this item is there.</summary>
        public bool StopsInstaller { get; set; }

        internal PrivateNetworkCleanupAction Action { get; set; }
        internal string Caution { get; set; }
        internal string SubnetId { get; set; }

        internal string Describe() => $"{Type} '{Name}'" + (ParentName == null ? "" : $" in '{ParentName}'") +
            $", resource group '{ResourceGroup}'";
    }

    public sealed class PrivateNetworkCleanupStep
    {
        public int Number { get; set; }
        public string Title { get; set; }
        public string Instructions { get; set; }
        /// <summary>For the operator to run in Azure Cloud Shell (Bash). The installer never runs them.</summary>
        public List<string> Commands { get; set; } = new List<string>();
    }

    /// <summary>
    /// Private networking the installer won't remove, and how the operator can remove it. Advice only: nothing here
    /// is a deletion plan, and no code path in the installer acts on it.
    /// </summary>
    public sealed class PrivateNetworkCleanupAdvice
    {
        private const string ListRecords = "az network private-dns record-set list ";
        private const string ListLinks = "az network private-dns link vnet list ";

        /// <summary>False means the check failed, so <see cref="Items"/> being empty says nothing about Azure.</summary>
        public bool Checked { get; private set; } = true;
        public string CheckError { get; private set; }
        public string ResourceGroupId { get; private set; }
        public List<PrivateNetworkCleanupItem> Items { get; private set; } = new List<PrivateNetworkCleanupItem>();
        public List<PrivateNetworkCleanupStep> Steps { get; } = new List<PrivateNetworkCleanupStep>();
        public List<string> InstallerWillRemove { get; private set; } = new List<string>();
        public List<string> Notes { get; private set; } = new List<string>();

        private string GroupName => new ResourceIdentifier(ResourceGroupId).Name;
        private bool OnlyUnusedZones => Items.All(i => i.Reason == PrivateNetworkCleanupReason.DnsZoneKept);

        internal static PrivateNetworkCleanupAdvice NotChecked(string resourceGroupId, Exception ex)
        {
            var failure = ex as RequestFailedException;
            return new PrivateNetworkCleanupAdvice
            {
                Checked = false,
                ResourceGroupId = resourceGroupId,
                CheckError = failure == null ? (ex is InstallException ? ex.Message : ExceptionMessages.Format(ex)) :
                    failure.Status == 0 ? "Azure couldn't be reached" :
                    $"Azure returned HTTP {failure.Status}" + (string.IsNullOrEmpty(failure.ErrorCode) ? "" : $" {failure.ErrorCode}")
            };
        }

        internal static PrivateNetworkCleanupAdvice Create(string resourceGroupId, IEnumerable<PrivateNetworkCleanupItem> items,
            IEnumerable<string> installerWillRemove, IEnumerable<string> notes)
        {
            var advice = new PrivateNetworkCleanupAdvice
            {
                ResourceGroupId = resourceGroupId,
                Items = items.OrderBy(i => i.Action).ThenBy(i => i.ParentName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList(),
                InstallerWillRemove = installerWillRemove.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList(),
                Notes = notes.ToList()
            };
            if (advice.Items.Count > 0) advice.AddSteps();
            return advice;
        }

        /// <summary>One value for a Bash command line. Inside single quotes only the single quote itself is special.</summary>
        internal static string Quote(string value) => "'" + value.Replace("'", "'\\''") + "'";

        /// <summary>One log line; the installer's end-of-run summary keeps the first 240 characters of a warning.</summary>
        internal string Headline(string whereDetailsAre)
        {
            if (!Checked)
            {
                var error = CheckError.Split('\r', '\n')[0];
                return $"Couldn't check for leftover private networking ({(error.Length > 110 ? error.Substring(0, 110) + "…" : error)}). " +
                    "This doesn't mean nothing is left.";
            }
            if (Items.Count == 0)
                return InstallerWillRemove.Count == 0
                    ? $"No private networking from this deployment is left over in resource group '{GroupName}'."
                    : $"No manual cleanup of private networking is needed. {Count(InstallerWillRemove.Count, "private networking resource")} from this deployment " +
                      "will be removed by the installer when it switches to public access.";
            if (OnlyUnusedZones)
                return $"Optional cleanup: {Count(Items.Count, "private DNS zone")} nothing uses any more. " +
                    $"Details and steps are {whereDetailsAre}.";
            var stopping = Items.Count(i => i.StopsInstaller);
            return $"Manual cleanup needed: the installer won't remove {Count(Items.Count, "private networking resource")}" +
                (stopping == 0 ? ". " : $", and {(Items.Count == 1 ? "it" : stopping + " of them")} {(stopping == 1 ? "stops" : "stop")} the switch to public access. ") +
                $"The list, effects and steps are {whereDetailsAre}.";
        }

        internal void LogHeadline(ILogger logger, string whereDetailsAre)
        {
            if (!Checked || Items.Count > 0 && !OnlyUnusedZones) logger.LogWarning(Headline(whereDetailsAre));
            else logger.LogInformation(Headline(whereDetailsAre));
        }

        internal void LogDetails(ILogger logger)
        {
            foreach (var line in Lines()) logger.LogInformation(line);
        }

        /// <summary>
        /// One entry for each log row. The commands of a step share one row, so the operator can open it and copy them
        /// without the timestamp every row starts with.
        /// </summary>
        internal IReadOnlyList<string> Lines()
        {
            var lines = new List<string>();
            if (Checked && Items.Count == 0) return lines;
            lines.Add("=== Private networking to clean up manually ===");
            if (!Checked)
            {
                lines.Add($"The installer couldn't check resource group '{GroupName}' for leftover private networking: {CheckError}");
                lines.Add("Something may still be left. The account needs to read private endpoints, private DNS zones, the web app and the key vault " +
                    "in that resource group; the Contributor role covers this. Fix the problem, then run Test Configuration to check again.");
            }
            else
            {
                lines.Add("The installer doesn't remove these resources, because it can't prove that it created them only for this deployment. " +
                    "Remove them yourself when you're sure nothing else needs them.");
                for (var i = 0; i < Items.Count; i++)
                {
                    var item = Items[i];
                    lines.Add($"{i + 1}. {item.Describe()}." + (item.StopsInstaller ? " The installer stops until this is gone." : ""));
                    lines.Add("    Why it's left: " + item.WhyLeft);
                    lines.Add("    If you leave it: " + item.EffectIfLeft);
                    lines.Add("    What to do: " + item.HowToRemove);
                }
                lines.Add("Work through the steps in this order. The installer never runs these commands. Run them yourself in Azure Cloud Shell (Bash), " +
                    "one at a time, because some of them ask you to confirm.");
                foreach (var step in Steps)
                {
                    lines.Add($"Step {step.Number}. {step.Title}. {step.Instructions}");
                    if (step.Commands.Count > 0)
                        lines.Add($"Step {step.Number} commands (double-click this line to read and copy them):" + Environment.NewLine +
                            string.Join(Environment.NewLine, step.Commands));
                }
                lines.AddRange(Notes.Select(n => "Note: " + n));
            }
            lines.Add("=== End of private networking cleanup ===");
            return lines;
        }

        private void AddSteps()
        {
            var stopsInstaller = Items.Any(i => i.StopsInstaller);
            var numbers = new Dictionary<PrivateNetworkCleanupAction, int>();
            void Add(PrivateNetworkCleanupAction? action, string title, string instructions, IEnumerable<string> commands)
            {
                var step = new PrivateNetworkCleanupStep
                {
                    Number = Steps.Count + 1, Title = title, Instructions = instructions, Commands = commands.ToList()
                };
                Steps.Add(step);
                if (action.HasValue) numbers[action.Value] = step.Number;
            }
            void AddFor(PrivateNetworkCleanupAction action, string title, string instructions,
                Func<PrivateNetworkCleanupItem, IEnumerable<string>> commands)
            {
                var items = Items.Where(i => i.Action == action).ToList();
                if (items.Count > 0) Add(action, title, instructions, items.SelectMany(commands));
            }

            var zones = Items.Select(ZoneId).Where(z => z != null).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(z => new ResourceIdentifier(z)).OrderBy(z => z.Name, StringComparer.OrdinalIgnoreCase).ToList();
            Add(null, "Check that nothing else uses them",
                "In the Azure portal, open each resource listed above. For a private endpoint, check the resource it connects to. " +
                "For a private DNS zone, check Recordsets and Virtual Network Links. If you don't recognise something, ask its owner before you go on.",
                Items.Where(i => i.Action == PrivateNetworkCleanupAction.DeleteEndpoint)
                    .Select(i => "az network private-endpoint show --ids " + Quote(i.ResourceId) +
                        " --query '[privateLinkServiceConnections,manualPrivateLinkServiceConnections][].privateLinkServiceId' --output tsv")
                    .Concat(zones.SelectMany(ReadZone)));
            AddFor(PrivateNetworkCleanupAction.DeleteEndpoint, "Delete the private endpoints",
                (stopsInstaller ? "Do this in a change window: the solution can't reach the resources behind them until you've run the installer (last step). " : "") +
                "In the portal, search for 'Private endpoints', open each one and select Delete. The command doesn't ask you to confirm.",
                i => new[] { "az network private-endpoint delete --ids " + Quote(i.ResourceId) });
            AddFor(PrivateNetworkCleanupAction.RemoveRecord, "Remove the DNS records that are still there",
                "Deleting a private endpoint normally removes its own records, so refresh the list and skip any that have gone. " +
                "In the portal, open the private DNS zone > Recordsets, select the record and delete it. Don't touch other records.",
                i => new[]
                {
                    "az network private-dns record-set " + new ResourceIdentifier(i.ResourceId).ResourceType.GetLastType().ToLowerInvariant() +
                    " delete --ids " + Quote(i.ResourceId)
                });
            AddFor(PrivateNetworkCleanupAction.UnlinkVNet, "Unlink the virtual network from the private DNS zones",
                "This makes names resolve through public DNS again in that virtual network. " +
                "In the portal, open the private DNS zone > Virtual Network Links, select the link and delete it.",
                i => new[] { "az network private-dns link vnet delete --ids " + Quote(i.ResourceId) });
            AddFor(PrivateNetworkCleanupAction.AllowPublicFallback, "Let shared private DNS zones fall back to public DNS",
                "Keep these links, because other resources use the zones. In the portal, open the private DNS zone > Virtual Network Links, edit the link and " +
                "turn on 'Enable fallback to internet'. Names with no record in the zone then resolve through public DNS.",
                i => new[] { "az network private-dns link vnet update --ids " + Quote(i.ResourceId) + " --resolution-policy NxDomainRedirect" });
            AddFor(PrivateNetworkCleanupAction.DisconnectApp, "Disconnect the web app from the virtual network",
                "In the portal, open the web app > Networking > VNet integration and select Disconnect. This restarts the web app.",
                i => new[] { "az webapp vnet-integration remove " + Scope(new ResourceIdentifier(i.ResourceId), "--name") });
            AddFor(PrivateNetworkCleanupAction.RemoveVaultRule, "Remove the subnet from the key vault firewall",
                "In the portal, open the key vault > Networking > Firewalls and virtual networks, remove the subnet and select Apply.",
                i => new[]
                {
                    "az keyvault network-rule remove " + Scope(new ResourceIdentifier(i.ResourceId).Parent, "--name") + " --subnet " + Quote(i.SubnetId)
                });
            AddFor(PrivateNetworkCleanupAction.DeleteZone, "Delete a private DNS zone only if it's empty and unused",
                "Look first: Recordsets must show only the '@' SOA record, and Virtual Network Links must be empty. Deleting a zone deletes every record in it. " +
                "In the portal, open the private DNS zone's Overview page and delete it there.",
                i => ReadZone(new ResourceIdentifier(i.ResourceId))
                    .Concat(new[] { "az network private-dns zone delete --ids " + Quote(i.ResourceId) }));
            Add(null, "Check the result", stopsInstaller
                ? "Run the installer again with the same configuration. It turns public access back on, and anything you've removed is no longer listed."
                : "Run Test Configuration again. Anything you've removed is no longer listed.",
                new string[0]);

            foreach (var item in Items)
            {
                var step = $"(step {numbers[item.Action]})";
                switch (item.Action)
                {
                    case PrivateNetworkCleanupAction.DisconnectApp: item.HowToRemove = $"disconnect it {step}."; break;
                    case PrivateNetworkCleanupAction.UnlinkVNet: item.HowToRemove = $"unlink the virtual network {step}."; break;
                    case PrivateNetworkCleanupAction.AllowPublicFallback:
                        item.HowToRemove = $"keep the link and turn on fallback to public DNS {step}, or delete the link if nothing in that virtual network needs the zone.";
                        break;
                    case PrivateNetworkCleanupAction.DeleteZone: item.HowToRemove = $"delete it if it's empty and nobody needs it {step}, or keep it."; break;
                    default: item.HowToRemove = $"delete it {step}."; break;
                }
                if (item.Caution != null) item.HowToRemove += " " + item.Caution;
            }
        }

        private static string ZoneId(PrivateNetworkCleanupItem item)
        {
            switch (item.Action)
            {
                case PrivateNetworkCleanupAction.DeleteZone: return item.ResourceId;
                case PrivateNetworkCleanupAction.RemoveRecord:
                case PrivateNetworkCleanupAction.UnlinkVNet:
                case PrivateNetworkCleanupAction.AllowPublicFallback: return new ResourceIdentifier(item.ResourceId).Parent.ToString();
                default: return null;
            }
        }

        private static IEnumerable<string> ReadZone(ResourceIdentifier zone)
        {
            // Without a query, the CLI refuses to show record sets as a table.
            yield return ListRecords + Scope(zone, "--zone-name") + " --query '[].{Name:name,Type:type}' --output table";
            yield return ListLinks + Scope(zone, "--zone-name") +
                " --query '[].{Name:name,VirtualNetwork:virtualNetwork.id}' --output table";
        }

        private static string Scope(ResourceIdentifier id, string nameOption) =>
            $"--subscription {Quote(id.SubscriptionId)} --resource-group {Quote(id.ResourceGroupName)} {nameOption} {Quote(id.Name)}";

        private static string Count(int count, string noun) => count == 1 ? "1 " + noun : $"{count} {noun}s";
    }
}

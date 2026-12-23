using Azure.Core;
using Azure.ResourceManager.Network;
using Azure.ResourceManager.PrivateDns;
using Azure.ResourceManager.PrivateDns.Models;
using Azure.ResourceManager.Resources;
using CloudInstallEngine.Azure;
using CloudInstallEngine.Azure.InstallTasks;
using CloudInstallEngine.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace App.ControlPanel.Engine.InstallerTasks
{
    /// <summary>
    /// Works out which of the networking resources read by <see cref="Review"/> the operator has to deal with, using the
    /// same rules as the teardown guards. It only reads: advice never changes what the teardown may delete.
    /// </summary>
    public sealed partial class PrivateNetworkCleanupClient
    {
        private const string NoRecord = "there's no record of who created it. Installer builds before 1854 didn't keep one.";

        internal static PrivateNetworkCleanupClient FromConfig(ResourceGroupResource group, PrivateNetworkManifest manifest, SolutionInstallConfig config)
        {
            var targets = AzurePaaSInstallJob.NetworkingTargets(config, group.Id.ToString());
            return new PrivateNetworkCleanupClient(group, manifest, targets.Select(t => t.Item1), targets.Select(t => t.Item2),
                string.IsNullOrWhiteSpace(config.NetworkConfig?.VNetName) ? null :
                    group.Id + "/providers/Microsoft.Network/virtualNetworks/" + config.NetworkConfig.VNetName);
        }

        /// <summary>Never throws for a failed read, so advice can't turn a successful install into a failed one.</summary>
        internal async Task<PrivateNetworkCleanupAdvice> CheckManualCleanup(CancellationToken ct)
        {
            try { return (await Review(ct)).ManualCleanup; }
            catch (Exception ex)
            {
                ct.ThrowIfCancellationRequested();
                return PrivateNetworkCleanupAdvice.NotChecked(_group.Id.ToString(), ex);
            }
        }

        private sealed class LiveNetworking
        {
            public readonly List<LiveEndpoint> Endpoints = new List<LiveEndpoint>();
            public readonly List<LiveZone> Zones = new List<LiveZone>();
            /// <summary>Web app integrations and key vault subnet rules.</summary>
            public readonly List<PrivateNetworkArtifact> Relationships = new List<PrivateNetworkArtifact>();
        }

        private sealed class LiveEndpoint
        {
            public LiveEndpoint(PrivateEndpointResource endpoint, IEnumerable<PrivateDnsZoneGroupResource> groups)
            {
                var connections = endpoint.Data.PrivateLinkServiceConnections.Concat(endpoint.Data.ManualPrivateLinkServiceConnections).ToList();
                Targets = connections.Select(c => c.PrivateLinkServiceId?.ToString()).Where(t => t != null).ToList();
                Ambiguous = connections.Count != 1 || connections[0].GroupIds.Count != 1;
                Tags = endpoint.Data.Tags;
                Artifact = new PrivateNetworkArtifact
                {
                    Id = endpoint.Id.ToString(), Kind = PrivateNetworkProvenance.Endpoint, TargetId = Targets.FirstOrDefault(),
                    GroupId = connections.SelectMany(c => c.GroupIds).FirstOrDefault(), SubnetId = endpoint.Data.Subnet?.Id?.ToString()
                };
                Groups = groups.Select(g => new PrivateNetworkArtifact
                {
                    Id = g.Id.ToString(), Kind = PrivateNetworkProvenance.ZoneGroup, TargetId = Artifact.Id,
                    ZoneIds = g.Data.PrivateDnsZoneConfigs.Select(c => c.PrivateDnsZoneId?.ToString()).Where(z => z != null).ToList(),
                    Records = PrivateDnsZoneInstallTask.ReadRecords(g.Data.PrivateDnsZoneConfigs)
                }).ToList();
            }

            public PrivateNetworkArtifact Artifact { get; }
            public List<PrivateNetworkArtifact> Groups { get; }
            public List<string> Targets { get; }
            public bool Ambiguous { get; }
            public IDictionary<string, string> Tags { get; }
            public string Name => NameOf(Artifact.Id);
        }

        private sealed class LiveZone
        {
            public PrivateDnsZoneResource Zone;
            public readonly List<PrivateDnsRecordData> Records = new List<PrivateDnsRecordData>();
            public readonly List<VirtualNetworkLinkResource> Links = new List<VirtualNetworkLinkResource>();
            public string Id => Zone.Id.ToString();
            public string Name => Zone.Data.Name;
        }

        private sealed class Finding
        {
            public Finding(PrivateNetworkCleanupReason reason, string why, string caution = null)
            {
                Reason = reason;
                Why = why;
                Caution = caution;
            }
            public PrivateNetworkCleanupReason Reason { get; }
            public string Why { get; }
            public string Caution { get; }
        }

        private async Task<PrivateNetworkCleanupAdvice> DescribeManualCleanup(LiveNetworking live, CancellationToken ct)
        {
            var items = new List<PrivateNetworkCleanupItem>();
            var automatic = new List<string>();
            var notes = new List<string>();

            var ours = live.Endpoints.Where(e => e.Targets.Any(t => _targets.Contains(t)) || _endpointNames.Contains(e.Name) ||
                Saved(e.Artifact.Id)?.Removed == false).ToList();
            var vnets = new HashSet<string>(_manifest.Artifacts.Select(a => VNetOf(a.SubnetId))
                .Concat(_manifest.Artifacts.Where(a => a.Kind == PrivateNetworkProvenance.Link).Select(a => a.TargetId))
                .Concat(ours.Select(e => VNetOf(e.Artifact.SubnetId))).Concat(new[] { _previousVnetId })
                .Where(v => !string.IsNullOrWhiteSpace(v)), StringComparer.OrdinalIgnoreCase);
            var retiredRedis = live.Endpoints.Except(ours).Where(e => vnets.Contains(VNetOf(e.Artifact.SubnetId) ?? "") &&
                e.Targets.Any(t => new ResourceIdentifier(t).ResourceType.Namespace.Equals("Microsoft.Cache", StringComparison.OrdinalIgnoreCase))).ToList();
            var others = live.Endpoints.Except(ours).Except(retiredRedis).ToList();

            // Records in these zone groups go when the installer deletes its own endpoints.
            var ownedGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var endpoint in ours)
            {
                var finding = await CheckEndpoint(endpoint, live, ct);
                if (finding == null)
                {
                    automatic.Add($"Private endpoint '{endpoint.Name}'");
                    ownedGroups.UnionWith(endpoint.Groups.Select(g => g.Id));
                }
                else
                    items.Add(EndpointItem(endpoint, finding, true));
            }
            items.AddRange(retiredRedis.Select(e => EndpointItem(e, new Finding(PrivateNetworkCleanupReason.CreatorUnknown,
                "it connects to Azure Cache for Redis, which this solution no longer uses, and " + NoRecord), false)));

            foreach (var zone in live.Zones)
                AddZoneItems(zone, live, ours.Concat(retiredRedis).ToList(), others, ownedGroups, vnets, items, automatic, notes);

            foreach (var relationship in live.Relationships)
            {
                var finding = CheckOwnership(relationship, null);
                var integration = relationship.Kind == PrivateNetworkProvenance.Integration;
                var recorded = Saved(relationship.Id)?.Removed == false;
                // A subnet rule for some other virtual network was added by an administrator; it isn't left over from this deployment.
                if (!integration && !recorded && !vnets.Contains(VNetOf(relationship.SubnetId) ?? "")) continue;
                var target = NameOf(relationship.TargetId);
                var subnet = $"{NameOf(VNetOf(relationship.SubnetId))}/{NameOf(relationship.SubnetId)}";
                if (finding == null)
                {
                    automatic.Add(integration ? $"Virtual network integration of web app '{target}'" : $"Subnet '{subnet}' in the firewall of key vault '{target}'");
                    continue;
                }
                var item = integration
                    ? Item(relationship.Id, "Web app virtual network integration", PrivateNetworkCleanupAction.DisconnectApp, finding, true,
                        $"the web app keeps sending its outbound traffic and DNS lookups through subnet '{subnet}'.")
                    : Item(relationship.Id, "Key vault subnet rule", PrivateNetworkCleanupAction.RemoveVaultRule, finding, recorded,
                        $"the key vault firewall keeps admitting traffic from subnet '{subnet}'.");
                if (!integration)
                {
                    item.Name = subnet;
                    item.ParentName = target;
                }
                item.SubnetId = relationship.SubnetId;
                items.Add(item);
            }

            if (items.Any(i => i.Reason != PrivateNetworkCleanupReason.DnsZoneKept))
            {
                if (items.Any(i => i.Reason == PrivateNetworkCleanupReason.CreatorUnknown))
                    notes.Add("If you still have the installer configuration file saved by the run that created these resources (build 1854 or later), use that file instead. " +
                        "The installer can then remove what it recorded.");
                var neighbours = others.Where(e => vnets.Contains(VNetOf(e.Artifact.SubnetId) ?? "")).Select(e => $"'{e.Name}'").ToList();
                if (neighbours.Count > 0)
                    notes.Add($"Other private endpoints use the same virtual network but don't match this deployment: {Shorten(neighbours)}. Leave them alone unless their owner agrees.");
                notes.Add($"Only resource group '{_group.Id.Name}' was checked. Virtual networks and subnets aren't listed; the installer never removes them, and they don't affect name resolution.");
            }
            var elsewhere = ours.SelectMany(e => e.Groups).SelectMany(g => g.ZoneIds).Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(z => !live.Zones.Any(l => PrivateNetworkProvenance.Same(l.Id, z)))
                .Select(z => $"'{NameOf(z)}' in resource group '{new ResourceIdentifier(z).ResourceGroupName}'").ToList();
            if (elsewhere.Count > 0)
                notes.Add($"The private endpoints also use private DNS zones that weren't checked: {Shorten(elsewhere)}. Check their records and virtual network links yourself.");
            return PrivateNetworkCleanupAdvice.Create(_group.Id.ToString(), items, automatic, notes);
        }

        private async Task<Finding> CheckEndpoint(LiveEndpoint endpoint, LiveNetworking live, CancellationToken ct)
        {
            if (Saved(endpoint.Artifact.Id) == null && !endpoint.Targets.Any(t => _targets.Contains(t)))
                return new Finding(PrivateNetworkCleanupReason.NotMatching,
                    $"it has the name this deployment would use, but connects to {(endpoint.Targets.Count == 0 ? "nothing" : "'" + NameOf(endpoint.Targets[0]) + "'")}.",
                    "Ask its owner first: it may belong to something else.");
            var finding = CheckOwnership(endpoint.Artifact, endpoint.Tags);
            if (finding == null && endpoint.Ambiguous)
                finding = new Finding(PrivateNetworkCleanupReason.NotMatching, "it has more than one connection, and the installer creates only one.");
            foreach (var group in endpoint.Groups)
            {
                var sharing = live.Endpoints.Where(e => e != endpoint && e.Groups.Any(g => g.Records.Any(r => group.Records.Any(own => SameRecord(own, r)))))
                    .Select(e => $"private endpoint '{e.Name}'").ToList();
                var caution = sharing.Count == 0 ? null :
                    $"Ask the owner of {Shorten(sharing)} first: deleting this endpoint also deletes the DNS record they share.";
                if (finding != null)
                {
                    if (caution != null) return new Finding(finding.Reason, finding.Why, caution);
                    continue;
                }
                var name = $"its DNS zone group '{NameOf(group.Id)}'";
                var saved = Saved(group.Id);
                finding = CheckOwnership(group, null);
                if (finding != null)
                    finding = new Finding(finding.Reason, $"the installer created the endpoint but can't remove {name}: {finding.Why}", caution);
                else if (saved.Records.Count == 0 || saved.Records.Any(r => !r.CreatedExclusively))
                    finding = new Finding(PrivateNetworkCleanupReason.Shared, $"{name} uses a DNS record that already existed, or that couldn't be confirmed.", caution);
                else
                {
                    // The teardown's own check, so the advice can't say "removed automatically" when the teardown would refuse.
                    try { await ValidateRecords(saved, false, ct); }
                    catch (InstallException)
                    {
                        finding = caution != null
                            ? new Finding(PrivateNetworkCleanupReason.Shared, $"other resources use its DNS record: {Shorten(sharing)}.", caution)
                            : new Finding(PrivateNetworkCleanupReason.NotMatching, $"the DNS records of {name} don't match what the installer recorded, or another zone group's records can't be read yet.");
                    }
                }
            }
            return finding;
        }

        private void AddZoneItems(LiveZone zone, LiveNetworking live, List<LiveEndpoint> ours, List<LiveEndpoint> others, HashSet<string> ownedGroups,
            HashSet<string> vnets, List<PrivateNetworkCleanupItem> items, List<string> automatic, List<string> notes)
        {
            var targetNames = new HashSet<string>(_targets.Select(t => new ResourceIdentifier(t))
                .Where(t => SupportsZone(t.ResourceType.ToString(), zone.Name)).Select(t => t.Name), StringComparer.OrdinalIgnoreCase);
            var recorded = Saved(zone.Id) != null || _manifest.Artifacts.Any(a => a.ZoneIds.Contains(zone.Id, StringComparer.OrdinalIgnoreCase));
            var relevant = targetNames.Count > 0 || recorded;

            bool IsTargetRecord(PrivateNetworkRecord record) => IsAddress(record) && targetNames.Contains(record.Name.Split('.')[0]);
            bool InGroups(PrivateNetworkRecord record, IEnumerable<PrivateNetworkArtifact> groups) =>
                groups.Any(g => g.Records.Any(r => SameRecord(r, record)));
            var records = zone.Records.Select(r => new PrivateNetworkRecord
            {
                ZoneId = zone.Id, Name = r.Name, Type = r.Id.ResourceType.GetLastType(),
                Addresses = r.ARecords.Select(a => a.IPv4Address.ToString()).Concat(r.AaaaRecords.Select(a => a.IPv6Address.ToString())).ToList()
            }).Where(r => !PrivateNetworkProvenance.Same(r.Type, "SOA")).ToList();
            var ourRecords = records.Where(r => IsTargetRecord(r) || InGroups(r, ours.SelectMany(e => e.Groups)) ||
                InGroups(r, _manifest.Artifacts.Where(a => a.Kind == PrivateNetworkProvenance.ZoneGroup))).ToList();
            var usedBy = records.Except(ourRecords).Select(r => $"record '{r.Name}'")
                .Concat(others.Where(e => e.Groups.Any(g => g.ZoneIds.Contains(zone.Id, StringComparer.OrdinalIgnoreCase)))
                    .Select(e => $"private endpoint '{e.Name}'")).ToList();
            var staleRecords = ourRecords.Where(r => !InGroups(r, live.Endpoints.SelectMany(e => e.Groups).Where(g => ownedGroups.Contains(g.Id)))).ToList();
            var itemsBefore = items.Count;

            foreach (var record in ourRecords.Where(IsTargetRecord))
            {
                var finding = CheckRecord(record, live, others);
                if (finding == null) continue;
                var item = Item(zone.Id + "/" + record.Type + "/" + record.Name, $"DNS {record.Type.ToUpperInvariant()} record", PrivateNetworkCleanupAction.RemoveRecord, finding, true,
                    $"computers in virtual networks linked to this zone get {string.Join(", ", record.Addresses)} for {PublicName(record, zone.Name)}, not its public address.");
                item.Name = record.Name;
                item.ParentName = zone.Name;
                items.Add(item);
            }

            // True when a link has to stay, so the zone does too.
            var stillLinked = false;
            foreach (var link in zone.Links)
            {
                var vnetId = link.Data.VirtualNetworkId?.ToString();
                var saved = Saved(link.Id.ToString());
                var active = saved?.Removed == false;
                var known = vnets.Contains(vnetId ?? "");
                if (!active && !known && (usedBy.Count > 0 || !relevant))
                {
                    stillLinked = true;
                    continue;
                }
                var vnet = NameOf(vnetId);
                var finding = CheckOwnership(new PrivateNetworkArtifact
                {
                    Id = link.Id.ToString(), Kind = PrivateNetworkProvenance.Link, TargetId = vnetId, ZoneIds = new List<string> { zone.Id }
                }, link.Data.Tags);
                if (finding == null && usedBy.Count == 0)
                {
                    automatic.Add($"Virtual network link '{link.Data.Name}' in private DNS zone '{zone.Name}'");
                    continue;
                }
                var stops = active ? saved.CreatedByInstaller && finding != null
                    : targetNames.Count > 0 && !string.IsNullOrWhiteSpace(_previousVnetId) && PrivateNetworkProvenance.Same(vnetId, _previousVnetId);
                if (!stops && staleRecords.Count == 0 && link.Data.PrivateDnsResolutionPolicy == PrivateDnsResolutionPolicy.NxDomainRedirect)
                {
                    stillLinked = true;
                    continue;
                }
                if (finding == null)
                    finding = new Finding(PrivateNetworkCleanupReason.Shared, $"other resources use this DNS zone: {Shorten(usedBy)}.");
                else if (!active && !known)
                    finding = new Finding(PrivateNetworkCleanupReason.NotMatching,
                        $"it's for virtual network '{vnet}', which isn't one this deployment recorded, and there's no record of who created it.");
                else if (usedBy.Count > 0)
                    finding = new Finding(finding.Reason, $"{finding.Why} Other resources also use this DNS zone: {Shorten(usedBy)}.", !stops ? null :
                        "If something else in that virtual network needs the zone, don't unlink it. Keep this deployment on private networking until nothing does.");
                var names = staleRecords.Select(r => PublicName(r, zone.Name)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var linkItem = Item(link.Id.ToString(), "Virtual network link", usedBy.Count > 0 && !stops ? PrivateNetworkCleanupAction.AllowPublicFallback
                    : PrivateNetworkCleanupAction.UnlinkVNet, finding, stops, names.Count > 0
                    ? $"computers in virtual network '{vnet}' keep getting the old private address for {Shorten(names)}."
                    : $"computers in virtual network '{vnet}' may get 'name not found' for {PublicZone(zone.Name)} names, because this zone answers instead of public DNS.");
                linkItem.ParentName = zone.Name;
                items.Add(linkItem);
            }

            var listed = items.Count > itemsBefore;
            if (usedBy.Count > 0)
            {
                if (listed) notes.Add($"Keep private DNS zone '{zone.Name}'. Other resources use it: {Shorten(usedBy)}.");
            }
            else if (!stillLinked && (relevant || listed))
                items.Add(Item(zone.Id, "Private DNS zone", PrivateNetworkCleanupAction.DeleteZone, new Finding(PrivateNetworkCleanupReason.DnsZoneKept,
                    "the installer never deletes private DNS zones, because that deletes every record in them."), false,
                    "nothing changes for name resolution once no virtual network is linked to it. Azure charges a small monthly amount for each zone."));
        }

        private Finding CheckRecord(PrivateNetworkRecord record, LiveNetworking live, List<LiveEndpoint> others)
        {
            var owner = _manifest.Artifacts.FirstOrDefault(a => a.Kind == PrivateNetworkProvenance.ZoneGroup && a.CreatedByInstaller && a.CreationConfirmed &&
                !a.Removed && a.Records.Any(r => r.CreatedExclusively && PrivateNetworkProvenance.Same(r.ZoneId, record.ZoneId) &&
                    PrivateNetworkProvenance.Same(r.Name, record.Name)));
            if (owner != null)
                return live.Endpoints.SelectMany(e => e.Groups).Any(g => PrivateNetworkProvenance.Same(g.Id, owner.Id)) ? null
                    : new Finding(PrivateNetworkCleanupReason.NotMatching, "it should have gone with its private endpoint, which no longer exists.");
            var user = live.Endpoints.FirstOrDefault(e => e.Groups.Any(g => g.Records.Any(r => SameRecord(r, record))));
            if (user == null) return new Finding(PrivateNetworkCleanupReason.CreatorUnknown, NoRecord);
            if (others.Contains(user))
                return new Finding(PrivateNetworkCleanupReason.Shared, $"private endpoint '{user.Name}', which doesn't match this deployment, uses it.",
                    "Ask the owner of that endpoint first.");
            var caution = $"It should go when you delete private endpoint '{user.Name}'.";
            var group = Saved(user.Groups.First(g => g.Records.Any(r => SameRecord(r, record))).Id);
            if (group == null || group.Removed) return new Finding(PrivateNetworkCleanupReason.CreatorUnknown, NoRecord, caution);
            return group.CreatedByInstaller
                ? new Finding(PrivateNetworkCleanupReason.Shared, "it already existed, or couldn't be confirmed, when the installer started using it.", caution)
                : new Finding(PrivateNetworkCleanupReason.Adopted, "it already existed when the installer first recorded this deployment's networking.", caution);
        }

        /// <summary>Null when the saved record proves this deployment created it, as the teardown's own validation requires.</summary>
        private Finding CheckOwnership(PrivateNetworkArtifact actual, IDictionary<string, string> tags)
        {
            var saved = Saved(actual.Id);
            if (saved == null) return new Finding(PrivateNetworkCleanupReason.CreatorUnknown, NoRecord);
            if (saved.Removed)
                return new Finding(PrivateNetworkCleanupReason.CreatorUnknown, "the installer recorded it as removed, so something else has created it again.");
            if (!saved.CreatedByInstaller)
                return new Finding(PrivateNetworkCleanupReason.Adopted,
                    "it already existed when the installer first recorded this deployment's networking, so the installer only reused it.");
            if (!saved.CreationConfirmed)
                return new Finding(PrivateNetworkCleanupReason.Unconfirmed, "an earlier run started to create it but never confirmed that it had.");
            if (!PrivateNetworkProvenance.Matches(saved, actual))
                return new Finding(PrivateNetworkCleanupReason.NotMatching, "what it connects to has changed since the installer created it.");
            if (tags != null && (!tags.TryGetValue(PrivateNetworkProvenance.OwnerTag, out var token) ||
                !string.Equals(token, _manifest.DeploymentToken, StringComparison.Ordinal)))
                return new Finding(PrivateNetworkCleanupReason.NotMatching, $"its {PrivateNetworkProvenance.OwnerTag} tag doesn't match this deployment.");
            return null;
        }

        private static PrivateNetworkCleanupItem EndpointItem(LiveEndpoint endpoint, Finding finding, bool stops) =>
            Item(endpoint.Artifact.Id, "Private endpoint", PrivateNetworkCleanupAction.DeleteEndpoint, finding, stops,
                $"it keeps a private address in virtual network '{NameOf(VNetOf(endpoint.Artifact.SubnetId))}', and Azure keeps charging for it.");

        private static PrivateNetworkCleanupItem Item(string id, string type, PrivateNetworkCleanupAction action, Finding finding, bool stops, string effect) =>
            new PrivateNetworkCleanupItem
            {
                ResourceId = id, Type = type, Name = NameOf(id), ResourceGroup = new ResourceIdentifier(id).ResourceGroupName, Action = action,
                Reason = finding.Reason, WhyLeft = finding.Why, Caution = finding.Caution, EffectIfLeft = effect, StopsInstaller = stops
            };

        private PrivateNetworkArtifact Saved(string id) => _manifest.Artifacts.SingleOrDefault(a => PrivateNetworkProvenance.Same(a.Id, id));
        private static string NameOf(string id) => string.IsNullOrEmpty(id) ? "unknown" : new ResourceIdentifier(id).Name;
        private static string VNetOf(string subnetId) => string.IsNullOrEmpty(subnetId) ? null : new ResourceIdentifier(subnetId).Parent.ToString();
        private static bool IsAddress(PrivateNetworkRecord record) =>
            PrivateNetworkProvenance.Same(record.Type, "A") || PrivateNetworkProvenance.Same(record.Type, "AAAA");
        private static bool SameRecord(PrivateNetworkRecord a, PrivateNetworkRecord b) => PrivateNetworkProvenance.Same(a.ZoneId, b.ZoneId) &&
            PrivateNetworkProvenance.Same(a.Name, b.Name) && PrivateNetworkProvenance.Same(a.Type, b.Type);
        private static string PublicZone(string zone) => PrivateNetworkProvenance.Same(zone, "privatelink.vaultcore.azure.net") ? "vault.azure.net"
            : zone.StartsWith("privatelink.", StringComparison.OrdinalIgnoreCase) ? zone.Substring("privatelink.".Length) : zone;
        private static string PublicName(PrivateNetworkRecord record, string zone) => record.Name + "." + PublicZone(zone);
        private static string Shorten(List<string> names) => string.Join(", ", names.Take(3)) + (names.Count > 3 ? $" and {names.Count - 3} more" : "");
    }
}

using App.ControlPanel.Engine.Entities;
using Common.Entities;
using Common.Entities.CopilotCosts;
using Common.Entities.Installer;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace App.ControlPanel.Engine.Prerequisites
{
    public enum PrerequisiteCategory
    {
        AppRegistration,
        ApplicationPermissions,
        DelegatedConnections,
        AzureResources,
        RuntimeAccess,
        DeploymentAccess,
        OperationalChecks,
        OptionalEnrichment
    }

    /// <summary>Who acts on a requirement, in the order the page and the export list them. Installer means nobody has to.</summary>
    public enum PrerequisiteOwner
    {
        EntraAdmin,
        AzureOwner,
        NetworkOwner,
        DatabaseOwner,
        Microsoft365Admin,
        ExchangeAdmin,
        TeamsAdmin,
        SharePointAdmin,
        PowerPlatformAdmin,
        PurviewAdmin,
        PrivacyOwner,
        BillingOwner,
        SolutionOperator,
        Installer
    }

    public enum PrerequisiteStage
    {
        BeforeDeployment,
        DuringDeployment,
        AfterDeployment,
        BeforeAndAfter
    }

    /// <summary>In order of urgency, so that sorting by status puts blockers first.</summary>
    public enum PrerequisiteStatus
    {
        Blocker,
        Required,
        Check,
        Optional
    }

    /// <summary>An item's explanation as headed sections: the page renders the headings, the plain-text form labels them.</summary>
    public sealed class PrerequisiteDetail
    {
        internal PrerequisiteDetail(string title, string summary, params KeyValuePair<string, string>[] sections)
        {
            Title = title;
            Summary = summary;
            Sections = sections.Where(s => !string.IsNullOrWhiteSpace(s.Value)).ToArray();
        }

        public string Title { get; }
        public string Summary { get; }
        public IReadOnlyList<KeyValuePair<string, string>> Sections { get; }

        internal static KeyValuePair<string, string> Section(string heading, string text) => new KeyValuePair<string, string>(heading, text);

        public override string ToString() => Title + (string.IsNullOrEmpty(Summary) ? "" : "\r\n" + Summary)
            + string.Concat(Sections.Select(s => "\r\n\r\n" + s.Key + ": " + s.Value));
    }

    public sealed class DeploymentRequirement
    {
        public string Id { get; internal set; }
        public PrerequisiteCategory Category { get; internal set; }
        public string Name { get; internal set; }
        public string Identity { get; internal set; }
        public string Scope { get; internal set; }
        public string Purpose { get; internal set; }
        public string AdminAction { get; internal set; }
        public string Responsibility { get; internal set; }
        public string Reference { get; internal set; }
        /// <summary>Everyone with a part in this item. The first leads it.</summary>
        public IReadOnlyList<PrerequisiteOwner> Owners { get; internal set; }
        public PrerequisiteStage Stage { get; internal set; }
        public PrerequisiteStatus Status { get; internal set; }
        public string OwnerText => string.Join(" + ", Owners.Select(DeploymentPrerequisiteReport.OwnerTitle));
        public IReadOnlyList<string> Workloads => _workloads;
        private readonly List<string> _workloads = new List<string>();
        private readonly Dictionary<string, string> _workloadPurposes = new Dictionary<string, string>();

        internal void AddWorkload(string name, string purpose)
        {
            if (!_workloads.Contains(name)) _workloads.Add(name);
            if (!_workloadPurposes.TryGetValue(name, out var existing)) _workloadPurposes.Add(name, purpose);
            else if (!existing.Contains(purpose)) _workloadPurposes[name] = existing + " " + purpose;
        }

        public string PurposeFor(string workload) => _workloadPurposes.TryGetValue(workload, out var purpose) ? purpose : Purpose;

        public string Details => Detail.ToString();

        public PrerequisiteDetail Detail => DetailFor(null);

        internal PrerequisiteDetail DetailFor(string workload) => new PrerequisiteDetail(Name,
            "Status: " + DeploymentPrerequisiteReport.StatusTitle(Status) + "  |  When: " + DeploymentPrerequisiteReport.StageTitle(Stage)
            + "  |  Owner: " + OwnerText,
            PrerequisiteDetail.Section("Category", DeploymentPrerequisiteReport.CategoryTitle(Category)),
            PrerequisiteDetail.Section("Identity / permission type", Identity),
            PrerequisiteDetail.Section("Scope / audience", Scope),
            PrerequisiteDetail.Section("Needed for", workload ?? string.Join(", ", Workloads)),
            PrerequisiteDetail.Section("Why", workload == null ? Purpose : PurposeFor(workload)),
            PrerequisiteDetail.Section("Who sets this up", Responsibility),
            PrerequisiteDetail.Section("Setup notes and checks", AdminAction));
    }

    public sealed class WorkloadPermissionRow
    {
        public string Workload { get; internal set; }
        public DeploymentRequirement Requirement { get; internal set; }
        public bool NoApplicationGrant { get; internal set; }
        public string Permission => NoApplicationGrant ? "None (Graph / Activity API app-only)" : Requirement.Name;
        public string ApiAndType => NoApplicationGrant ? "No Graph / Activity API application grant" : Requirement.Identity;
        public string Why => Requirement.PurposeFor(Workload);
        public string Need => NoApplicationGrant ? "No app-only grant" :
            Requirement.Category == PrerequisiteCategory.OptionalEnrichment ? "Optional extra" :
            Requirement.Category == PrerequisiteCategory.DelegatedConnections ? "Delegated connection" : "Required application permission";
        public string Details => Detail.ToString();

        public PrerequisiteDetail Detail
        {
            get
            {
                var detail = Requirement.DetailFor(Workload);
                return NoApplicationGrant
                    ? new PrerequisiteDetail(Workload + ": " + Permission, "Workload setup: " + detail.Title + "\r\n" + detail.Summary, detail.Sections.ToArray())
                    : detail;
            }
        }
    }

    public sealed class OptionalAzureComponent
    {
        public string Id { get; internal set; }
        public string Name { get; internal set; }
        public bool CanRemoveWithoutChangingImports { get; internal set; }
        public string FunctionalityLost { get; internal set; }
        public string HowToRemove { get; internal set; }
        public string Status => CanRemoveWithoutChangingImports ? "Optional for base imports"
            : Id == "openai" ? "Required while shared-model summaries are selected" : "Required while Teams calls import is selected";
        public string Details => Detail.ToString();

        public PrerequisiteDetail Detail => new PrerequisiteDetail(Name, "Currently selected in the installer. " + Status + ".",
            PrerequisiteDetail.Section("Functionality lost", FunctionalityLost),
            PrerequisiteDetail.Section("How to leave it out", HowToRemove),
            PrerequisiteDetail.Section("Before you remove anything", DeploymentPrerequisiteReport.RemovalNotice));
    }

    public sealed class DeploymentPrerequisiteReport
    {
        public IReadOnlyList<string> Workloads { get; internal set; }
        public IReadOnlyList<DeploymentRequirement> Requirements { get; internal set; }
        public IReadOnlyList<string> ConfigurationChoices { get; internal set; }
        public IReadOnlyList<WorkloadPermissionRow> WorkloadPermissions { get; internal set; } = Array.Empty<WorkloadPermissionRow>();
        public IReadOnlyList<OptionalAzureComponent> OptionalComponents { get; internal set; } = Array.Empty<OptionalAzureComponent>();

        public const string ScopeNotice = "Planning guidance, not an access check. Based on the current workload and infrastructure selections. "
            + "No Azure or tenant discovery is performed. Each item distinguishes installer-managed setup from approvals and checks.";
        public const string PrivacyNotice = "Shareable by design: entered names, IDs, addresses, paths and credentials are excluded. "
            + "Administrators must identify the target tenant, apps, resources and scopes separately.";
        public const string RemovalNotice = "This is a read-only review, not an automatic change. Turning provisioning off does not delete existing Azure resources, revoke existing grants or erase imported data. For an existing deployment, update the runtime configuration and have the resource owner retire unused services separately after checking dependencies.";

        public static string CategoryTitle(PrerequisiteCategory category)
        {
            switch (category)
            {
                case PrerequisiteCategory.AppRegistration: return "Entra app registration";
                case PrerequisiteCategory.ApplicationPermissions: return "Application permissions";
                case PrerequisiteCategory.DelegatedConnections: return "Delegated connections";
                case PrerequisiteCategory.AzureResources: return "Azure resources";
                case PrerequisiteCategory.RuntimeAccess: return "Runtime RBAC & database access";
                case PrerequisiteCategory.DeploymentAccess: return "Deployment access";
                case PrerequisiteCategory.OperationalChecks: return "Setup checks";
                default: return "Optional extras";
            }
        }

        public static string OwnerTitle(PrerequisiteOwner owner)
        {
            switch (owner)
            {
                case PrerequisiteOwner.EntraAdmin: return "Entra admin";
                case PrerequisiteOwner.AzureOwner: return "Azure owner";
                case PrerequisiteOwner.NetworkOwner: return "Network / DNS";
                case PrerequisiteOwner.DatabaseOwner: return "Database owner";
                case PrerequisiteOwner.Microsoft365Admin: return "Microsoft 365 admin";
                case PrerequisiteOwner.ExchangeAdmin: return "Exchange admin";
                case PrerequisiteOwner.TeamsAdmin: return "Teams admin";
                case PrerequisiteOwner.SharePointAdmin: return "SharePoint admin";
                case PrerequisiteOwner.PowerPlatformAdmin: return "Power Platform admin";
                case PrerequisiteOwner.PurviewAdmin: return "Purview admin";
                case PrerequisiteOwner.PrivacyOwner: return "Privacy / data protection";
                case PrerequisiteOwner.BillingOwner: return "Billing owner";
                case PrerequisiteOwner.SolutionOperator: return "Solution operator";
                default: return "Installer (automatic)";
            }
        }

        public static string StageTitle(PrerequisiteStage stage)
        {
            switch (stage)
            {
                case PrerequisiteStage.BeforeDeployment: return "Before deployment";
                case PrerequisiteStage.DuringDeployment: return "During deployment";
                case PrerequisiteStage.AfterDeployment: return "After deployment";
                default: return "Before and after deployment";
            }
        }

        public static string StatusTitle(PrerequisiteStatus status) => status.ToString();

        public static string CategoryDescription(PrerequisiteCategory category)
        {
            switch (category)
            {
                case PrerequisiteCategory.AppRegistration:
                    return "The runtime app registration and the portal's app roles. Everything else on this page assumes they exist. An Entra application administrator creates them before deployment; the installer only consumes their details. The deployment app that runs the installer is a separate registration, and its Azure roles are under Deployment access.";
                case PrerequisiteCategory.ApplicationPermissions:
                    return "Permissions for the runtime app to read the selected Microsoft 365 data without a signed-in user. An Entra consent administrator grants these; the installer does not grant API consent.";
                case PrerequisiteCategory.DelegatedConnections:
                    return "Features that read on behalf of a connected person. An Entra administrator approves delegated consent, then a portal operator connects the reader after deployment. Application permissions alone cannot replace that connection.";
                case PrerequisiteCategory.AzureResources:
                    return "The installer creates or reuses these services during deployment. This is not a request to create every resource by hand. The Azure owner reviews cost, policy and capacity first; exceptions such as an existing Hybrid Worker VM are called out.";
                case PrerequisiteCategory.RuntimeAccess:
                    return "The access the running solution needs after deployment. The installer configures the solution's Azure and SQL grants; external billing scopes need their own owner. These are separate from Microsoft 365 API consent.";
                case PrerequisiteCategory.DeploymentAccess:
                    return "Access used to install or upgrade, not standing runtime privileges. The deployment identity must be authorised before the run; vault/database permissions that the installer can configure are identified separately.";
                case PrerequisiteCategory.OperationalChecks:
                    return "Checks for the named service, network or subscription owner. They do not all require a configuration change: if the stated condition is already met, no action is needed. This offline document has not tested those conditions.";
                default:
                    return "Extra Graph access that adds detail to a selected import but is not needed for it to run: readable file/site and meeting context for Copilot audit events, recovery of older Copilot audit history, and the URL of a site that the SharePoint site usage report returns without one. These are not required for raw audit ingestion or for the rest of the usage reports. They call graph.microsoft.com over HTTPS (TCP 443). Viewing this category enables nothing; historical recovery is started from the portal. Azure AI Language/OpenAI options are listed separately under Azure resources.";
            }
        }

        public string ToMarkdown()
        {
            var text = new StringBuilder("# Microsoft 365 Analytics Insights - deployment prerequisites\n\n");
            text.AppendLine("[Checklist by owner](#checklist-by-owner) | [Runtime API permissions by workload](#runtime-api-permissions-by-selected-workload) | [Selected optional Azure components](#selected-azure-components-you-could-leave-out)").AppendLine();
            text.AppendLine("## What this document is for").AppendLine();
            text.AppendLine("Microsoft 365 Analytics Insights collects selected Microsoft 365 activity and usage data into an Azure SQL database and presents it in a web portal. A Windows App Service hosts that portal and two background import jobs; Azure Storage keeps checkpoints and connection state, and Application Insights records diagnostics. Optional services are added only when selected.").AppendLine();
            text.AppendLine("Use this document to agree the deployment with the relevant Entra, Azure, network, Exchange, SharePoint and billing owners. It describes the requested end state and who supplies it. It is not a script, an instruction for the recipient to provision everything manually, or evidence that access is already working.").AppendLine();
            text.AppendLine(Prose(ScopeNotice)).AppendLine().AppendLine(Prose(PrivacyNotice)).AppendLine();
            AppendOwnerChecklist(text);
            text.AppendLine("## How setup is divided").AppendLine();
            text.AppendLine("| Stage | Who | What happens |");
            text.AppendLine("| --- | --- | --- |");
            text.AppendLine("| Before deployment | Tenant / subscription owners | Approve the selected data access, prepare the two app registrations and API consent, authorise the deployment identity, and confirm the network/provider/policy/capacity checks below. Existing compliant settings need no change. |");
            text.AppendLine("| During deployment | Installer operator running the installer | The installer creates or reuses the Azure services, configures supported runtime roles and database access, applies selected schema/content tasks and can deploy the SharePoint tracker. Manual resource creation is not normally required. |");
            text.AppendLine("| After deployment | Portal operator and any required reader | Connect selected Teams or billing readers, set workload-specific runtime options, and validate the first import. The installer does not sign a delegated reader in for you. |").AppendLine();
            text.AppendLine("## Identities and permission types").AppendLine();
            text.AppendLine("| Identity / term | Meaning |");
            text.AppendLine("| --- | --- |");
            text.AppendLine("| Deployment app | Separate Entra application used by the installer to create/configure Azure resources and perform upgrades. Its management privileges are not required by the runtime app. |");
            text.AppendLine("| Runtime app | Entra application used by the portal/importers to read Microsoft 365 APIs and obtain service-principal tokens. Application API permissions need tenant admin consent; Azure RBAC is a different grant. |");
            text.AppendLine("| Managed identity | Azure identity attached to App Service or Automation. The installer uses it for the documented Key Vault/SQL access; it does not replace the runtime app's Microsoft 365 permissions. |");
            text.AppendLine("| Delegated reader | A signed-in person whose source-data rights are used by Teams/billing connections. App consent does not grant that person a new directory or billing role. |");
            text.AppendLine("| Azure RBAC / SQL roles | Azure roles govern resource management or data-plane access. SQL contained-user roles govern database access. Neither is a Microsoft Graph permission. |").AppendLine();
            text.AppendLine("## Selected deployment options").AppendLine();
            foreach (var choice in ConfigurationChoices) text.Append("- ").AppendLine(Prose(choice));
            text.AppendLine().AppendLine("Host patterns below describe this build's Azure/Microsoft 365 public-cloud application traffic. Replace brace placeholders with the agreed resource names privately; they are not literal firewall destinations. Keep the underlying App Service/Hybrid Worker platform dependencies allowed according to Microsoft's network guidance as well.");
            text.AppendLine();
            text.AppendLine("## Selected workloads").AppendLine();
            if (Workloads.Count == 0) text.AppendLine("No workloads selected. Shared infrastructure below is still part of this installer's deployment.");
            foreach (var workload in Workloads) text.Append("- ").AppendLine(Prose(workload));
            text.AppendLine().AppendLine("## Selected Azure components you could leave out").AppendLine();
            text.AppendLine("These services can add cost and access requirements even when their extra functionality is not wanted. Only components currently selected in the installer are listed. Service Bus is removable only if Teams calls import is not wanted.").AppendLine();
            if (OptionalComponents.Count == 0)
                text.AppendLine("Text Analytics, Service Bus and Azure OpenAI are not selected; there are no selected components from this optional set to review.");
            else
            {
                text.AppendLine("| Selected component | Can it be left out? | Functionality lost | What to change |");
                text.AppendLine("| --- | --- | --- | --- |");
                foreach (var component in OptionalComponents)
                    text.Append("| ").Append(Escape(component.Name)).Append(" | ").Append(Escape(component.Status))
                        .Append(" | ").Append(Escape(component.FunctionalityLost)).Append(" | ")
                        .Append(Escape(component.HowToRemove)).AppendLine(" |");
            }
            text.AppendLine().AppendLine(Prose(RemovalNotice)).AppendLine();
            text.AppendLine("## Runtime API permissions by selected workload").AppendLine();
            text.AppendLine("This is the runtime app registration's permission list, not the deployment account's Azure roles. Each selected import is listed with the API, permission type and its own reason. Application permissions require admin consent; delegated rows additionally need the connected reader described later. Optional extra permissions are labelled as such: the import that lists one runs without it, and its reason says what it adds. A broader permission already required by another selected import is shown when it covers a narrower one.").AppendLine();
            if (Workloads.Count == 0) text.AppendLine("No workload imports are selected.");
            foreach (var workload in Workloads)
            {
                text.Append("### ").AppendLine(Prose(workload)).AppendLine();
                text.AppendLine("| Runtime permission / connection | API / permission type | Required or optional? | Why this import needs it |");
                text.AppendLine("| --- | --- | --- | --- |");
                foreach (var permission in WorkloadPermissions.Where(p => p.Workload == workload))
                    text.Append("| ").Append(Escape(permission.Permission)).Append(" | ").Append(Escape(permission.ApiAndType))
                        .Append(" | ").Append(Escape(permission.Need)).Append(" | ").Append(Escape(permission.Why)).AppendLine(" |");
                text.AppendLine();
            }
            text.AppendLine().AppendLine("## Access boundaries").AppendLine();
            text.AppendLine("- Application permissions belong to the runtime app registration and require administrator consent. They are not Azure RBAC or user directory roles.");
            text.AppendLine("- Delegated connections also require a signed-in reader with access to the source. Consent does not grant that reader a new role.");
            text.AppendLine("- Keep the deployment account separate from the runtime app and managed identities. Do not assign Owner or Global Administrator to the runtime app.");
            text.AppendLine("- The current installer grants Reader on the deployment resource group (control-plane read only), and each data-plane role on the one resource the runtime uses: the storage account, the Teams calls queue (Service Bus Data Owner, when enabled), and the Azure AI accounts. Earlier installers granted the data-plane roles on the whole resource group; a re-run reports any such assignment for an administrator to remove, and never removes it itself.");
            text.AppendLine("- This report does not grant permissions, create resources or change configuration. Review optional services and broad scopes before approving.");
            foreach (PrerequisiteCategory category in Enum.GetValues(typeof(PrerequisiteCategory)))
            {
                var requirements = Requirements.Where(r => r.Category == category).ToList();
                if (requirements.Count == 0) continue;
                text.AppendLine().Append("## ").AppendLine(CategoryTitle(category)).AppendLine();
                text.AppendLine(Prose(CategoryDescription(category))).AppendLine();
                text.AppendLine("| Requirement | Status | Owner | When | Identity / type | Scope / audience | Needed for |");
                text.AppendLine("| --- | --- | --- | --- | --- | --- | --- |");
                foreach (var requirement in requirements)
                {
                    text.Append("| ").Append(Escape(requirement.Name)).Append(" | ").Append(StatusTitle(requirement.Status))
                        .Append(" | ").Append(Escape(requirement.OwnerText)).Append(" | ").Append(StageTitle(requirement.Stage))
                        .Append(" | ").Append(Escape(requirement.Identity)).Append(" | ").Append(Escape(requirement.Scope))
                        .Append(" | ").Append(Escape(string.Join(", ", requirement.Workloads))).AppendLine(" |");
                }
                foreach (var requirement in requirements)
                {
                    text.AppendLine().Append("### ").AppendLine(Prose(requirement.Name)).AppendLine()
                        .Append("**Status:** ").Append(StatusTitle(requirement.Status)).Append(". **When:** ").Append(StageTitle(requirement.Stage))
                        .Append(". **Owner:** ").AppendLine(Prose(requirement.OwnerText)).AppendLine()
                        .AppendLine(Prose(requirement.Purpose)).AppendLine()
                        .Append("**Identity / permission type:** ").AppendLine(Prose(requirement.Identity)).AppendLine()
                        .Append("**Scope / traffic path:** ").AppendLine(Prose(requirement.Scope)).AppendLine()
                        .Append("**Applies to:** ").AppendLine(Prose(string.Join(", ", requirement.Workloads))).AppendLine()
                        .Append("**Who sets this up:** ").AppendLine(Prose(requirement.Responsibility)).AppendLine()
                        .Append("**Setup notes and checks:** ").AppendLine(Prose(requirement.AdminAction)).AppendLine()
                        .Append("[Reference](").Append(requirement.Reference).AppendLine(")");
                }
            }
            text.AppendLine().AppendLine("## Administrator handoff checklist").AppendLine();
            text.AppendLine("1. Confirm the selected workloads and optional infrastructure; remove unneeded options in the installer and regenerate this report.");
            text.AppendLine("2. Identify the runtime app, deployment app, managed identities and any delegated readers out of band. Approve only the listed audiences, permission types and scopes.");
            text.AppendLine("3. Have each owner work through their list under Checklist by owner: consent, deployment privileges, licensing, privacy, network paths, provider registration, policy compatibility and capacity. A satisfied check requires no change; unresolved items need an owner before deployment.");
            text.AppendLine("4. Run the installer with the approved configuration. Let it create/reuse resources and configure the documented runtime grants; do not duplicate that work manually unless a pre-provisioned deployment has been agreed.");
            text.AppendLine("5. After deployment, connect any selected delegated readers and configure the workload-specific runtime settings. Confirm allowed and denied access where data is scoped.");
            text.AppendLine("6. Run Test Configuration, then validate the selected workloads in the portal and importer logs. Some delegated and billing imports are not covered by Test Configuration; a permission grant or resource existing is not proof of a successful import.");
            return text.ToString();
        }

        // Markdown reads "<name>" as an HTML tag and drops it, so every "<" in the export is escaped. In a table cell "|" is
        // escaped too and a line break (CRLF, CR or LF) becomes "<br>". A run of backslashes just before any of these is
        // doubled first, so it stays literal: otherwise C:\<folder> would become C:\\<folder>, which renders as one
        // backslash and a <folder> tag.
        private static string Prose(string value) => EscapeMarkdown(value, @"(\\*)(<)");

        private static string Escape(string value) =>
            EscapeMarkdown(value.Replace("\r\n", "\n").Replace('\r', '\n'), @"(\\*)([<|\n])");

        private static string EscapeMarkdown(string value, string pattern) => Regex.Replace(value, pattern, m =>
            m.Groups[1].Value + m.Groups[1].Value + (m.Groups[2].Value == "\n" ? "<br>" : "\\" + m.Groups[2].Value));

        /// <summary>Owners in display order, each with the items they act on. An item with several owners is under each of them.</summary>
        public IReadOnlyList<KeyValuePair<PrerequisiteOwner, IReadOnlyList<DeploymentRequirement>>> ByOwner() =>
            Enum.GetValues(typeof(PrerequisiteOwner)).Cast<PrerequisiteOwner>()
                .Select(owner => new KeyValuePair<PrerequisiteOwner, IReadOnlyList<DeploymentRequirement>>(owner,
                    Requirements.Where(r => r.Owners.Contains(owner)).OrderBy(r => r.Status).ThenBy(r => r.Stage)
                        .ThenBy(r => r.Category).ThenBy(r => r.Name, StringComparer.Ordinal).ToArray()))
                .Where(group => group.Value.Count > 0).ToArray();

        private void AppendOwnerChecklist(StringBuilder text)
        {
            text.AppendLine("## Checklist by owner").AppendLine();
            text.AppendLine("Each person can work through their own list. An item that needs more than one person is listed under each of them. Details for every item follow later in this document, grouped by category.").AppendLine();
            foreach (var group in ByOwner())
            {
                var automatic = group.Key == PrerequisiteOwner.Installer;
                text.Append("### ").Append(OwnerTitle(group.Key)).Append(" (").Append(group.Value.Count).AppendLine(")").AppendLine();
                if (automatic)
                    text.AppendLine("No action needed: the installer does these during deployment. They are listed so that the owners above can review them.").AppendLine();
                foreach (var requirement in group.Value)
                {
                    var category = CategoryTitle(requirement.Category);
                    text.Append(automatic ? "- **" : "- [ ] **").Append(Prose(requirement.Name)).Append("** - ")
                        .Append(StatusTitle(requirement.Status)).Append(", ").Append(StageTitle(requirement.Stage).ToLowerInvariant()).Append(". ")
                        .Append(Prose(string.Equals(requirement.Identity, category, StringComparison.OrdinalIgnoreCase) ? category : category + " (" + requirement.Identity + ")"))
                        .Append(". For: ").AppendLine(Prose(string.Join(", ", requirement.Workloads)));
                }
                text.AppendLine();
            }
        }

        internal void BuildWorkloadPermissions()
        {
            var rows = new List<WorkloadPermissionRow>();
            foreach (var workload in Workloads)
            {
                var relevant = Requirements.Where(r => r.Workloads.Contains(workload)).ToArray();
                if (!relevant.Any(r => r.Category == PrerequisiteCategory.ApplicationPermissions))
                    rows.Add(new WorkloadPermissionRow { Workload = workload, Requirement = relevant.First(), NoApplicationGrant = true });
                foreach (var requirement in relevant.Where(r => r.Category == PrerequisiteCategory.ApplicationPermissions
                    || r.Category == PrerequisiteCategory.DelegatedConnections || r.Category == PrerequisiteCategory.OptionalEnrichment))
                    rows.Add(new WorkloadPermissionRow { Workload = workload, Requirement = requirement });
            }
            WorkloadPermissions = rows;
        }
    }

    /// <summary>
    /// One catalogue for the native page and administrator handoff. Add a workload decision here for each
    /// ImportProp; the coverage test rejects new toggles without a prerequisite decision.
    /// Only selection flags are read: never include entered environment values in this shareable report.
    /// </summary>
    public static class DeploymentPrerequisites
    {
        internal const string TeamsChannelContentSecretRequirement =
            "Connecting Teams for delegated channel messages and replies, and refreshing that connection, require the runtime app's client secret even when it uses a certificate for app-only Team metadata.";
        internal const string TeamsCallRecordsSecretRequirement =
            "Teams call-record ingestion and the webhook subscription status check require the runtime app's client secret. A certificate alone cannot run these features.";

        private const string Graph = "Microsoft Graph - application, admin consent";
        private const string GraphScope = "Runtime app / tenant";
        private const string GraphReference = "https://learn.microsoft.com/graph/permissions-reference";
        private const string RbacReference = "https://learn.microsoft.com/azure/role-based-access-control/built-in-roles";
        private const string OpenAIUserRoleReference = "https://learn.microsoft.com/azure/role-based-access-control/built-in-roles/ai-machine-learning#cognitive-services-openai-user";
        private const string AuditReference = "https://learn.microsoft.com/office/office-365-management-api/office-365-management-activity-api-reference";
        private const string ProjectReference = "https://github.com/pnp/Microsoft365-Analytics-Insights/wiki";
        private const string Shared = "Shared solution infrastructure";

        private sealed class WorkloadDefinition
        {
            public string Property { get; }
            public string Name { get; }
            public Action<Builder> AddRequirements { get; }
            public WorkloadDefinition(string property, string name, Action<Builder> add)
            { Property = property; Name = name; AddRequirements = add; }
        }

        private static readonly WorkloadDefinition[] Catalogue =
        {
            new WorkloadDefinition(nameof(ImportTaskSettings.GraphUsersMetadata), "User & licence inventory", b =>
            {
                b.Permission("User.Read.All", "User delta, profiles, managers and assigned licences.");
                b.Permission("Directory.Read.All", "Test Configuration requires this grant for the user import. The import uses it to read the members of the groups named in UserGroupsFilter, when that filter is set; GroupMember.Read.All alone would cover that read. Per-user group-membership reads were removed.");
                b.Permission("Organization.Read.All", "Purchased SKU inventory, including prepaid and unassigned seats. Test Configuration explicitly checks this grant even when a broader directory grant is present.");
            }),
            new WorkloadDefinition(nameof(ImportTaskSettings.GraphUsageReports), "Microsoft 365 usage reports", b =>
            {
                b.Reports("Read the Microsoft 365 activity reports for Teams, email, SharePoint, OneDrive, Viva Engage and app usage.");
                b.OptionalSitesRead("Recommended: look up the URL of a site that the SharePoint site usage report returns without one (a known report issue). Without this grant, such a site's row is skipped unless its URL is already cached, and 'SPSiteIdToUrlCache: Error loading site URL' is logged; rows that include a URL still import. Sites hidden by concealed report names are skipped either way.");
            }),
            new WorkloadDefinition(nameof(ImportTaskSettings.GraphCopilotUsageReports), "Microsoft 365 Copilot usage reports", b =>
            {
                b.Reports("Read the official Microsoft 365 Copilot user-count summary/trend and per-user usage-detail reports.");
                b.Check("copilot-reports-licence", new[] { PrerequisiteOwner.Microsoft365Admin }, "Copilot usage report availability", "Microsoft 365 administrator",
                    "Microsoft 365 global cloud", "The official Copilot usage reports need eligible Copilot licensing and report data; report publication is not immediate.",
                    "Confirm supported cloud, licences and report availability. Enable user inventory separately for licence/organisation context.", GraphReference);
            }),
            new WorkloadDefinition(nameof(ImportTaskSettings.GraphTeams), "Teams deep analytics", b =>
            {
                b.Permission("Group.Read.All", "Enumerate groups, owners and members, and read Teams, channels and tabs. This build uses the existing Group.Read.All path; it does not install a resource-specific-consent Teams app.");
                b.Permission("User.Read.All", "Resolve team owners and members to their directory user records.");
                b.Add("teams-delegated", PrerequisiteCategory.DelegatedConnections, "Team.ReadBasic.All + ChannelMessage.Read.All",
                    "Microsoft Graph - delegated, admin consent", "Runtime app + connected Teams member",
                    "Channel messages and replies are read with per-Team delegated refresh tokens, not the runtime app-only token.",
                    "Consent these delegated permissions; allow openid, email, profile and offline_access. Register the portal Web sign-in redirect URI. A Portal.Administration operator uses Connect to Microsoft Teams and authorises each Team they can access. Private/shared channels still require membership. " +
                    $"No extra setup for paging: TeamsMaxPagesPerTeamPerCycle is an optional App Service setting (default {Common.Entities.Config.AppConfig.DefaultTeamsMaxPagesPerTeamPerCycle} message and reply pages per Team; 0 disables the page limit). Deferred reads resume from the existing storage account.",
                    "https://learn.microsoft.com/graph/api/channel-list-messages");
                b.Add("teams-channel-content-credential", PrerequisiteCategory.AppRegistration, "Runtime client secret for Teams channel content",
                    "Runtime app registration", "Portal connection and importer token refresh",
                    TeamsChannelContentSecretRequirement,
                    "If you need channel messages and replies, supply the runtime app's client secret through your normal deployment process. Do not copy its value into this handoff. Without a secret, app-only Team metadata can still import, but the delegated Teams connection will not work.",
                    ProjectReference, status: PrerequisiteStatus.Check);
            }),
            new WorkloadDefinition(nameof(ImportTaskSettings.Calls), "Teams call records", b =>
            {
                b.Permission("CallRecords.Read.All", "Create the call-record notification subscription and read call records.");
                b.Permission("User.Read.All", "Resolve call participants and organisers to their directory user principal names.");
                b.Check("calls-webhook", new[] { PrerequisiteOwner.NetworkOwner, PrerequisiteOwner.TeamsAdmin }, "Public HTTPS call-record webhook", "Network / Teams administrator", "Portal webhook and Service Bus queue",
                    "Microsoft Graph must reach and validate the calls webhook even when the solution's data services are private.",
                    "Keep the notification endpoint reachable by Graph. Ensure Service Bus is enabled and reachable by the web app and importer. Permission consent alone does not prove subscription or queue readiness.", GraphReference);
                b.Add("teams-call-records-credential", PrerequisiteCategory.AppRegistration, "Runtime client secret for Teams call records",
                    "Runtime app registration", "Portal webhook and importer",
                    TeamsCallRecordsSecretRequirement,
                    "Supply the runtime app's client secret through your normal deployment process, or deselect Teams call records if the runtime must remain certificate-only. Do not copy the secret value into this handoff.", ProjectReference);
            }),
            new WorkloadDefinition(nameof(ImportTaskSettings.SentEmails), "Sent email metadata", b =>
            {
                if (b.Config?.CognitiveServicesEnabled == true)
                {
                    b.Permission("Mail.Read", "Read the Sent Items message delta of the selected mailboxes, including message bodies for Azure AI Language sentiment scoring. Without sentiment scoring, Mail.ReadBasic.All is enough.");
                    b.Add("sent-email-sentiment-language", PrerequisiteCategory.OptionalEnrichment, "Sent-email sentiment language",
                        "App Service application setting", "Office 365 Activity Importer",
                        "SentEmailSentimentLanguage selects one language for all sent-email sentiment. If unset, Azure AI Language uses English.",
                        "For predominantly non-English email, optionally set SentEmailSentimentLanguage to a supported language code (for example es). This does not detect each email's language or add a billed request or permission. Changing it does not rescore existing email.",
                        "https://learn.microsoft.com/azure/ai-services/language-service/sentiment-opinion-mining/language-support",
                        owners: new[] { PrerequisiteOwner.SolutionOperator });
                }
                else
                    b.Permission("Mail.ReadBasic.All", "Read the Sent Items message delta of the selected mailboxes: subject, sent time, sender and recipients. Message bodies are not read while sentiment scoring is off.");
                b.Check("mail-inventory", new[] { PrerequisiteOwner.SolutionOperator }, "Mailbox inventory in the analytics database", "Solution administrator", "Approved Exchange Online mailboxes",
                    "The sent-email importer scans users with a populated Mail field in SQL. The mail permission alone does not populate that inventory.",
                    "For a new deployment, enable User & licence inventory and approve its directory permissions, or supply an already populated supported inventory. Confirm Exchange Online mailboxes and apply mailbox access controls independently.", ProjectReference);
                b.Check("mail-scope", new[] { PrerequisiteOwner.ExchangeAdmin }, "Mailbox access scope", "Exchange administrator", "Only the approved mailboxes",
                    "An application mail permission can read every mailbox unless Exchange access controls restrict it. A user-group import filter is not an authorisation boundary.",
                    "This build's importer and Test Configuration look for the Entra mail permission in the runtime app's token. An application access policy (New-ApplicationAccessPolicy -AccessRight RestrictAccess) is the way to restrict that Entra grant to the approved mailboxes. Microsoft now says not to create new application access policies, because RBAC for Applications replaces them and existing policies will eventually need migrating, so agree that trade-off with the Exchange administrator. RBAC for Applications cannot restrict an Entra grant, because its grants are additive, and on its own it leaves the mail permission out of the token, so this build's sent-email import skips itself. A policy change can take more than an hour to reach Microsoft Graph, even after Test-ApplicationAccessPolicy shows the expected result. Prove that an allowed mailbox is read and a denied mailbox is refused; never keep tenant-wide consent merely to silence a check.",
                    "https://learn.microsoft.com/powershell/module/exchangepowershell/new-applicationaccesspolicy");
            }),
            new WorkloadDefinition(nameof(ImportTaskSettings.ActivityLog), "SharePoint / OneDrive audit", b =>
                b.Audit(false, "Read SharePoint and OneDrive audit events from the Audit.SharePoint content feed.")),
            new WorkloadDefinition(nameof(ImportTaskSettings.Copilot), "Microsoft 365 Copilot audit", b =>
            {
                b.Audit(false, "Read CopilotInteraction audit events from the Audit.General content feed.");
                b.OptionalSitesRead("Resolve the SharePoint and OneDrive files and sites that Copilot audit events refer to, adding readable file/site context. Raw audit interaction import does not need it.");
                b.Add("copilot-meeting-enrichment", PrerequisiteCategory.OptionalEnrichment, "OnlineMeetings.Read.All",
                    Graph, "Copilot users in the audit records", "Resolve the Teams meeting that a Copilot audit event refers to, adding meeting context. Raw audit interaction import does not need it.",
                    "Request it only if meeting context is wanted. After consent, a Teams administrator creates an application access policy for the runtime app (New-CsApplicationAccessPolicy) and grants it to the Copilot users whose meetings are looked up, per user or tenant-wide (Grant-CsApplicationAccessPolicy). Without the policy Graph refuses the read and the importer logs a warning naming these cmdlets. The lookup resolves each user by user principal name, which needs User.Read.All; request that too if no other selected import does. Meetings that a user attended but did not organise may still not resolve.",
                    "https://learn.microsoft.com/graph/cloud-communication-online-meeting-application-access-policy",
                    owners: new[] { PrerequisiteOwner.EntraAdmin, PrerequisiteOwner.TeamsAdmin });
                b.Add("copilot-backfill", PrerequisiteCategory.OptionalEnrichment, "AuditLogsQuery.Read.All",
                    Graph, GraphScope, "Recover older Copilot audit history through the Microsoft Graph audit log query API. The regular Copilot audit import does not need it.",
                    "Request it only if historical recovery is wanted; a Portal.Administration operator then starts the Copilot audit backfill from the portal. Without this grant the backfill job fails with 'AuditLogsQuery.Read.All is missing from the runtime app token', while the regular audit import carries on. Confirm audit retention and licensing for the period to recover.", GraphReference,
                    owners: new[] { PrerequisiteOwner.EntraAdmin, PrerequisiteOwner.SolutionOperator });
            }),
            new WorkloadDefinition(nameof(ImportTaskSettings.ImportPowerPlatform), "Power Platform audit activity", b =>
            {
                b.Audit(false, "Read Power Apps, Power Automate, Power BI and Copilot Studio activity from the Audit.General content feed.");
                b.Check("powerplatform-auditing", new[] { PrerequisiteOwner.PowerPlatformAdmin }, "Power Platform activity logging in each production environment", "Power Platform administrator (environment system administrator or customizer)",
                    "Each Power Platform production environment to analyse",
                    "Microsoft Purview auditing, which the Office 365 Management Activity API serves, gets an environment's user activity logs only after auditing is configured and 'Enable SAS Logging in Purview' is turned on for that environment. Only production environments are captured. Power Platform admin activity is collected by default.",
                    "Configure auditing for each production environment, then in the Power Platform admin center go to Manage > Environments > {environment} > Settings > Product > Privacy and Security and turn on 'Enable SAS Logging in Purview' under Storage Shared Access Signature (SAS) Security Settings. Add https://*.api.powerplatformusercontent.com to the allow list first, or most SAS features stop working. The setting is only visible when the minimum Office licensing requirements are met.",
                    "https://learn.microsoft.com/power-platform/admin/activity-logging-auditing/activity-logs-overview");
            }),
            new WorkloadDefinition(nameof(ImportTaskSettings.ImportDlp), "Microsoft Purview DLP events", b =>
            {
                b.Audit(true, "Read Microsoft Purview DLP policy events from the separate DLP.All content feed.");
                b.Check("dlp-licence", new[] { PrerequisiteOwner.PurviewAdmin }, "DLP policy and licence coverage", "Purview administrator", "DLP.All feed",
                    "The DLP feed is distinct from general audit and Copilot interaction blocking signals.",
                    "Confirm eligible Purview licensing, active DLP policies and supported locations. This feed is not a Copilot-agent-specific DLP feed.", AuditReference);
            }),
            new WorkloadDefinition(nameof(ImportTaskSettings.WebTraffic), "SharePoint page traffic", b =>
            {
                b.Check("tracker", new[] { PrerequisiteOwner.SharePointAdmin }, "SharePoint tracker deployment", "SharePoint administrator + site-collection administrator",
                    "Tenant app catalog and each approved target site",
                    "AITracker sends page-view telemetry from browsers to Application Insights and reads its settings from the portal; the Application Insights importer then copies the hits to SQL, applying UserGroupsFilter. This workload needs no runtime Graph application permission just to collect page hits.",
                    "Approve tenant-wide SPFx package deployment; tracking remains enabled per selected site collection. The installer signs into SharePoint interactively, separately from the runtime app. Classic pages must permit the script/customisation path; browser clients must reach the portal and telemetry endpoint.", ProjectReference);
            }),
            new WorkloadDefinition(nameof(ImportTaskSettings.Agent365PackageCatalog), "Agent 365 package catalog", b =>
            {
                b.Permission("CopilotPackages.Read.All", "Read the tenant's Agent 365 package catalog and documented usage metrics.");
                b.Check("agent365-licence", new[] { PrerequisiteOwner.Microsoft365Admin }, "Microsoft Agent 365 licence", "Microsoft 365 administrator", "Tenant package-management availability",
                    "Consent alone does not license or enable the Package Management API.",
                    "Confirm Microsoft Agent 365 licensing and API availability before expecting catalog data.", GraphReference);
            }),
            new WorkloadDefinition(nameof(ImportTaskSettings.CopilotInteractionHistory), "Copilot AI interaction history", b =>
            {
                b.Permission("AiEnterpriseInteraction.Read.All", "Read per-user enterprise interaction history; separate from the Management Activity audit feed.");
                b.Permission("User.Read.All", "Resolve users for per-user interaction-history reads.");
                b.Check("interaction-pilot", new[] { PrerequisiteOwner.Microsoft365Admin, PrerequisiteOwner.SolutionOperator }, "Interaction-history scope and licensing (recommended pilot)", "Microsoft 365 administrator", "Approved licensed users",
                    "The import makes one Graph call per user, for at most CopilotInteractionHistoryMaxUsersPerCycle users per cycle (default 500), oldest watermark first. Only users with the M365_COPILOT_BUSINESS_CHAT service plan return data; others are backed off, and a user whose read returns nothing is retried after 72 hours.",
                    "Start with a pilot: set CopilotInteractionHistoryGroupsFilter for this import only, or use the shared UserGroupsFilter. When both narrow the scope, only users in both are eligible. An unresolved filter without a last good scope imports nobody rather than widening the scope. Optionally set CopilotInteractionHistoryCopilotLicensedOnly to restrict the result further to imported Microsoft 365 Copilot seat holders. Enable the User & licence inventory import and let it load licence holdings first; without eligible holdings this option imports nobody. " +
                    GroupScopePermissionGuidance + " These filters limit processing; they are not a Graph security boundary.", GraphReference);
            }),
            new WorkloadDefinition(nameof(ImportTaskSettings.CopilotStudioCredits), "Copilot Studio billed credits", b =>
            {
                b.Add("studio-connection", PrerequisiteCategory.DelegatedConnections, "CopilotStudio.Licenses.Read",
                    "Power Platform API - delegated, admin consent", "Runtime app + connected Global, Power Platform or Dynamics 365 Administrator",
                    "The consumption importer reads the preview Copilot Studio credit usage reports as a connected administrator. The application-only path reads capacity, not consumption.",
                    "Add this delegated permission of the Power Platform API (application ID 8578e004-a5c6-46e7-913e-12f58912df43) to the runtime app and grant admin consent. CopilotStudio.Licenses.Read is not yet listed in Microsoft's Power Platform API permission reference; if the API does not offer it in your tenant, ask Microsoft rather than substituting another permission. If the app registration lists no Power Platform API permission, the connection sign-in fails with AADSTS650057. Register the portal Web redirect URI https://{portal-host}/signin-agent-costs and allow offline_access. A Portal.Administration operator then connects a Global, Power Platform or Dynamics 365 Administrator, the only roles the usage reports accept, under Administration > Copilot Studio billing connection. The token is requested for https://api.powerplatform.com/.default: .default is a token audience, not a permission to consent.",
                    "https://learn.microsoft.com/power-platform/admin/programmability-tutorial-download-copilot-credit-usage-reports",
                    owners: new[] { PrerequisiteOwner.EntraAdmin, PrerequisiteOwner.SolutionOperator, PrerequisiteOwner.PowerPlatformAdmin });
                b.Add("studio-environment-names", PrerequisiteCategory.OptionalEnrichment, "EnvironmentManagement.Environments.Read",
                    "Power Platform API - delegated, admin consent", "Runtime app + connected administrator",
                    "Resolve friendly environment names for the billing report. This does not control access to consumption data.",
                    "Grant this delegated permission only if friendly names are needed. Without it, the importer still reads usage reports and displays environment IDs.",
                    "https://learn.microsoft.com/power-platform/admin/programmability-permission-reference");
                b.Check("studio-capacity", new[] { PrerequisiteOwner.PowerPlatformAdmin }, "Application-only capacity access (Power Platform reader role)", "Power Platform administrator or Power Platform role-based access control administrator",
                    "Runtime enterprise application, tenant scope",
                    "Without a delegated connection the source only attempts the capacity route. This role assignment does not give access to the consumption reports.",
                    "Assign the Power Platform reader role (c886ad2e-27f7-4874-8381-5849b8d8a090) at scope /tenants/{tenant-id} to the runtime enterprise application's object ID through the Power Platform authorization API (preview). New-PowerAppManagementApp is the legacy, broader alternative. Do not assign tenant administrator roles to the runtime app. Prove the capacity request succeeds, and do not expect an application-only grant to unlock consumption.",
                    "https://learn.microsoft.com/power-platform/admin/programmability-tutorial-rbac-role-assignment");
            }),
            new WorkloadDefinition(nameof(ImportTaskSettings.AzureCostManagement), "Azure cost management", b =>
            {
                b.Add("azure-cost-reader", PrerequisiteCategory.RuntimeAccess, "Cost Management Reader", "Runtime app - Azure RBAC",
                    "Each approved AzureCostScopes scope, not the whole tenant",
                    "Read Azure spend using the management.azure.com audience. The deployment resource-group Reader assignment does not cover external billing scopes.",
                    "Assign Cost Management Reader at each supported subscription/resource-group scope. EA/MCA billing scopes have separate billing-role rules; ask the billing owner to approve access, not assume a subscription role covers them.",
                    "https://learn.microsoft.com/azure/cost-management-billing/costs/assign-access-acm-data",
                    "The owner of each external Azure/billing scope grants read access separately. The installer does not grant access to those cost scopes.",
                    new[] { PrerequisiteOwner.BillingOwner }, PrerequisiteStage.BeforeDeployment);
                b.Check("azure-cost-scopes", new[] { PrerequisiteOwner.BillingOwner, PrerequisiteOwner.SolutionOperator }, "Explicit billing scopes and meter filters", "Azure billing administrator", "App Service runtime settings",
                    "The installer does not populate AzureCostScopes. With no meter filter every meter in the configured scope can be imported.",
                    "Set AzureCostScopes explicitly; review AzureCostGroupBy, service/meter filters and billing tags. Isolate workloads by scope when billing cannot distinguish them. Prepaid capacity is not Azure pay-as-you-go spend.", ProjectReference,
                    stage: PrerequisiteStage.AfterDeployment);
            }),
            new WorkloadDefinition(nameof(ImportTaskSettings.CopilotCostManagement), "Copilot credit history (preview)", b =>
            {
                foreach (var scope in CostScopes.Graph)
                    b.Add("cost-" + scope, PrerequisiteCategory.DelegatedConnections, scope.Substring(scope.LastIndexOf('/') + 1),
                        "Microsoft Graph - delegated, admin consent", "Runtime app + dedicated connected reader",
                        "Read selected-policy Copilot credit balances and consumption through Microsoft Graph beta APIs.",
                        "Consent this delegated permission, not an application permission. Register the portal HTTPS origin plus /copilot-cost/callback as a Web redirect URI. A Portal.Administration operator connects a reader with active tenant-wide Global Reader; allow openid, profile and offline_access. Do not bypass MFA or Conditional Access.", GraphReference);
                b.Permission("User.Read.All", "Directory inventory for the preview collector, independently of the user metadata import.");
                b.Check("cost-preview", new[] { PrerequisiteOwner.Microsoft365Admin }, "Preview approval and durable Table storage", "Tenant security administrator", "Delegated reader and solution storage",
                    "The source APIs are beta and not supported for production use. A connected reader and reachable Azure Table storage are mandatory.",
                    "Approve preview use explicitly. The installer enables the connection flag but does not connect a reader or grant consent. Verify the post-deployment probe; Test Configuration cannot validate delegated access.", ProjectReference);
            })
        };

        public static IReadOnlyList<string> WorkloadProperties => Catalogue.Select(w => w.Property).ToArray();

        public static DeploymentPrerequisiteReport Build(SolutionInstallConfig config)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            var settings = config.SolutionConfig?.ImportTaskSettings ?? new ImportTaskSettings();
            var selected = Catalogue.Where(w => settings.IsImportEnabled(w.Property)).ToArray();
            var builder = new Builder { Workload = Shared, Config = config };
            AddSharedRequirements(builder, config);
            foreach (var workload in selected)
            {
                builder.Workload = workload.Name;
                workload.AddRequirements(builder);
            }
            if (UserScopedWorkloads.Any(property => settings.IsImportEnabled(property)))
                AddUserScopeFilterCheck(builder);
            builder.CoverGroupReadPermissions();
            AddSelectedInfrastructure(builder, config, settings);
            AddPlatformChecks(builder, config, settings);
            AddConversationContent(builder, config, settings);
            AddInteractionAnalysis(builder, settings);
            var report = new DeploymentPrerequisiteReport
            {
                Workloads = selected.Select(w => w.Name).ToArray(),
                OptionalComponents = SelectedOptionalComponents(config, settings),
                ConfigurationChoices = new[]
                {
                    "Environment preset: " + config.EnvironmentType + ". Resource requests are described below; this is not a tenant-size capacity assessment.",
                    "SQL authentication selection: " + (config.SqlAuthMode == SqlServerAuthMode.EntraId ? "Microsoft Entra ID" : "legacy SQL login") + ". Existing-server authentication is detected during deployment, not converted by this report.",
                    "Networking: " + (config.NetworkConfig?.Enabled == true
                        ? config.NetworkConfig.AllowPublicAccess ? "VNet/private endpoints selected, with public access also allowed." : "VNet/private endpoints selected, with public data-service access disabled."
                        : "public service endpoints; no VNet/private endpoints selected."),
                    "Optional services: Service Bus " + (config.ServiceBusEnabled ? "selected" : "off")
                        + "; Azure AI Language " + (config.CognitiveServicesEnabled ? "selected" : "off")
                        + "; Azure OpenAI " + (config.FoundryPromptEnabled ? "selected" : "off")
                        + "; health alerts " + (config.HealthMonitoring?.Enabled == true ? "selected" : "off") + ".",
                    "Installer tasks: release content " + (config.TasksConfig?.InstallLatestSolutionContent == true ? "selected" : "not selected")
                        + "; database schema upgrade " + (config.TasksConfig?.UpgradeSchema == true ? "selected" : "not selected") + ".",
                    "Package source: " + (config.DownloadLatestStable ? "latest stable GitHub release." : "local release ZIPs; automatic GitHub downloads are not selected.")
                },
                Requirements = builder.Items.OrderBy(r => r.Category).ThenBy(r => r.Name, StringComparer.Ordinal).ToArray()
            };
            report.BuildWorkloadPermissions();
            return report;
        }

        // Imports that honour UserGroupsFilter.
        private static readonly string[] UserScopedWorkloads =
        {
            nameof(ImportTaskSettings.GraphUsersMetadata), nameof(ImportTaskSettings.GraphUsageReports),
            nameof(ImportTaskSettings.GraphCopilotUsageReports), nameof(ImportTaskSettings.GraphTeams),
            nameof(ImportTaskSettings.Calls), nameof(ImportTaskSettings.SentEmails), nameof(ImportTaskSettings.ActivityLog),
            nameof(ImportTaskSettings.Copilot), nameof(ImportTaskSettings.ImportPowerPlatform), nameof(ImportTaskSettings.ImportDlp),
            nameof(ImportTaskSettings.WebTraffic), nameof(ImportTaskSettings.CopilotInteractionHistory)
        };

        private const string GroupScopePermissionGuidance =
            "For a group filter, grant the runtime app Group.ReadBasic.All to look up groups and GroupMember.ReadBasic.All to read their direct members. "
            + "An existing GroupMember.Read.All, Group.Read.All or Directory.Read.All grant covers both group reads instead. "
            + "Member account details also need User.Read.All (already required by interaction history) or Directory.Read.All. Add Member.Read.Hidden only for groups with hidden membership.";

        private static void AddUserScopeFilterCheck(Builder b)
        {
            b.Workload = "All selected user-based imports";
            b.Check("user-scope-filter", new[] { PrerequisiteOwner.SolutionOperator, PrerequisiteOwner.EntraAdmin }, "Optional user-group import filter (UserGroupsFilter)", "Solution administrator + Entra consent administrator",
                "Runtime setting UserGroupsFilter; members of the named Entra groups",
                "UserGroupsFilter optionally limits the user-based imports to the members of named Entra groups. The installer does not set it. It limits what the imports process and store; it is not a security boundary and narrows no permission.",
                GroupScopePermissionGuidance + " The scope is refreshed hourly, and the last scope that resolved is kept if a refresh fails. Until the filter has resolved once, the imports run unfiltered and log an error, except Copilot interaction history, which then reads nobody. A filter that matches no group imports nobody. A leadership group set in the portal is read the same way, with the same permissions.",
                ProjectReference, stage: PrerequisiteStage.BeforeAndAfter, status: PrerequisiteStatus.Optional);
        }

        private static IReadOnlyList<OptionalAzureComponent> SelectedOptionalComponents(SolutionInstallConfig config, ImportTaskSettings settings)
        {
            var components = new List<OptionalAzureComponent>();
            if (config.CognitiveServicesEnabled)
                components.Add(new OptionalAzureComponent
                {
                    Id = "language", Name = "Azure AI Language / Text Analytics", CanRemoveWithoutChangingImports = true,
                    FunctionalityLost = "Azure Language sentiment scoring, detected language and key phrases where used, including sent-email sentiment and Copilot interaction-history prompt analysis. Base import records/statistics can still be collected without those extra scores.",
                    HowToRemove = "Turn off Language / Text Analytics provisioning on Azure AI. The next deployment clears the runtime CognitiveEndpoint and CognitiveKey settings, which stops the scoring, but it does not delete the Language resource; its owner retires that separately."
                        + (settings.SentEmails ? " Sent email then needs only Mail.ReadBasic.All, because message bodies are no longer read." : "")
                });
            if (config.ServiceBusEnabled)
                components.Add(new OptionalAzureComponent
                {
                    Id = "service-bus", Name = "Azure Service Bus", CanRemoveWithoutChangingImports = !settings.Calls,
                    FunctionalityLost = settings.Calls
                        ? "Teams call-record notification buffering and call-record ingestion. Teams usage reports and Teams deep analytics are separate imports and do not require Service Bus."
                        : "No loss for the currently selected imports: Teams call-record import is off. Teams usage reports and Teams deep analytics do not require Service Bus. Call-record features would need both Calls and Service Bus enabled later.",
                    HowToRemove = settings.Calls
                        ? "First deselect Teams calls / call-records import on Workloads, accepting loss of call-record analytics; then disable Service Bus on Database & storage. Leaving Calls selected without Service Bus is not a working smaller deployment."
                        : "Teams calls import is not selected. Disable Service Bus on Database & storage if no other externally managed component uses the namespace."
                });
            if (config.FoundryPromptEnabled)
                components.Add(new OptionalAzureComponent
                {
                    Id = "openai", Name = "Azure OpenAI account and model deployment",
                    CanRemoveWithoutChangingImports = !(config.ConversationContent?.SummariesEnabled == true && config.ConversationContent.UsesSharedModel),
                    FunctionalityLost = "The selected prompt-categorisation and response-summary features that use this shared model. Raw Copilot audit and interaction-history collection do not require it. Provisioning alone does not turn either feature on.",
                    HowToRemove = "Disable the functions that use it, or select an approved separate summary model on Conversation content, before turning off the shared Azure OpenAI resource on Azure AI. If categorisation is enabled in the portal, disable it or configure an approved alternative backend before removing an existing deployment."
                });
            return components;
        }

        private static void AddSharedRequirements(Builder b, SolutionInstallConfig config)
        {
            b.Add("app-registration", PrerequisiteCategory.AppRegistration, "Runtime Entra app registration", "Entra ID - application registration and credential",
                "Runtime app, separate from deployment app",
                "The importer and portal authenticate to Microsoft 365 as this application. The installer uses its client-secret credential for runtime Azure RBAC fallback; this is not DefaultAzureCredential.",
                "Create the app and its supported credential. Add the portal's HTTPS Web redirect URIs and enable ID tokens, because portal sign-in uses the code id_token response type. Grant only the selected API permissions, with tenant admin consent; Azure Owner does not imply API consent. Consent to Microsoft Graph application permissions needs a Privileged Role Administrator (or Global Administrator); a Cloud Application, Application or AI Administrator can consent to delegated permissions and to other APIs' application permissions. The runtime app itself needs no Entra administrator directory role.",
                "https://learn.microsoft.com/entra/identity/enterprise-apps/grant-admin-consent",
                "App-registration owner prepares the deployment/runtime applications and credentials; Entra consent administrator approves API access. The installer consumes those details; it does not create the registrations.");
            b.Add("app-portal-roles", PrerequisiteCategory.AppRegistration, "Portal.Administration / Portal.SeePII / Portal.ConversationContent", "Portal users and groups - app roles", "Runtime enterprise application",
                "Portal administration, access to identifiable-person analytics and access to Copilot conversation content are independent permissions; none implies another.",
                "Define and assign the documented app roles to approved users/groups. Assign Administration to operators and SeePII only to authorised analysts. General aggregates do not require SeePII, but the Copilot prompt phrase and language rankings do. Assign ConversationContent only to the people approved to read Copilot prompts, responses and summaries; names also need SeePII. Keep EnforcePortalRoles on (the default): setting it to false grants every signed-in user all three, conversation text and names included. Do not substitute Entra Global Administrator for portal access.", ProjectReference,
                "App-registration / enterprise-application owner defines the portal app roles and assigns approved users/groups. Azure resource provisioning does not make these user-access decisions.");
            var production = config.EnvironmentType == Models.EnvironmentTypeEnum.Production;
            b.Resource("app-service", "Windows App Service plan + web app", "Portal and both continuous WebJobs",
                (production ? "This installer requests Basic B2 for Production. " : "This installer requests Basic B1 for Testing. ")
                + "Always On must be enabled. Share the solution host across workloads; validate production sizing.");
            b.Resource("sql", "Azure SQL logical server + analytics database", "Shared analytics store",
                (production || config.NetworkConfig?.Enabled == true ? "This installer requests S2. " : "This installer requests Basic for Testing without VNet. ")
                + "Existing resources may retain their tier. Size for data volume and retention, not user count alone; the testing tier is not a 200,000-user production sizing recommendation.");
            b.Resource("storage", "Storage account - Blob and Table services", "Runtime state, checkpoints and delegated tokens", "Keep both endpoints reachable. Table access is separate from Blob access; Redis is not used.");
            b.Resource("insights", "Application Insights + Log Analytics workspace", "Importer/portal diagnostics and page telemetry", "The current installer provisions these for every installation, not only page-traffic workloads.");
            b.Resource("vault", "Azure Key Vault", "Runtime credential/certificate bootstrap", "Current installer always provisions the vault and appsecret; review the supported secret/certificate lifecycle.");

            b.Access("reader", "Reader", "Runtime app - Azure RBAC", "Deployment resource group",
                "Current installer grants control-plane Reader across the deployment group, including Application Insights discovery.",
                "No Contributor/Owner needed by the runtime. If maintaining resources manually, evaluate resource-scoped read/query access; running this installer still adds its resource-group Reader assignment.");
            b.Access("blob", "Storage Blob Data Contributor", "Runtime app - Azure RBAC", "Solution storage account",
                "Blob checkpoint/tracing writes and fallback when shared-key credentials are refused.",
                "The installer assigns this role on the solution storage account only. An assignment of it on the whole resource group, from an earlier installer, is reported during deployment and can be removed.");
            b.Access("table", "Storage Table Data Contributor", "Runtime app - Azure RBAC", "Solution storage account",
                "Durable AnalyticsState reads/writes; required for delegated connections and RBAC fallback when keys are disabled, invalid or rotated.",
                "The installer assigns this role on the solution storage account only. Blob roles do not grant Table access; keep the Table endpoint reachable.");
            b.Access("vault-runtime", "Key Vault Secrets User + Key Vault Certificate User", "Runtime app AND App Service managed identity",
                "Solution Key Vault only",
                "The installer grants runtime secret Get/List and certificate Get, and managed-identity secret/certificate Get. RBAC vaults use these built-in roles; access-policy vaults use the corresponding permissions.",
                "Keep vault reads separate from management roles. Certificate private-key retrieval also needs secret access. Grant no vault-write access to these runtime identities.");
            if (config.SqlAuthMode == SqlServerAuthMode.EntraId)
                b.Add("sql-runtime", PrerequisiteCategory.RuntimeAccess, "db_datareader + db_datawriter + conversation_content_service + EXECUTE + " +
                    SqlContainedUserScript.AppServiceDdlGrants,
                    "App Service system-assigned managed identity - SQL contained user", "Analytics database only",
                    "In Entra mode the portal and hosted WebJobs need DDL only in dbo for their staging tables. The installer grants the scoped permissions before it removes any direct db_ddladmin membership on the verified identity. conversation_content_service allows governed conversation operations and is created when missing. Azure RBAC does not grant SQL data access.",
                    "Keep the installer database owner separate. When upgrading by hand, confirm the contained user's identity and grant the scoped permissions before removing its direct db_ddladmin membership. Use Test Configuration with the detected SQL target to check direct grants. Existing SQL authentication is detected, not converted.",
                    "https://learn.microsoft.com/azure/azure-sql/database/authentication-aad-overview");
            else
                b.Check("sql-login", new[] { PrerequisiteOwner.DatabaseOwner }, "SQL-login access (legacy mode)", "SQL administrator", "Analytics database connection",
                    "The selected SQL-login path uses the configured SQL administrator credential for the deployed connection. This is broader than a least-privilege application login.",
                    "Prefer the supported Entra mode for new deployments. Do not assume changing this selection converts an existing server; the installer detects its real authentication mode. Agree database-access and credential handling with the DBA.", ProjectReference);
            if (config.SqlAuthMode == SqlServerAuthMode.EntraId && config.SQLEntraDatabaseUsers?.Any() == true)
                b.Add("sql-additional-users", PrerequisiteCategory.RuntimeAccess, "db_owner (additional database users)",
                    "Configured Entra users/groups - SQL contained users", "Analytics database only",
                    "Additional database users are selected. The current installer grants db_owner, not read-only access, to each configured principal. Direct SQL access bypasses portal PII restrictions, and db_owner can also read Copilot conversation content when it is kept.",
                    "Have the DBA approve these broad grants separately, or use a manually managed read-only alternative if sufficient. Provide principal object IDs out of band to avoid extra directory-resolution grants; do not replace the server Entra administrator.", ProjectReference,
                    owners: new[] { PrerequisiteOwner.Installer, PrerequisiteOwner.DatabaseOwner });

            b.Add("deploy-azure", PrerequisiteCategory.DeploymentAccess, "Contributor + Role Based Access Control Administrator (or equivalent)",
                "Deployment app - Azure control plane", "Dedicated deployment resource group",
                "Provision/update resources and assign roles. Contributor alone excludes Microsoft.Authorization/roleAssignments/write; Role Based Access Control Administrator, User Access Administrator or Owner adds it. Owner is an alternative to the pair, not a runtime requirement.",
                "An Azure administrator can pre-create the resource group and register the required providers, then delegate these rights at that group. Creating the group/registering providers needs separate subscription-level rights. Review role-assignment conditions/deny policies and any existing shared resources outside the group.",
                RbacReference);
            b.Add("deploy-vault", PrerequisiteCategory.DeploymentAccess, "Key Vault Secrets Officer + Key Vault Certificate User",
                "Deployment app - vault data plane", "Solution Key Vault only",
                "The installer reads/writes the runtime secret; on an RBAC vault its policy-mapping tasks assign these roles. Access-policy vaults use equivalent Get/List/Set/Delete/Recover/Backup/Restore and certificate Get permissions.",
                "Allow vault-scoped role assignment or access-policy updates plus the documented data-plane access. An Azure management role by itself does not read or write secrets.", RbacReference);
            b.Add("deploy-sql", PrerequisiteCategory.DeploymentAccess, "Database owner for schema/configuration tasks",
                "Deployment app / SQL deployment identity", "Analytics database only",
                "Migrations and configuration registration create/alter schema. Entra installs use the deployment app as the default server Entra administrator, or bootstrap it as a contained db_owner on an existing server.",
                "Have the DBA approve the selected authentication path and grant database deployment access. Do not replace an existing server's Entra administrator just to grant a person access. Directory Readers on the SQL server identity is only a fallback when SQL must resolve principals by name, not a blanket prerequisite.",
                                ProjectReference, owners: new[] { PrerequisiteOwner.DatabaseOwner });
        }

        private static void AddSelectedInfrastructure(Builder b, SolutionInstallConfig config, ImportTaskSettings settings)
        {
            b.Workload = "Selected infrastructure options";
            if (settings.Calls || config.ServiceBusEnabled)
            {
                // Calls without Service Bus cannot work, so the missing namespace is a blocker for the operator, not an installer task.
                var callsWithoutServiceBus = settings.Calls && !config.ServiceBusEnabled;
                b.Resource("service-bus", "Azure Service Bus namespace + graphcalls queue", "Teams call-record notification buffer",
                    config.ServiceBusEnabled
                        ? "Selected in Database & storage. Required by Calls; otherwise optional and removable. Register Microsoft.ServiceBus; VNet/private endpoints require Premium."
                        : "Required by the selected Calls workload, but Service Bus is disabled. Enable it before deployment. Register Microsoft.ServiceBus; private endpoints require Premium.",
                    config.ServiceBusEnabled ? null : "Not currently scheduled: the operator must enable Service Bus first. The installer then creates or reuses the namespace/queue; it will not do so while this option is off.",
                    callsWithoutServiceBus ? new[] { PrerequisiteOwner.SolutionOperator } : null,
                    callsWithoutServiceBus ? PrerequisiteStage.BeforeDeployment : (PrerequisiteStage?)null,
                    callsWithoutServiceBus ? PrerequisiteStatus.Blocker : (PrerequisiteStatus?)null);
                b.Access("service-bus", "Azure Service Bus Data Owner", "Runtime app - Azure RBAC", "Teams calls queue (graphcalls) only",
                    "Webhook sends, importer receives, and the portal Health page reads the queue's message counts, which needs the Manage right that only Data Owner carries.",
                    (config.ServiceBusEnabled ? "" : "Not assigned while Service Bus provisioning is off. ")
                    + "The installer assigns Data Owner on the graphcalls queue only, not on the namespace or resource group. Data Sender + Data Receiver alone would break the Health page's queue check.");
            }
            if (config.CognitiveServicesEnabled)
            {
                b.Resource("language", "Azure AI Language (Text Analytics)", "Optional sentiment and key-phrase enrichment",
                    "Selected in Azure AI; not a prerequisite for raw audit, usage reports or page-hit ingestion. Register Microsoft.CognitiveServices. Adds billable calls; disable if unnecessary.");
                b.Access("language", "Cognitive Services User", "Runtime app - Azure RBAC", "Language resource only",
                    "Language data-plane fallback when local-key authentication is unavailable.",
                    "The installer assigns this role on the Language resource only, not on the resource group.");
            }
            if (config.FoundryPromptEnabled)
            {
                b.Resource("openai", "Shared Azure OpenAI account + model deployment", "Optional prompt categorisation and response summaries",
                    "Configure once on Azure AI, with independent function switches. Register Microsoft.CognitiveServices; requires model availability, supported deployment type, region and quota. Both functions share the deployment's quota and capacity. Provisioning alone enables neither categorisation processing nor summary capture; categorisation also needs its portal opt-in.");
                b.Access("openai", "Cognitive Services OpenAI User", "Runtime app - Azure RBAC", "OpenAI resource only",
                    "Inference using the runtime service principal when no API key is configured.",
                    "The installer assigns this role on the OpenAI resource only. No resource-management role is needed for inference.");
            }
            if (settings.GraphUsageReports)
            {
                b.Resource("automation", "Azure Automation account + maintenance runbooks", "Current usage-report deployment path",
                    "Provisioned when Microsoft 365 usage reports are selected; not for Copilot-only usage reports. Requires Microsoft.Automation provider.");
                if (config.SqlAuthMode == SqlServerAuthMode.EntraId)
                    b.Add("automation-sql", PrerequisiteCategory.RuntimeAccess, "db_owner (maintenance runbooks)",
                        "Automation account managed identity - SQL contained user", "Analytics database only",
                        "The current maintenance runbooks run index maintenance and schema/profiling work.",
                        "Approve this separate identity explicitly; it is not the runtime Microsoft 365 app. The App Service identity's narrower SQL roles do not cover the maintenance tasks.", ProjectReference,
                        owners: new[] { PrerequisiteOwner.Installer, PrerequisiteOwner.DatabaseOwner });
            }
            if (config.HealthMonitoring?.Enabled == true)
                b.Resource("health", "Azure Monitor alert rules and action group", "Selected health monitoring",
                    "Selected in Hosting & services. Up to seven billable default alert rules plus an action group; approve notification routing out of band. Disabling alerts does not remove basic telemetry.");
            if (config.NetworkConfig?.Enabled == true)
            {
                b.Resource("private-network", "VNet, integration subnet and private endpoints", "Selected private networking",
                    "Requires Microsoft.Network; SQL, web app/SCM, Blob, Table and Key Vault endpoints, plus endpoints for enabled optional services. Keep a separate delegated App Service integration subnet.",
                    owners: new[] { PrerequisiteOwner.Installer, PrerequisiteOwner.NetworkOwner });
                b.Resource("private-dns", "Private DNS and resolution paths", "Selected private networking",
                    config.NetworkConfig.DeployDnsZones
                        ? "Installer-managed zone links for selected services. Check existing shared zones and ownership before changing DNS."
                        : "Private DNS creation is disabled. The network owner must provide equivalent records/forwarding, including Blob, Table and SCM resolution.",
                    config.NetworkConfig.DeployDnsZones ? null : "Network owner supplies DNS; automatic private DNS creation is not selected.",
                    config.NetworkConfig.DeployDnsZones
                        ? new[] { PrerequisiteOwner.Installer, PrerequisiteOwner.NetworkOwner }
                        : new[] { PrerequisiteOwner.NetworkOwner },
                    config.NetworkConfig.DeployDnsZones ? PrerequisiteStage.DuringDeployment : PrerequisiteStage.BeforeDeployment);
                b.Check("private-reachability", new[] { PrerequisiteOwner.NetworkOwner }, "Private-network reachability review", "Network administrator", "Installer host, App Service and Automation",
                    "Private endpoints require working DNS and a connected deployment host. Public-network settings do not automatically privatise Application Insights or Log Analytics.",
                    "Provide VPN/peering or an in-network installer host, configure App Service integration, and review Azure Monitor Private Link Scope separately if required. Public Graph callbacks/browser tracking still need an approved reachable route; do not assume private-only hosting works for Calls or page tracking.", ProjectReference);
                if (settings.GraphUsageReports && (!config.NetworkConfig.AllowPublicAccess
                    || !string.IsNullOrWhiteSpace(config.NetworkConfig.HybridWorkerVmResourceId)))
                    b.Resource("hybrid-worker", "Connected Windows Hybrid Runbook Worker VM", "Automation with private data services",
                        string.IsNullOrWhiteSpace(config.NetworkConfig.HybridWorkerVmResourceId)
                            ? "No worker selected. For private-only data services, supply an existing connected VM; the installer registers the worker but does not create that VM."
                            : "An existing worker VM is selected. Approve extension/VM rights at its own scope, managed identity, DNS and access to SQL/private endpoints.",
                        "Azure/network owner supplies an existing connected VM. The installer registers its worker group/extension; it does not create the VM.",
                        new[] { PrerequisiteOwner.AzureOwner, PrerequisiteOwner.NetworkOwner }, PrerequisiteStage.BeforeDeployment);
            }
            if (settings.ActivityLog || settings.WebTraffic)
                b.Add("deploy-sharepoint", PrerequisiteCategory.DeploymentAccess, "SharePoint administrator + target site-collection administrator",
                    "Interactive SharePoint deployment user, not runtime app", "Tenant app catalog and selected sites",
                    "The current SharePoint deployment path is available for selected audit/page-traffic workloads. Raw audit-feed reads do not themselves need site script deployment.",
                    "Use the built-in SharePoint Online Management Shell sign-in app if permitted. The supported custom public-client setup uses the http://localhost redirect and SharePoint delegated AllSites.FullControl with consent. This is the interactive deployment user's app, not a runtime Graph application grant; confirm tenant policy and remove deployment-only access when no longer needed.", ProjectReference,
                    owners: new[] { PrerequisiteOwner.SharePointAdmin });
        }

        private static void AddPlatformChecks(Builder b, SolutionInstallConfig config, ImportTaskSettings settings)
        {
            b.Workload = "Shared solution / selected services";
            var privateNetwork = config.NetworkConfig?.Enabled == true;
            var privateOnly = privateNetwork && !config.NetworkConfig.AllowPublicAccess;
            b.Check("installer-https", new[] { PrerequisiteOwner.NetworkOwner }, "Installer outbound HTTPS and deployment endpoint", "Network / proxy owner",
                "Installer host -> login.microsoftonline.com, management.azure.com and {web-app}.scm.azurewebsites.net / TCP 443",
                "The installer obtains Entra tokens, manages Azure resources and uploads release ZIPs to the App Service SCM (Kudu) endpoint. Successful portal browsing alone does not prove that the installer can deploy.",
                "Before the run, allow these HTTPS destinations through the host firewall/proxy. Resolve the SCM host from the installer machine and confirm its TLS connection and publishing access. With private App Service access, the installer must be connected to the VNet and resolve both the web-app and SCM names privately. The proxy setting in the installer applies to deployment requests; it does not configure the deployed web app's outbound network.",
                "https://learn.microsoft.com/azure/app-service/deploy-zip");
            if (config.DownloadLatestStable)
                b.Check("release-download", new[] { PrerequisiteOwner.NetworkOwner }, "Stable release download access", "Network / proxy owner",
                    "Installer host -> api.github.com, github.com and release asset redirect hosts / TCP 443",
                    "Latest stable release is selected, so the installer reads GitHub release metadata and follows the download URLs for the release ZIPs.",
                    "Allow the public repository's GitHub API and release downloads, including the asset host reached by redirects (commonly release-assets.githubusercontent.com). Verify an actual ZIP download from the installer machine, not just github.com home-page access. If that path is not approved, download the release through an approved process and choose local packages in Release & packages.",
                    ProjectReference);

            var sqlNetwork = privateOnly
                ? "The SQL name must resolve to the private endpoint from the installer, App Service and any Hybrid Worker. Do not enable a public SQL firewall exception as a substitute for private routing."
                : "Confirm that SQL firewall rules admit the installer host and the runtime host's applicable outbound addresses; those addresses are supplied separately, not exported here.";
            b.Check("sql-network", new[] { PrerequisiteOwner.NetworkOwner, PrerequisiteOwner.DatabaseOwner }, "SQL connection path and connection policy", "Network owner + database owner",
                "Installer, App Service and selected Automation execution host -> {sql-server}.database.windows.net / TCP 1433 initially",
                "Schema upgrades, imports and portal queries all open database connections. SQL authentication cannot work if DNS, routing or the SQL firewall blocks the connection.",
                sqlNetwork + " Check the server's connection policy. Under the Default policy, connections from inside Azure use Redirect, which for TDS 7.4 or later clients needs TCP 1433 plus 11000-11999 to the region's Sql.{region} service tag; connections from outside Azure use Proxy on TCP 1433. Through a private endpoint the Default policy uses Proxy on TCP 1433, but an explicit Redirect policy needs TCP 1433-65535. Prove an authenticated database connection from each execution location before scheduling deployment.",
                "https://learn.microsoft.com/azure/azure-sql/database/connectivity-connection-policy");
            b.Check("storage-network", new[] { PrerequisiteOwner.NetworkOwner }, "Blob and Table data endpoints", "Network / storage owner",
                "App Service and importer -> {storage-account}.blob.core.windows.net and {storage-account}.table.core.windows.net / TCP 443",
                "Blob data and Table state use separate service endpoints. A working Blob connection does not prove that delta tokens, checkpoints or delegated connections can use Table storage.",
                (privateNetwork
                    ? "Provide both Blob and Table private endpoints and private DNS; check resolution from App Service, not only the administrator's workstation. "
                    : "Confirm both services permit the runtime network path under the storage firewall settings. ")
                + "Prove read/write access to the solution's Blob containers and AnalyticsState table with the configured runtime identity. An Azure management-plane Reader assignment is not that data-access test.",
                "https://learn.microsoft.com/azure/storage/common/storage-private-endpoints");
            b.Check("vault-network", new[] { PrerequisiteOwner.NetworkOwner }, "Key Vault secret and certificate endpoint", "Network / Key Vault owner",
                "Installer and App Service -> {key-vault}.vault.azure.net / TCP 443",
                "The installer writes the runtime secret; the deployed application reads the configured secret/certificate using the documented vault identities.",
                (privateOnly
                    ? "Run the installer on a connected private-network host and verify the vault name resolves privately. "
                    : "Confirm the vault firewall admits the installer and App Service paths; access to management.azure.com does not prove data-plane vault access. ")
                + "Verify a permitted secret operation as each relevant identity. DNS/firewall access and Key Vault data permissions must both work; do not broaden roles to troubleshoot a blocked route.",
                "https://learn.microsoft.com/azure/key-vault/general/network-security");
            b.Check("monitor-network", new[] { PrerequisiteOwner.NetworkOwner }, "Application Insights query and telemetry endpoints", "Network / monitoring owner",
                "App Service -> api.applicationinsights.io and the configured Application Insights ingestion endpoint / TCP 443",
                "The importer/portal query Application Insights and send diagnostics. The ingestion host comes from the resource connection string and can be regional; it is not the query API host.",
                "Permit HTTPS to api.applicationinsights.io and the exact IngestionEndpoint selected for the resource. Use the current Azure Monitor endpoint/service-tag guidance rather than a copied IP list. "
                + (settings.WebTraffic ? "Tracked SharePoint browsers must also reach the telemetry endpoint and portal over HTTPS. " : "")
                + "The installer leaves Application Insights and Log Analytics public even in private-only mode. If policy requires them private, have the monitoring/network owner design and configure Azure Monitor Private Link Scope separately.",
                "https://learn.microsoft.com/azure/azure-monitor/fundamentals/azure-monitor-network-access");

            if (config.AllowTelemetry)
                b.Check("usage-reporting", new[] { PrerequisiteOwner.NetworkOwner }, "Optional anonymous usage reporting", "Network / service owner",
                    "Office 365 importer -> configured StatsApiUrl / TCP 443",
                    "The importer signs anonymous reports with its own key, protected by the existing runtime credential in AnalyticsState. No extra Entra consent or role is needed.",
                    "Allow outbound HTTPS and preserve the TelemetrySigning partition across redeployments, or disable anonymous usage reporting in Review & deploy and redeploy. Losing the key starts a new anonymous ID. A failed upload does not stop imports.",
                    ProjectReference);

            var apiHosts = new List<string> { "login.microsoftonline.com (token acquisition)" };
            if (b.Items.Any(r => r.Category == PrerequisiteCategory.ApplicationPermissions && r.Identity == Graph)
                || settings.GraphTeams || settings.CopilotCostManagement)
                apiHosts.Add("graph.microsoft.com (selected Microsoft Graph reads)");
            if (settings.UsesActivityApi) apiHosts.Add("manage.office.com (selected Office 365 Management Activity feeds)");
            if (settings.GraphUsageReports || settings.GraphCopilotUsageReports)
                apiHosts.Add("the pre-authenticated CSV download host returned by Graph usage reports (commonly reports.office.com)");
            if (settings.CopilotStudioCredits) apiHosts.Add("api.powerplatform.com (Copilot Studio billing)");
            if (settings.AzureCostManagement) apiHosts.Add("management.azure.com (Azure Cost Management)");
            b.Check("runtime-api-network", new[] { PrerequisiteOwner.NetworkOwner }, "Selected Microsoft 365 / billing API egress", "Network / proxy owner",
                "App Service / WebJobs -> selected public-cloud API hosts / TCP 443",
                "The background importers make outbound API requests independently of the desktop installer. A successful installer sign-in does not test their egress path.",
                "Allow: " + string.Join("; ", apiHosts) + ". Resolve and test these from the App Service execution environment. "
                + "Private endpoints for SQL/Storage/Key Vault do not provide private routing to Microsoft Graph or these billing/audit APIs. A corporate proxy or TLS inspection rule must support the actual token and API requests, including selected report download redirects.",
                ProjectReference);
            if (settings.Calls)
                b.Check("calls-network", new[] { PrerequisiteOwner.NetworkOwner, PrerequisiteOwner.TeamsAdmin }, "Calls queue transport and inbound Graph validation", "Network / Teams owner",
                    "App Service webhook + importer -> {service-bus}.servicebus.windows.net / TCP 5671 and HTTPS 443",
                    "The current ServiceBusClient uses the SDK's default AMQP/TLS transport, not AMQP-over-WebSockets. Graph also sends inbound HTTPS validation and call notifications to the portal webhook.",
                    "Allow outbound AMQP/TLS TCP 5671 to the namespace plus HTTPS for token/SDK operations; opening only TCP 443 is not sufficient for this build's queue transport. Keep the approved webhook URL reachable by Microsoft Graph over HTTPS without an interactive sign-in challenge. For private Service Bus, use Premium and prove the namespace resolves to its private endpoint from App Service. Validate the subscription and an end-to-end notification after deployment.",
                    "https://learn.microsoft.com/azure/service-bus-messaging/service-bus-faq");
            if (config.CognitiveServicesEnabled || config.FoundryPromptEnabled)
            {
                var aiHosts = new List<string>();
                if (config.CognitiveServicesEnabled) aiHosts.Add("{language-account}.cognitiveservices.azure.com (Language)");
                if (config.FoundryPromptEnabled) aiHosts.Add("{openai-account}.openai.azure.com (OpenAI)");
                b.Check("ai-network", new[] { PrerequisiteOwner.NetworkOwner }, "Selected Azure AI data endpoints", "Network / Azure AI owner",
                    "App Service / importer -> selected AI resource endpoints / TCP 443",
                    "AI resource provisioning is an ARM operation; Language enrichment and OpenAI categorisation/response summaries use their respective data endpoints.",
                    "For the selected services, permit HTTPS to " + string.Join("; ", aiHosts) + ". "
                    + (privateNetwork ? "Resolve the selected resource's private DNS name from App Service and route through its private endpoint. " : "Confirm its public-network/firewall settings permit the runtime path. ")
                    + "Before enabling AI processing, verify the resource endpoint and inference/data-plane identity together. Merely creating the resource does not enable every AI processing option.",
                    ProjectReference);
            }

            var providers = AzureResourceProviderPreflight.RequiredProviders(config);
            b.Check("provider-registration", new[] { PrerequisiteOwner.AzureOwner }, "Subscription resource-provider registration", "Azure subscription owner",
                "Target Azure subscription",
                "Azure must have the namespaces for the selected resource types registered. Resource-group Contributor access does not automatically authorise subscription-wide registration.",
                "Test Configuration and deployment both read registrationState for: " + string.Join(", ", providers) + ". "
                + "Microsoft.Network is required for private-endpoint and DNS discovery even when VNet deployment is disabled. "
                + "Deployment stops before resource changes for a confirmed unregistered or unregistering provider. Registering warns but does not block because registration completes per region. "
                + "If status cannot be read, the installer warns and continues; this is not confirmation of registration. "
                + "Use Subscription > Resource providers, or az provider show --namespace {namespace} --subscription {subscription-id}. Only if needed, an administrator with subscription-scope register/action permission registers that namespace. The installer never registers providers automatically and does not need permanent subscription Owner just for this check.",
                "https://learn.microsoft.com/azure/azure-resource-manager/management/resource-providers-and-types");
            b.Check("policy-compatibility", new[] { PrerequisiteOwner.AzureOwner }, "Azure Policy checks for this deployment method", "Azure policy / subscription owner",
                "Target subscription, resource group and any shared network resources",
                "A role grant does not override Azure Policy denies. The installer can reuse resources, but cannot bypass a policy that prohibits a requested setting.",
                "Before deployment, check the selected resource types, allowed locations/SKUs, required tags and role-assignment conditions. "
                + (privateOnly ? "The selected data services disable public access, but Application Insights/Log Analytics remain public unless AMPLS is configured separately. " : "Public service access is selected; confirm that the relevant publicNetworkAccess settings are permitted. ")
                + "The Windows App Service needs Always On. Content is deployed through the SCM (Kudu) site with the deployment app's Microsoft Entra token, so the installer works when SCM basic publishing is forbidden and never turns it back on; it falls back to SCM basic publishing credentials only when Kudu refuses the token and basic publishing is still allowed. FTP publishing is disabled. "
                + "Confirm that the chosen Key Vault RBAC/access-policy model and the required runtime role assignments are allowed. Application Insights must keep local authentication enabled. "
                + "The installer reads the storage account keys"
                + (config.ServiceBusEnabled ? " and creates a Send/Listen shared access rule on the Service Bus namespace and reads its keys" : "")
                + ", so policy must allow those key operations; at runtime, Table and Blob access fall back to RBAC when shared-key access is disabled. Resolve any incompatible policy through its owner before the run; do not request blanket policy exemptions.",
                "https://learn.microsoft.com/azure/governance/policy/overview");
            var production = config.EnvironmentType == Models.EnvironmentTypeEnum.Production;
            b.Check("capacity-approval", new[] { PrerequisiteOwner.AzureOwner }, "Requested SKUs, regional availability and spending approval", "Azure subscription / service owner",
                "Chosen deployment region and subscription; actual names supplied separately",
                "Permission to deploy is not a reservation of compute, database or AI capacity, and it does not approve ongoing charges.",
                "For new resources this preset requests App Service " + (production ? "Basic B2" : "Basic B1")
                + " and Azure SQL " + (production || privateNetwork ? "S2" : "Basic") + ". "
                + (config.ServiceBusEnabled || settings.Calls
                    ? privateNetwork
                        ? "Service Bus is requested as Premium for private endpoints; an existing non-Premium namespace is not upgraded and keeps public access, with an error logged. "
                        : "A new Service Bus namespace is created without an explicit tier, so Azure's default applies (the installer log calls it basic); an existing namespace keeps its tier. "
                    : "")
                + (config.FoundryPromptEnabled ? "For OpenAI, check the selected model/version and deployment type are offered in the region and that the subscription has sufficient deployment/token-rate quota for the selected capacity. " : "")
                + "Check available App Service workers, SQL/server quota, any selected Service Bus/AI quota and approval for recurring storage/telemetry/alert costs. Existing resources may keep their tier. At a 200,000-user tenant, review expected ingest volume and retention with the service owner; these presets are not a performance guarantee.",
                "https://learn.microsoft.com/azure/azure-resource-manager/management/azure-subscription-service-limits");
            if (privateNetwork)
            {
                var zones = new List<string> { "privatelink.database.windows.net", "privatelink.azurewebsites.net", "privatelink.blob.core.windows.net", "privatelink.table.core.windows.net", "privatelink.vaultcore.azure.net" };
                if (config.ServiceBusEnabled || settings.Calls) zones.Add("privatelink.servicebus.windows.net");
                if (config.CognitiveServicesEnabled) zones.Add("privatelink.cognitiveservices.azure.com");
                if (config.FoundryPromptEnabled) zones.Add("privatelink.openai.azure.com");
                if (settings.GraphUsageReports) zones.Add("privatelink.azure-automation.net");
                b.Check("private-dns-routing", new[] { PrerequisiteOwner.NetworkOwner }, "Private DNS and routing acceptance checks", "Network / DNS owner",
                    "Installer host, App Service integration subnet and any Hybrid Worker",
                    "Private endpoint records must be visible from each execution network. A private endpoint in Azure is not proof that the installer or web app can use it.",
                    (config.NetworkConfig.DeployDnsZones ? "Installer-managed zone creation is selected. Verify the resulting links/records and any corporate DNS forwarding. " : "Automatic zone creation is off: the network owner supplies the zone records, links and forwarding. ")
                    + "Selected zone names: " + string.Join(", ", zones) + ". Resolve each resource FQDN from the installer host and the App Service console, and confirm the private IP and allowed route/port. Include separate web-app and SCM records, and both Blob and Table services. Verify VNet integration and NSG/UDR rules rather than assuming a private endpoint gives App Service outbound connectivity. For private Automation data access, use the connected Hybrid Worker described under Azure resources.",
                    "https://learn.microsoft.com/azure/private-link/private-endpoint-dns");
            }
        }

        /// <summary>Copilot conversation content is configured on the installer's Conversation content page
        /// and is only captured by the interaction-history import. Reads only the interaction-history selection, the
        /// two switches, shared-versus-separate model choice and the SQL authentication selection: never outputs the
        /// model's endpoint/deployment or retentions entered. Separate resources have their own network settings.
        /// The settings row names the config-file fields, never their values.
        /// The DBA rows are listed whatever the switches: every schema upgrade applies the migration, and the importer
        /// expires content already kept on every cycle. The approval, reader, settings and summary rows are listed only
        /// when something is captured.</summary>
        private static void AddConversationContent(Builder b, SolutionInstallConfig config, ImportTaskSettings settings)
        {
            var entra = config.SqlAuthMode == SqlServerAuthMode.EntraId;
            b.Workload = Shared;
            AddConversationContentDatabaseSteps(b, entra);
            var content = config.ConversationContent;
            if (!settings.CopilotInteractionHistory || content == null || !(content.FullCaptureEnabled || content.SummariesEnabled)) return;
            b.Workload = Catalogue.Single(w => w.Property == nameof(ImportTaskSettings.CopilotInteractionHistory)).Name;
            var kept = !content.SummariesEnabled ? "Full prompts and responses are"
                : content.FullCaptureEnabled ? "Full prompts and responses, and model-written response summaries, are" : "Model-written response summaries are";
            b.Check("conversation-content", new[] { PrerequisiteOwner.PrivacyOwner, PrerequisiteOwner.DatabaseOwner },
                "Approval to keep Copilot conversation content", "Privacy / data-protection owner + DBA",
                "Analytics database - conversation_content schema",
                kept + " kept in the analytics database for ConversationContentRetentionDays (default 30), for the people in the import's user scope. Approved readers do not supply a reason or case reference, and conversation reads do not create access-audit records. Searches can cover any retained period, with an optional app filter.",
                "Approve this in your data-protection impact assessment first: the installer applies the config file's switches but does not decide them. Size the database and its log for the text: about 1.3 GB per million interactions with both kinds kept, plus 256 bytes of sensitive search data per eligible new body before page overhead. It expires with the body. Give Portal.ConversationContent and the SQL reader role only to approved readers. dbo (the server's SQL and Microsoft Entra admins, and the solution's own login with SQL authentication) and members of db_owner, db_securityadmin and db_ddladmin can lift these controls, so enable Azure SQL auditing separately if access logging is required. Entra installs should scope the App Service's DDL to dbo; verify this on upgraded databases.",
                ProjectReference,
                "Privacy / data-protection owner approves before the switch is turned on; the DBA sizes the database. The installer writes the switches from its config file; it does not make this decision.");
            b.Add("sql-conversation-content-readers", PrerequisiteCategory.RuntimeAccess, "conversation_content_reader (+ conversation_content_auditor)",
                "Approved people or groups - SQL contained users", "Analytics database only",
                "Reading conversation content directly in SQL needs conversation_content_reader, which reads content only through the read procedures: direct SELECT on the content tables is denied, including to db_datareader. conversation_content_auditor reads historical access-audit records, not content. Portal readers need Portal.ConversationContent instead.",
                "Add approved readers to the role, for example ALTER ROLE conversation_content_reader ADD MEMBER [someone@contoso.com]; rather than db_owner. Entra groups work, except the group that is the server's Microsoft Entra administrator. The reader runs EXEC conversation_content.get_content_status; to confirm caller_is_reader = 1.",
                "https://learn.microsoft.com/sql/t-sql/statements/alter-role-transact-sql",
                "DBA, after deployment and approval. The schema upgrade creates these roles; the installer adds no one to them.",
                owners: new[] { PrerequisiteOwner.DatabaseOwner }, stage: PrerequisiteStage.AfterDeployment);
            AddConversationContentDatabaseSteps(b, entra);
            b.Check("conversation-content-settings", new[] { PrerequisiteOwner.PrivacyOwner, PrerequisiteOwner.SolutionOperator },
                "Conversation-content settings in the installer's config file",
                "Privacy / data-protection owner + solution administrator", "Installer config file -> App Service settings",
                "Use Configuration > Conversation content in the installer; the choices are saved in its config file. Review: ConversationContent.FullCaptureEnabled and ConversationContent.SummariesEnabled (the two switches); ConversationContent.RetentionDays (how long content is kept, default 30 days); ConversationContent.AuditRetentionDays (how long historical access-audit records are kept, default 365 days; 0 keeps them indefinitely); and ConversationContent.SummariesMaxPerCycle. Leave both ConversationContent.SummaryEndpoint and ConversationContent.SummaryDeployment blank to use the shared Azure OpenAI model configured on Infrastructure > Azure AI; enter both only for a separate model. Summaries and prompt categorisation can be enabled independently.",
                "Change these on the Conversation content page (or in the config file), not on the App Service. Each deployment writes them to the App Service as ConversationContentFullCaptureEnabled, ConversationContentSummariesEnabled, ConversationContentRetentionDays, ConversationContentAuditRetentionDays, ConversationContentSummariesMaxPerCycle, FoundryResponseSummaryEndpoint and FoundryResponseSummaryDeployment (clearing the last two when summaries are off), so a change made only on the App Service is undone at the next deployment. Three settings are App Service-only, and a deployment keeps them: ConversationContentExpiryBudgetSeconds and ConversationContentSummariesBudgetSeconds, the per-cycle time budgets, and FoundryResponseSummaryKey, the summary model's optional API key. If anyone needs to read the access audit, the DBA adds them to conversation_content_auditor; the installer adds no one to it.",
                ProjectReference,
                "Privacy / data-protection owner decides the values; the solution administrator keeps them in the config file. The installer writes them on each deployment. This report names the settings but never shows the values entered.");
            if (!content.SummariesEnabled) return;
            var sharedModel = content.UsesSharedModel;
            b.Resource("conversation-summaries", "Azure OpenAI model deployment for response summaries", "Optional Copilot response summaries",
                (sharedModel ? "Summaries use the shared resource and model configured on Azure AI, even when categorisation is off. Enable that shared resource first. "
                    : "A separate model is selected on Conversation content; the shared model is not used as a fallback for an incomplete override. ")
                + "The model must accept the importer's request: Chat Completions, api-version 2024-10-21, with temperature 0 and max_tokens 200. Most reasoning models (o-series, GPT-5) reject those parameters; the models the installer recommends, such as gpt-4.1-mini, accept them. Response text is sent to it, so use a resource your organisation controls, in an approved region, with your content-filter and data-handling policy. Check its token-rate quota and cost for up to ConversationContentSummariesMaxPerCycle responses a cycle (default 1,000), plus any categorisation calls sharing the deployment. Before switching summaries on, send one request of that shape with synthetic text from the App Service, signed in as summaries will be, and check that it returns a summary. A request rejected for its parameters is a failed call, like any other failure apart from a refusal: the importer tries to record a summary gap, and a response a recorded summary gap covers isn't retried, so fixing the model later doesn't summarise those responses. A refusal (the deployment's content filter, on the request or on the summary, or the model declining) isn't a failed call: the importer tries to store it as an outcome instead. A response is offered again only if the import reads it again, it has no stored summary row (a stored outcome, such as a refusal, counts as one) and no summary gap covers it.",
                sharedModel ? "The installer provisions the selected shared resource/model and connects summaries automatically. Azure AI owner approves the model, region, combined quota and cost."
                    : "Azure AI owner provides the separate resource and deployment and approves their quota and cost. The installer writes its endpoint/deployment settings but creates and changes nothing on this separate resource.",
                owners: sharedModel ? new[] { PrerequisiteOwner.Installer, PrerequisiteOwner.AzureOwner } : new[] { PrerequisiteOwner.AzureOwner },
                stage: sharedModel ? PrerequisiteStage.DuringDeployment : PrerequisiteStage.BeforeDeployment);
            b.Add("access-conversation-summaries", PrerequisiteCategory.RuntimeAccess, "Cognitive Services OpenAI User",
                "Runtime app - Azure RBAC", "Response-summary Azure OpenAI resource only",
                "Summary calls sign in as the runtime app with Microsoft Entra ID unless a working API key is set in the FoundryResponseSummaryKey app setting; if the key is refused or malformed, they fall back to the runtime app. Besides inference, this role can read the resource's settings and deployments and use its other data-plane features, such as assistants; it cannot read the resource's keys or create, change or delete deployments.",
                (sharedModel ? "The installer assigns this role on the selected shared Azure OpenAI resource, even with categorisation off. No manual summary-specific assignment is needed. "
                    : "Assign it on that resource only, unless the runtime app already holds it there. The installer assigns it on the shared Azure OpenAI resource when selected, not on a separate summary resource. ")
                + "Summaries don't use it while a working API key is set (by hand on the App Service; the installer never writes the key). No resource-management role is needed for inference.",
                OpenAIUserRoleReference,
                sharedModel ? "The installer assigns runtime access on the selected shared resource; the deployment identity needs role-assignment permission there."
                    : "Someone who can assign roles on that resource (Owner or Role Based Access Control Administrator). The installer makes no assignment on a separate summary resource.",
                owners: sharedModel ? new[] { PrerequisiteOwner.Installer } : new[] { PrerequisiteOwner.AzureOwner },
                stage: sharedModel ? PrerequisiteStage.DuringDeployment : PrerequisiteStage.BeforeDeployment);
            b.Check("conversation-summaries-network", new[] { PrerequisiteOwner.NetworkOwner, PrerequisiteOwner.AzureOwner },
                "Response-summary model endpoint", "Network / Azure AI owner",
                "App Service / importer -> {summary-account}.openai.azure.com or {summary-account}.cognitiveservices.azure.com / TCP 443",
                "The importer calls the summary deployment's data endpoint directly from the App Service.",
                (sharedModel ? "The shared resource follows the Azure AI and Networking selections; the installer manages its selected private endpoint and DNS records. "
                    : "Check the separate summary resource's own network settings, whatever the analytics network setting; the installer does not manage that resource's private endpoint or DNS. ")
                + "With public network access, its firewall must admit the App Service's outbound traffic. With private endpoints only, the App Service must resolve its name to the private endpoint, through privatelink.openai.azure.com (or privatelink.cognitiveservices.azure.com for a cognitiveservices.azure.com endpoint), and route to it. Test name resolution and TCP 443 from the App Service (for example with Kudu's nameresolver and tcpping), then the synthetic summary request.",
                "https://learn.microsoft.com/azure/private-link/private-endpoint-dns");
        }

        /// <summary>What the DBA does for the conversation_content schema: the upgrade needs CONTROL, and on a Microsoft Entra
        /// deployment a schema-only upgrade leaves the App Service identity out of conversation_content_service. The legacy
        /// SQL login connects as dbo, which the procedures accept. Never advises CONTROL for the runtime identity.
        /// The text must not depend on the capture switches: these rows are added for the shared infrastructure in every
        /// state, then again for the interaction-history workload when something is captured, and the builder merges the
        /// second add into the first only when its purpose is the same.</summary>
        private static void AddConversationContentDatabaseSteps(Builder b, bool entra)
        {
            b.Add("sql-conversation-content-upgrade", PrerequisiteCategory.DeploymentAccess, "CONTROL on the database for the conversation_content upgrade",
                "Identity that applies the schema upgrade - the installer's SQL deployment identity, or a DBA running the manual scripts", "Analytics database only",
                "Every schema upgrade applies the conversation content migrations, whether or not conversation content is switched on. 202612041500001_AddCopilotConversationContent creates a user without login, three roles and the conversation_content schema. 202612141500001_AddConversationThreads adds thread reads and historical audit columns. 202612161230001_SimplifyConversationReads replaces the three read procedures: it removes new access logging and the 92-day search cap, and adds an optional app filter without deleting content or historical audit records. 202612161500001_ExplainConversationAppMatches adds matching-message previews, the retained apps of each conversation and per-message app labels. Each of these four manual scripts runs conversation_content.validate_install, and the upgrade is recorded only when that passes. 202612181000001_BoundConversationCaptureGapStatus bounds the work of counting capture gaps. 202612181430001_PinConversationThreadPages adds nullable metadata and pins page continuations to the committed capture version, without a backfill or changes to the runtime roles, settings or retention. 202612221200001_WidenCopilotInteractionIds changes the interaction ID from int to bigint in the interaction, keyword, prompt classification and conversation content tables, and in the types and procedures that carry it, and the keyword rows' own ID, so that a very large tenant cannot run out of IDs. It keeps every row, ID, index, key and permission. Run the manual scripts as dbo or a member of db_owner; they refuse before changing anything without CONTROL on the database. Until the first migration is recorded the importer captures nothing; without the second, the Copilot conversations page says: This database has not been upgraded to the version that lists and searches conversations.",
                "Apply them as dbo or a db_owner member: the installer's deployment identity, or a DBA running each .manual.sql script outside a transaction, in migration-id order: 202612041500001_AddCopilotConversationContent.manual.sql, then 202612141500001_AddConversationThreads.manual.sql, then 202612161230001_SimplifyConversationReads.manual.sql, then 202612161500001_ExplainConversationAppMatches.manual.sql. Run any intervening migrations (including 202612180900001_AddTeamsScoredMessageCount.manual.sql) before 202612181000001_BoundConversationCaptureGapStatus.manual.sql, then 202612181430001_PinConversationThreadPages.manual.sql. Run the later migrations up to 202612190940001_CheckpointCopilotTurnRepair.manual.sql before 202612221200001_WidenCopilotInteractionIds.manual.sql. Each refuses, changing nothing, until its immediate predecessor is recorded. Pause portal reads and the Office 365 importer WebJob during the capture and read procedure upgrades, deploy the matching portal, then resume and restart any open conversation listings. These procedure and nullable-column changes don't rebuild tables, but active sessions can delay schema locks. 202612221200001_WidenCopilotInteractionIds does rebuild them: plan a maintenance window when there are millions of interactions, keep the importer WebJobs stopped until the matching version is deployed, and tell portal users that its Copilot pages can wait or fail meanwhile. Run 202612221200001_WidenCopilotInteractionIds.sizing.sql first: it changes nothing, and works out the time, transaction log and free space for this database (free space of about 1.2 times the largest of those tables, or up to 1.9 times if that is the captured conversation text). On Azure SQL the service tier limits how fast the log can be written: a million synthetic interactions took 15 minutes on S2 and 2.5 minutes on P2, so consider a higher tier for the length of the upgrade. The installer logs the same estimate before it stops anything, and stops there if the database is too full, if the account lacks CONTROL, or if a custom object such as a foreign key or a view depends on an ID that has to change; the message names it. It also stops there if Teams calls are imported and the upgrade could take more than 4 hours: the installer stops the site while it upgrades, and Microsoft Graph gives up on a call notification after 4 hours. In that case scale the database up, or run the manual scripts first with the importer WebJobs stopped and the App Service left running. Until it finishes, writes to the interaction tables are refused with error 51232. If a script stops, fix the cause and run it again; what it already created is kept. Re-running an older script can restore older procedures and audit behavior. Don't rename or drop read_audit: run 202612141500001_AddConversationThreads.manual.sql again to restore validate_install, then run the later conversation scripts in order to restore the current procedures. [51150] in the message means the first migration's step linking its tables to dbo.copilot_interactions and dbo.copilot_interaction_user_watermarks did not finish within its 30-second retry window. It is a marker, not the error number (the installer logs sqlError=50000), and the SQL Server errors that follow it say why. If they show lock contention (Lock request time out period exceeded, or a deadlock), a running import or a long query kept a table busy: stop the Office 365 importer WebJob and let long queries finish, then run it again. If they show anything else, fix that first. Error 51190 comes from validate_install and lists what is wrong. "
                + (entra ? "On a Microsoft Entra deployment, a schema-only upgrade also leaves the App Service identity out of conversation_content_service: see that row."
                    : "With the legacy SQL login, the App Service connects as the database's dbo, which the procedures accept, so no role change is needed; if you replaced that connection with a less privileged login, add its database user to conversation_content_service.")
                + " The 64-bit interaction ID upgrade checks that the deployment account can run the protected column and foreign key changes as dbo. If it cannot, have a DBA run the matching manual script as dbo. Keep the conversation_content schema DENY and any upgrade write guards in place."
                + " Never grant CONTROL or db_owner to the App Service identity for this."
                + " After 202612221200001_WidenCopilotInteractionIds.manual.sql run 202612281700001_IndexCopilotPromptSentiment.manual.sql. Allow space for the new index (about 37 MiB per million interactions), sorting and transaction log. Keep the importer stopped during the build: it runs offline unless the online attempt succeeds on Enterprise, Azure SQL Database or Managed Instance."
                + " After 202612281700001_IndexCopilotPromptSentiment.manual.sql run 202612282000001_FilterConversationSearch.manual.sql: a nullable filter on each new eligible original, without backfill. This grants EXECUTE and REFERENCES on the search_filter_list table type only to conversation_content_service. Older messages still use the original search.",
                "https://learn.microsoft.com/sql/t-sql/statements/grant-database-permissions-transact-sql",
                "DBA, or the deployment owner whose identity applies it. A deployment applies it with the database owner access described in the \"Database owner for schema/configuration tasks\" row; the installer grants CONTROL to no one.",
                owners: new[] { PrerequisiteOwner.DatabaseOwner }, stage: PrerequisiteStage.DuringDeployment);
            if (!entra) return;
            b.Add("sql-conversation-content-service", PrerequisiteCategory.RuntimeAccess, "conversation_content_service after a schema-only upgrade",
                "App Service system-assigned managed identity - SQL contained user", "Analytics database only",
                "The importer and the portal store, expire and read conversation content as a member of conversation_content_service. The importer records the capture policy and deletes expired content on every cycle, even with both capture switches off, so content kept earlier still expires. Each installer deployment adds the App Service identity to the role. A schema-only upgrade (File > Upgrade Database Schema, or the migration's .manual.sql script) creates the role but adds no one, so until the identity is added, nothing new is captured, content already kept is not expired, and the portal can't read content.",
                "After a schema-only upgrade, re-run the installer's deployment, or have a DBA run ALTER ROLE conversation_content_service ADD MEMBER [<App Service name>]; (the identity's database user is named after the App Service). Do this even with both capture switches off. Until then, each importer cycle logs that the capture policy could not be recorded and expired content was not deleted (service-role-missing): a Warning while a capture switch is on, an Information line while both are off. While a switch is on, each Copilot interaction history import whose capture gets as far as checking the content store also logs a Warning that nothing is captured: because the content store could not be read (no-content-role), or, when the identity is in conversation_content_reader or conversation_content_auditor instead, because the importer's database identity is not a member of conversation_content_service. Both are followed by that ALTER ROLE advice, and the Copilot conversations page says that the portal's database identity is not a member of conversation_content_service. To confirm the fix, SELECT IS_ROLEMEMBER(N'conversation_content_service', N'<App Service name>'); returns 1, the Copilot conversations page shows the content status, and the next importer cycle logs its conversation-content status line (Copilot conversation content: full capture on or off, ...) instead of service-role-missing. With a switch on, the next Copilot interaction history import that reaches capture and can start it logs its capture start line (Copilot conversation content: keeping the full text of prompts and responses created since ..., or full text is not kept; summarising responses created since ...) instead of that Warning. With only summaries switched on and FoundryResponseSummaryEndpoint or FoundryResponseSummaryDeployment missing or invalid, capture can't start whatever the role: that import logs a Warning saying so instead of either line. The history import runs only when an importer cycle reaches it and finds it due: whenever the time of its last successful run can't be read (before its first success, or while the runtime state store can't be read), on every cycle while CopilotInteractionHistoryIntervalHours is 0 or ForceGraphMetadataImport is true, and otherwise once CopilotInteractionHistoryIntervalHours (24 hours by default) has passed since its last successful run. For conversation content the identity needs only this role: never grant it CONTROL or db_owner.",
                "https://learn.microsoft.com/sql/t-sql/statements/alter-role-transact-sql",
                "Installer adds the membership on every deployment. After a schema-only upgrade, the DBA adds it, or the deployment owner re-runs the deployment.",
                owners: new[] { PrerequisiteOwner.Installer, PrerequisiteOwner.DatabaseOwner });
        }

        /// <summary>The interaction-history import sends prompts to Azure AI Language only for the analyses its own App Service
        /// settings switch on; the shared Language rows don't say which import needs them. Reads only the import selection.</summary>
        private static void AddInteractionAnalysis(Builder b, ImportTaskSettings settings)
        {
            if (!settings.CopilotInteractionHistory) return;
            b.Workload = Catalogue.Single(w => w.Property == nameof(ImportTaskSettings.CopilotInteractionHistory)).Name;
            b.Check("interaction-analysis", new[] { PrerequisiteOwner.SolutionOperator, PrerequisiteOwner.AzureOwner },
                "Prompt sentiment, key phrases and language detection", "Workload owner + Azure AI owner",
                "App Service settings -> Azure AI Language",
                "The import can send Copilot prompts to Azure AI Language for three analyses, each switched by its own App Service setting, all on by default: CopilotInteractionSentimentEnabled, CopilotInteractionKeyPhrasesEnabled and CopilotInteractionLanguageDetectionEnabled. With all three off, no prompt is sent to Azure AI Language, even when an endpoint is configured; interaction statistics still import.",
                "Decide which analyses you want and set the three switches on the App Service; the installer doesn't write them, so a deployment keeps them. Any analysis that is on needs CognitiveEndpoint, and either CognitiveKey or Cognitive Services User for the runtime app on that Language resource, and HTTPS from the App Service to the endpoint; without them, prompts aren't analysed. The installer writes CognitiveEndpoint and CognitiveKey when Azure AI Language is selected, and clears them when it isn't, so a value set only on the App Service is lost at the next deployment. No Microsoft Graph permission is needed for this.",
                ProjectReference,
                "Workload owner decides which analyses run; the Azure AI owner provides the Language resource and its access.");
        }

        private sealed class Builder
        {
            private readonly Dictionary<string, DeploymentRequirement> _items = new Dictionary<string, DeploymentRequirement>();
            public IEnumerable<DeploymentRequirement> Items => _items.Values;
            public string Workload { get; set; }
            public SolutionInstallConfig Config { get; set; }

            public void Add(string id, PrerequisiteCategory category, string name, string identity, string scope,
                string purpose, string action, string reference, string responsibility = null,
                PrerequisiteOwner[] owners = null, PrerequisiteStage? stage = null, PrerequisiteStatus? status = null)
            {
                if (!_items.TryGetValue(id, out var item))
                    _items.Add(id, item = new DeploymentRequirement
                    {
                        Id = id, Category = category, Name = name, Identity = identity, Scope = scope,
                        Purpose = purpose, AdminAction = action, Reference = reference,
                        Responsibility = responsibility ?? DefaultResponsibility(category),
                        Owners = owners != null && owners.Length > 0 ? owners : DefaultOwners(category),
                        Stage = stage ?? DefaultStage(category),
                        Status = status ?? DefaultStatus(category)
                    });
                else if (!item.Purpose.Contains(purpose))
                    item.Purpose += " " + purpose;
                item.AddWorkload(Workload, purpose);
            }

            private static PrerequisiteOwner[] DefaultOwners(PrerequisiteCategory category)
            {
                switch (category)
                {
                    case PrerequisiteCategory.DelegatedConnections: return new[] { PrerequisiteOwner.EntraAdmin, PrerequisiteOwner.SolutionOperator };
                    case PrerequisiteCategory.AzureResources: return new[] { PrerequisiteOwner.Installer, PrerequisiteOwner.AzureOwner };
                    case PrerequisiteCategory.RuntimeAccess: return new[] { PrerequisiteOwner.Installer };
                    case PrerequisiteCategory.DeploymentAccess: return new[] { PrerequisiteOwner.AzureOwner };
                    case PrerequisiteCategory.OperationalChecks: return new[] { PrerequisiteOwner.SolutionOperator };
                    default: return new[] { PrerequisiteOwner.EntraAdmin };
                }
            }

            private static PrerequisiteStage DefaultStage(PrerequisiteCategory category)
            {
                switch (category)
                {
                    case PrerequisiteCategory.AzureResources:
                    case PrerequisiteCategory.RuntimeAccess: return PrerequisiteStage.DuringDeployment;
                    case PrerequisiteCategory.DelegatedConnections: return PrerequisiteStage.BeforeAndAfter;
                    default: return PrerequisiteStage.BeforeDeployment;
                }
            }

            private static PrerequisiteStatus DefaultStatus(PrerequisiteCategory category) =>
                category == PrerequisiteCategory.OptionalEnrichment ? PrerequisiteStatus.Optional
                : category == PrerequisiteCategory.OperationalChecks ? PrerequisiteStatus.Check
                : PrerequisiteStatus.Required;

            private static string DefaultResponsibility(PrerequisiteCategory category)
            {
                switch (category)
                {
                    case PrerequisiteCategory.AppRegistration:
                        return "Entra application administrator, before deployment. The installer consumes the registration's details; it does not create it.";
                    case PrerequisiteCategory.ApplicationPermissions:
                        return "Entra consent administrator, before deployment. The installer does not add or consent these API permissions.";
                    case PrerequisiteCategory.DelegatedConnections:
                        return "Entra consent administrator approves permissions; an authorised portal operator connects the reader after deployment.";
                    case PrerequisiteCategory.AzureResources:
                        return "Installer creates or reuses/configures the service during deployment. Azure owner approves policy, cost and capacity beforehand.";
                    case PrerequisiteCategory.RuntimeAccess:
                        return "Installer configures the solution's runtime grants during deployment, using the authorised deployment identity. External-scope exceptions are stated below.";
                    case PrerequisiteCategory.DeploymentAccess:
                        return "Deployment owner arranges the installer's authority before the run. The installer can then configure the supported vault/SQL permissions described in the setup notes.";
                    case PrerequisiteCategory.OptionalEnrichment:
                        return "Workload/security owner decides whether the extra feature is wanted; Entra consent administrator grants only approved extra access. The installer does not consent it.";
                    default:
                        return "The named service or network owner checks this condition at the stated stage. If it is already satisfied, no configuration change is needed.";
                }
            }

            public void Permission(string name, string purpose) => Add("graph-" + name,
                PrerequisiteCategory.ApplicationPermissions, name, Graph, GraphScope, purpose,
                "Add as an application permission on the runtime app and grant tenant admin consent. Do not add a delegated permission with the same name instead.", GraphReference);

            // The action is fixed by the first workload that adds the item, so it is worded from the whole configuration.
            public void OptionalSitesRead(string purpose) => Add("optional-sites-read", PrerequisiteCategory.OptionalEnrichment, "Sites.Read.All",
                Graph, GraphScope, purpose,
                "Request it only if the extra detail is wanted; the import that lists it runs without it."
                + (Config?.SolutionConfig?.ImportTaskSettings?.Copilot == true
                    ? " For Copilot file context, Microsoft documents Files.ReadWrite.All as the application permission for the /shares lookup of a file: do not grant tenant-wide write access just to clear enrichment warnings."
                    : ""),
                "https://learn.microsoft.com/graph/api/site-get");

            public void CoverGroupReadPermissions()
            {
                Cover("Group.Read.All", "Directory.Read.All");
                Cover("GroupMember.Read.All", _items.ContainsKey("graph-Directory.Read.All") ? "Directory.Read.All" : "Group.Read.All");
            }

            private void Cover(string permission, string coveringPermission)
            {
                if (!_items.TryGetValue("graph-" + permission, out var item)
                    || !_items.TryGetValue("graph-" + coveringPermission, out var covering)) return;
                covering.Purpose += " Also covers " + permission + ": " + item.Purpose;
                foreach (var workload in item.Workloads)
                    covering.AddWorkload(workload, coveringPermission + " also covers " + permission + " for this workload: " + item.PurposeFor(workload));
                _items.Remove(item.Id);
            }

            public void Reports(string purpose)
            {
                Permission("Reports.Read.All", purpose);
                Check("report-identities", new[] { PrerequisiteOwner.Microsoft365Admin }, "Identifiable usage reports", "Global Administrator (with privacy approval)",
                    "Microsoft 365 report privacy setting (tenant-wide)",
                    "Per-person matching needs identifiable user names in report exports. While names are concealed, SharePoint site rows with concealed names are skipped.",
                    "In the Microsoft 365 admin center, go to Settings > Org Settings > Services > Reports and clear 'Conceal user, group, and site names in all reports' to allow identifiable reports. The setting applies to every report in the tenant, so change it only with privacy approval.",
                    "https://learn.microsoft.com/microsoft-365/admin/activity-reports/activity-reports");
            }

            public void Audit(bool dlp, string purpose)
            {
                const string identity = "Office 365 Management APIs - application, admin consent";
                const string action = "Grant the named Office 365 Management APIs application permission with admin consent. Enable unified auditing and confirm the workload's audit/licence coverage; do not assign an Entra administrator role to the runtime app.";
                Add("activity-read", PrerequisiteCategory.ApplicationPermissions, "ActivityFeed.Read", identity,
                    "Selected audit feeds / runtime app",
                    dlp ? "Every Office 365 Management Activity API call needs this permission, including calls for the DLP.All feed; without it the API returns error AF10001."
                        : purpose + " This is not the Microsoft Graph AuditLog.Read.All permission.",
                    action, AuditReference);
                if (dlp)
                    Add("activity-dlp", PrerequisiteCategory.ApplicationPermissions, "ActivityFeed.ReadDlp", identity,
                        "DLP.All feed / runtime app", purpose + " ActivityFeed.Read alone does not grant DLP access.", action, AuditReference);
            }

            public void Resource(string id, string name, string purpose, string action, string responsibility = null,
                PrerequisiteOwner[] owners = null, PrerequisiteStage? stage = null, PrerequisiteStatus? status = null) =>
                Add("resource-" + id, PrerequisiteCategory.AzureResources, name, "Azure resources", "Dedicated solution resource group unless noted", purpose, action, ProjectReference, responsibility, owners, stage, status);

            public void Access(string id, string name, string identity, string scope, string purpose, string action) =>
                Add("access-" + id, PrerequisiteCategory.RuntimeAccess, name, identity, scope, purpose, action, RbacReference);

            /// <summary>A condition to confirm rather than a grant. Every check names who confirms it, so that it lands on that person's list.</summary>
            public void Check(string id, PrerequisiteOwner[] owners, string name, string identity, string scope, string purpose, string action, string reference,
                string responsibility = null, PrerequisiteStage stage = PrerequisiteStage.BeforeDeployment, PrerequisiteStatus status = PrerequisiteStatus.Check) =>
                Add("check-" + id, PrerequisiteCategory.OperationalChecks, name, identity, scope, purpose, action, reference, responsibility, owners, stage, status);
        }
    }
}

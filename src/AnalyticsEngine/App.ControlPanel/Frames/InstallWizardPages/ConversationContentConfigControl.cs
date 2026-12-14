using Common.Entities.ConversationContent;
using Common.Entities.Installer;
using System;
using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;

namespace App.ControlPanel.Frames.InstallWizard
{
    public sealed class ConversationContentConfigControl : UserControl
    {
        private readonly CheckBox _fullCapture = new CheckBox
        {
            Name = "chkConversationFullCapture", Text = "Keep full Copilot prompts and responses",
            AutoSize = true, Dock = DockStyle.Fill
        };
        private readonly CheckBox _summaries = new CheckBox
        {
            Name = "chkConversationSummaries", Text = "Keep model-written response summaries",
            AutoSize = true, Dock = DockStyle.Fill
        };
        private readonly NumericUpDown _retention = Number("numConversationRetention", "Content retention in days");
        private readonly NumericUpDown _auditRetention = Number("numConversationAuditRetention", "Access audit retention in days");
        private readonly NumericUpDown _summaryLimit = Number("numConversationSummaryLimit", "Maximum summaries per cycle");
        private readonly TextBox _endpoint = new TextBox { Name = "txtConversationSummaryEndpoint" };
        private readonly TextBox _deployment = new TextBox { Name = "txtConversationSummaryDeployment" };
        private readonly CheckBox _sharedModel = new CheckBox
        {
            Name = "chkConversationSharedModel", Text = "Use shared Azure OpenAI model",
            Checked = true, AutoSize = true, Dock = DockStyle.Fill
        };
        private readonly Label _modelStatus = ServicePageLayout.Text(string.Empty);
        private readonly Label _historyStatus = ServicePageLayout.Text(string.Empty);
        private readonly TableLayoutPanel _summaryFields;
        private readonly TableLayoutPanel _separateModelFields;
        private bool _endpointWasNull, _deploymentWasNull;
        private string _sharedModelDescription = "Configure the shared resource and model on Infrastructure > Azure AI.";
        private bool _sharedModelConfigured;
        public event EventHandler SummariesEnabledChanged;

        public ConversationContentConfigControl()
        {
            Name = "conversationContentConfigControl";
            var layout = ServicePageLayout.Create(this, "Conversation content",
                "Choose whether to keep Copilot conversation text in the analytics database. "
                + "Full text and response summaries are independent options; both are off by default.");
            var privacy = ServicePageLayout.Text(
                "Get privacy / data-protection approval before enabling either option: prompts, responses and summaries "
                + "can contain sensitive information. Portal readers need Portal.ConversationContent; names also need "
                + "Portal.SeePII. Database administrators can read outside the content-access audit.");
            privacy.Name = "lblConversationPrivacy";
            privacy.ForeColor = Color.Firebrick;
            ServicePageLayout.AddRow(layout, privacy);
            _historyStatus.Name = "lblConversationHistoryStatus";
            ServicePageLayout.AddRow(layout, _historyStatus);
            ServicePageLayout.AddRow(layout, _fullCapture);
            ServicePageLayout.AddRow(layout, _summaries);
            ServicePageLayout.AddRow(layout, ServicePageLayout.Text("Retention", 11, true));
            ServicePageLayout.AddFields(layout, "Content retention (days)", _retention);
            ServicePageLayout.AddFields(layout, "Access audit retention (days)", _auditRetention);
            ServicePageLayout.AddRow(layout, ServicePageLayout.Text(
                $"Content: 1-{ConversationContentSettings.MaxRetentionDays} days. Access audit: 0 keeps it indefinitely; "
                + $"otherwise {ConversationContentSettings.MinAuditRetentionDays}-{ConversationContentSettings.MaxRetentionDays} days. "
                + "Turning both capture options off stops new capture, but earlier content remains readable until it expires. "
                + "Retention still applies while capture is off."));
            ServicePageLayout.AddRow(layout, ServicePageLayout.Text("Response-summary model", 11, true));
            _summaryFields = new TableLayoutPanel
            {
                Name = "conversationSummaryFields", AutoSize = true, Dock = DockStyle.Top,
                ColumnCount = 1, Margin = Padding.Empty
            };
            _summaryFields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            ServicePageLayout.AddRow(_summaryFields, _sharedModel);
            _modelStatus.Name = "lblConversationSummaryModel";
            ServicePageLayout.AddRow(_summaryFields, _modelStatus);
            _separateModelFields = new TableLayoutPanel
            {
                Name = "conversationSeparateModelFields", AutoSize = true, Dock = DockStyle.Top,
                ColumnCount = 1, Margin = Padding.Empty
            };
            _separateModelFields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            ServicePageLayout.AddFields(_separateModelFields, "Azure OpenAI endpoint", _endpoint);
            ServicePageLayout.AddFields(_separateModelFields, "Deployment name", _deployment);
            ServicePageLayout.AddRow(_summaryFields, _separateModelFields);
            ServicePageLayout.AddFields(_summaryFields, "Maximum summaries / cycle", _summaryLimit);
            ServicePageLayout.AddRow(layout, _summaryFields);
            ServicePageLayout.AddRow(layout, ServicePageLayout.Text(
                "Azure OpenAI charges apply. Summaries send response text to this model, even when full-text capture is off. "
                + "By default they reuse the resource and model configured on Azure AI, independently of categorisation. "
                + "Clear 'Use shared Azure OpenAI model' only to use a separate, approved deployment. "
                + "It must support Chat Completions with temperature 0 and max_tokens 200 (for example gpt-4.1-mini). "
                + "The installer provisions the shared model and its runtime access. A separate model needs its own "
                + "Cognitive Services OpenAI User assignment and network access. "
                + $"The per-cycle limit is 0-{ConversationContentSettings.MaxSummariesMaxPerCycle}; review quota and cost in Prerequisites."));
            ServicePageLayout.AddRow(layout, ServicePageLayout.Text(
                "Save these choices with the installer configuration and deploy to apply them. Changes made only on the "
                + "App Service are overwritten by the next deployment. An optional summary API key and advanced time budgets "
                + "remain App Service-only settings; see Prerequisites."));
            _endpoint.AccessibleName = "Response-summary Azure OpenAI endpoint";
            _deployment.AccessibleName = "Response-summary deployment name";
            _summaries.CheckedChanged += (sender, args) =>
            {
                UpdateSummaryControls();
                SummariesEnabledChanged?.Invoke(this, EventArgs.Empty);
            };
            _sharedModel.CheckedChanged += (sender, args) => UpdateSummaryControls();
            Config = new ConversationContentInstallConfig();
            HistoryImportSelected = false;
        }

        [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool SummariesEnabled
        {
            get => _summaries.Checked;
            set => _summaries.Checked = value;
        }

        public void SetSharedOpenAIConfiguration(bool enabled, string resourceName, string deploymentName)
        {
            _sharedModelConfigured = enabled && !string.IsNullOrWhiteSpace(resourceName) && !string.IsNullOrWhiteSpace(deploymentName);
            _sharedModelDescription = _sharedModelConfigured
                ? $"Shared Azure OpenAI: {resourceName} / {deploymentName}. Edit once on Infrastructure > Azure AI."
                : "Enable and configure the shared resource and model on Infrastructure > Azure AI, or choose a separate model below.";
            UpdateSummaryControls();
        }

        private void UpdateSummaryControls()
        {
            _summaryFields.Enabled = _summaries.Checked;
            _separateModelFields.Visible = !_sharedModel.Checked;
            _endpoint.Enabled = _deployment.Enabled = !_sharedModel.Checked;
            _modelStatus.Text = _sharedModel.Checked ? _sharedModelDescription
                : "Separate model: enter its existing endpoint and deployment. The installer does not provision this resource.";
            _modelStatus.ForeColor = _sharedModel.Checked && !_sharedModelConfigured
                ? Color.DarkGoldenrod : SystemColors.ControlText;
        }

        [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool HistoryImportSelected
        {
            set
            {
                _historyStatus.Text = value
                    ? "Copilot AI interaction history is selected. New capture runs with that import, for its selected user scope."
                    : "No new capture: select Copilot AI interaction history on Workloads. These choices are kept if that import is off.";
                _historyStatus.ForeColor = value ? SystemColors.ControlText : Color.DarkGoldenrod;
            }
        }

        [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public ConversationContentInstallConfig Config
        {
            get => new ConversationContentInstallConfig
            {
                FullCaptureEnabled = _fullCapture.Checked,
                SummariesEnabled = _summaries.Checked,
                RetentionDays = (int)_retention.Value,
                AuditRetentionDays = (int)_auditRetention.Value,
                SummariesMaxPerCycle = (int)_summaryLimit.Value,
                SummaryEndpoint = _sharedModel.Checked ? (_endpointWasNull ? null : string.Empty)
                    : _endpointWasNull && _endpoint.Text.Length == 0 ? null : _endpoint.Text,
                SummaryDeployment = _sharedModel.Checked ? (_deploymentWasNull ? null : string.Empty)
                    : _deploymentWasNull && _deployment.Text.Length == 0 ? null : _deployment.Text
            };
            set
            {
                var config = value ?? new ConversationContentInstallConfig();
                _fullCapture.Checked = config.FullCaptureEnabled;
                _summaries.Checked = config.SummariesEnabled;
                _retention.Value = config.RetentionDays;
                _auditRetention.Value = config.AuditRetentionDays;
                _summaryLimit.Value = config.SummariesMaxPerCycle;
                _endpointWasNull = config.SummaryEndpoint == null;
                _deploymentWasNull = config.SummaryDeployment == null;
                _endpoint.Text = config.SummaryEndpoint;
                _deployment.Text = config.SummaryDeployment;
                _sharedModel.Checked = config.UsesSharedModel;
                UpdateSummaryControls();
            }
        }

        // Keep invalid saved integers intact so the existing configuration validation can report them.
        private static NumericUpDown Number(string name, string accessibleName) => new NumericUpDown
        {
            Name = name, AccessibleName = accessibleName,
            Minimum = int.MinValue, Maximum = int.MaxValue, ThousandsSeparator = true
        };
    }
}

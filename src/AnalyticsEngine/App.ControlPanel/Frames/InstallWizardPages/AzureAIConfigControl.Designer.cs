using Common.Entities.Installer;
using System.Linq;

namespace App.ControlPanel.Frames.InstallWizard
{
    partial class AzureAIConfigControl
    {
        private System.ComponentModel.IContainer components = null;

        protected override void Dispose(bool disposing)
        {
            if (disposing && components != null) components.Dispose();
            base.Dispose(disposing);
        }

        private void InitializeComponent()
        {
            this.chkCognitiveEnable = new System.Windows.Forms.CheckBox
            {
                Name = "chkCognitiveEnable", Text = "Enable cognitive analytics", AutoSize = true
            };
            this.txtCognitiveName = new System.Windows.Forms.TextBox
            {
                Name = "txtCognitiveName", CharacterCasing = System.Windows.Forms.CharacterCasing.Lower
            };
            this.lblCognitiveName = ServicePageLayout.Text("");
            this.lblCognitiveName.Name = "lblCognitiveName";
            this.chkFoundryEnable = new System.Windows.Forms.CheckBox
            {
                Name = "chkFoundryEnable", Text = "Enable shared Azure OpenAI resource", AutoSize = true
            };
            this.chkFoundryCategorisation = new System.Windows.Forms.CheckBox
            {
                Name = "chkFoundryCategorisation", Text = "Use for prompt categorisation", Checked = true, AutoSize = true
            };
            this.chkFoundrySummaries = new System.Windows.Forms.CheckBox
            {
                Name = "chkFoundrySummaries", Text = "Keep response summaries", AutoSize = true
            };
            this.txtFoundryResourceName = new System.Windows.Forms.TextBox
            {
                Name = "txtFoundryResourceName", CharacterCasing = System.Windows.Forms.CharacterCasing.Lower
            };
            this.txtFoundryDeploymentName = new System.Windows.Forms.TextBox
            {
                Name = "txtFoundryDeploymentName", Text = BaseSolutionInstallConfig.DefaultFoundryPromptDeploymentName
            };
            this.txtFoundryModelName = new System.Windows.Forms.TextBox { Name = "txtFoundryModelName", Text = "gpt-4o-mini" };
            this.txtFoundryModelVersion = new System.Windows.Forms.TextBox { Name = "txtFoundryModelVersion" };
            this.txtFoundryCapacity = new System.Windows.Forms.TextBox { Name = "txtFoundryCapacity", Text = "1" };
            this.cmbFoundryDeploymentType = new System.Windows.Forms.ComboBox
            {
                Name = "cmbFoundryDeploymentType", DropDownStyle = System.Windows.Forms.ComboBoxStyle.DropDownList, FormattingEnabled = true
            };
            this.cmbFoundryDeploymentType.Items.AddRange(CloudInstallEngine.Azure.OpenAIModelCatalog.DeploymentTypes.Cast<object>().ToArray());
            this.cmbFoundryDeploymentType.Format += (sender, args) =>
                args.Value = CloudInstallEngine.Azure.OpenAIModelCatalog.DeploymentTypeLabel(args.ListItem as string);
            this.cmbFoundryDeploymentType.SelectedItem = "Standard";
            this.btnBrowseModels = new System.Windows.Forms.Button
            {
                Name = "btnBrowseModels", Text = "Browse available models...", AutoSize = true
            };
            this.lblFoundryResidency = ServicePageLayout.Text("");
            this.lblFoundryResidency.Name = "lblFoundryResidency";
            this.SuspendLayout();
            this.AutoScaleDimensions = new System.Drawing.SizeF(6F, 13F);
            this.AutoScaleMode = System.Windows.Forms.AutoScaleMode.Font;
            var layout = ServicePageLayout.Create(this, "Azure AI",
                "Optional AI services are provisioned and connected to the runtime automatically.");
            var cognitive = ServicePageLayout.AddService(layout, "cognitiveService", "Cognitive Services (Optional)",
                "Azure AI Language analyses imported text for language, sentiment and key phrases. " +
                "Enable it only when those cognitive analytics are needed.",
                global::App.ControlPanel.Properties.Resources.Cognitive, iconName: "picCognitive");
            ServicePageLayout.AddRow(cognitive, chkCognitiveEnable);
            ServicePageLayout.AddFields(cognitive, "Resource name:", txtCognitiveName);
            ServicePageLayout.AddRow(cognitive, lblCognitiveName);
            var foundry = ServicePageLayout.AddService(layout, "foundryService", "Azure OpenAI (Optional)",
                "The installer provisions one shared Azure OpenAI resource and model, and connects the runtime automatically. " +
                "Choose categorisation, response summaries, or both independently. Enable 'Copilot AI interaction history' on Workloads. " +
                "For categorisation, also enable processing in Administration > Prompt categories in the portal.",
                global::App.ControlPanel.Properties.Resources.AzureOpenAI,
                iconName: "picFoundry", descriptionName: "lblFoundryDescription");
            ServicePageLayout.AddRow(foundry, chkFoundryEnable);
            ServicePageLayout.AddRow(foundry, chkFoundryCategorisation);
            ServicePageLayout.AddRow(foundry, chkFoundrySummaries);
            ServicePageLayout.AddRow(foundry, ServicePageLayout.Text(
                "Summaries use this model automatically unless a separate model is selected on Conversation content. " +
                "They retain response text and incur inference charges: get privacy approval first and review retention and limits " +
                "on that page. Categorisation and summaries share the deployment's quota and capacity."));
            var modelGrid = ServicePageLayout.AddFieldGrid(foundry);
            ServicePageLayout.AddFieldGridRow(modelGrid, "Resource name:", txtFoundryResourceName);
            var endpointHint = ServicePageLayout.Text("Endpoint suffix: .openai.azure.com");
            ServicePageLayout.AddRow(modelGrid, endpointHint);
            modelGrid.SetColumnSpan(endpointHint, 4);
            ServicePageLayout.AddRow(modelGrid, btnBrowseModels);
            modelGrid.SetColumnSpan(btnBrowseModels, 4);
            var modelHelp = ServicePageLayout.Text(
                "Use the browser to pick a small compatible model for your subscription and region. " +
                "The fields below also support manual configuration; they are not verified until installation.");
            ServicePageLayout.AddRow(modelGrid, modelHelp);
            modelGrid.SetColumnSpan(modelHelp, 4);
            ServicePageLayout.AddFieldGridRow(modelGrid, "Deployment:", txtFoundryDeploymentName, "Capacity:", txtFoundryCapacity);
            ServicePageLayout.AddFieldGridRow(modelGrid, "Model name:", txtFoundryModelName, "Model version:", txtFoundryModelVersion);
            ServicePageLayout.AddFieldGridRow(modelGrid, "Deployment type:", cmbFoundryDeploymentType);
            ServicePageLayout.AddRow(modelGrid, lblFoundryResidency);
            modelGrid.SetColumnSpan(lblFoundryResidency, 4);
            this.chkCognitiveEnable.CheckedChanged += this.AISettingsChanged;
            this.txtCognitiveName.TextChanged += this.AISettingsChanged;
            this.chkFoundryEnable.CheckedChanged += this.AISettingsChanged;
            this.txtFoundryResourceName.TextChanged += this.AISettingsChanged;
            this.txtFoundryDeploymentName.TextChanged += this.AISettingsChanged;
            this.chkFoundrySummaries.CheckedChanged += (sender, args) =>
                ConversationSummariesEnabledChanged?.Invoke(this, System.EventArgs.Empty);
            this.cmbFoundryDeploymentType.SelectedIndexChanged += this.AISettingsChanged;
            this.btnBrowseModels.Click += this.BrowseModels;
            this.Name = "AzureAIConfigControl";
            this.Size = new System.Drawing.Size(632, 537);
            this.ResumeLayout(false);
            this.PerformLayout();
        }

        private System.Windows.Forms.CheckBox chkCognitiveEnable;
        private System.Windows.Forms.TextBox txtCognitiveName;
        private System.Windows.Forms.Label lblCognitiveName;
        private System.Windows.Forms.CheckBox chkFoundryEnable;
        private System.Windows.Forms.CheckBox chkFoundryCategorisation;
        private System.Windows.Forms.CheckBox chkFoundrySummaries;
        private System.Windows.Forms.TextBox txtFoundryResourceName;
        private System.Windows.Forms.TextBox txtFoundryDeploymentName;
        private System.Windows.Forms.TextBox txtFoundryModelName;
        private System.Windows.Forms.TextBox txtFoundryModelVersion;
        private System.Windows.Forms.TextBox txtFoundryCapacity;
        private System.Windows.Forms.ComboBox cmbFoundryDeploymentType;
        private System.Windows.Forms.Button btnBrowseModels;
        private System.Windows.Forms.Label lblFoundryResidency;
    }
}

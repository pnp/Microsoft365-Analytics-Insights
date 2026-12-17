using Common.Entities;
using Common.Entities.Installer;
using System;
using System.ComponentModel;
using System.Drawing;
using System.Windows.Forms;

namespace App.ControlPanel.Controls
{
    public partial class TargetSolutionConfigControl : UserControl
    {
        public TargetSolutionConfigControl()
        {
            // Apply the runtime font and layout before the first autoscale pass.
            SuspendLayout();
            InitializeComponent();
            if (LicenseManager.UsageMode != LicenseUsageMode.Designtime)
                ConfigureDecisionLayout();
            ResumeLayout(false);
            PerformLayout();
            BindHelpLinks();
        }

        private void ConfigureDecisionLayout()
        {
            Font = new Font("Segoe UI", 9F);
            Padding = new Padding(12);
            lblGUITargetsHeader.Dock = DockStyle.Top;
            lblGUITargetsHeader.Text = "Choose your workloads";
            lblGUITargetsHeader.Font = new Font("Segoe UI", 14F, FontStyle.Bold);
            pnlSolutionSelectionContainer.Dock = DockStyle.Fill;
            pnlSolutionSelectionContainer.BringToFront();
            pnlSolutionSelectionContainer.AutoScroll = true;
            grpProductCfgInsights.Dock = DockStyle.Top;
            grpProductCfgInsights.AutoSize = true;
            grpProductCfgInsights.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            grpProductCfgInsights.Padding = new Padding(15);
            var left = DecisionSection(new Control[] {
                label1, chkTeams, chkCalls, label2, chkUsageReports, chkUserMetadata, chkSentEmails, chkPowerPlatform,
                label3, chkWeb, chkAuditLog });
            var right = DecisionSection(new Control[] {
                lblCopilotHeader, chkCopilot, chkCopilotUsageReports, chkCopilotInteractionHistory,
                lnkInteractionHistoryHelp, lblCopilotDesc, chkDlp, lnkDlpHelp,
                chkCopilotStudioCredits, lnkStudioCreditsHelp, chkAzureCostManagement, lnkAzureCostsHelp,
                chkAgent365Catalog, lnkAgent365CatalogHelp, chkCopilotCostManagement, lnkCopilotCostHelp });
            grpProductCfgInsights.ColumnCount = 2;
            grpProductCfgInsights.ColumnStyles.Clear();
            grpProductCfgInsights.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42F));
            grpProductCfgInsights.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58F));
            grpProductCfgInsights.RowCount = 1;
            grpProductCfgInsights.RowStyles.Clear();
            grpProductCfgInsights.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            grpProductCfgInsights.Controls.Add(left, 0, 0);
            grpProductCfgInsights.Controls.Add(right, 1, 0);
        }

        private TableLayoutPanel DecisionSection(Control[] fields)
        {
            var section = new TableLayoutPanel
            {
                Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1,
                Padding = new Padding(0, 0, 16, 0), RowCount = fields.Length
            };
            section.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            for (int row = 0; row < fields.Length; row++)
            {
                var field = fields[row];
                field.Dock = DockStyle.Fill;
                field.Margin = new Padding(0, field is Label && !(field is LinkLabel) ? 12 : 3, 0, 6);
                if (field is Label label) label.AutoSize = true;
                if (field is CheckBox checkbox) checkbox.AutoSize = false;
                section.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                var icon = field == label1 ? pictureBox1 : field == label2 ? pictureBox2
                    : field == label3 ? pictureBox3 : field == lblCopilotHeader ? pictureBoxCopilot : null;
                if (icon == null)
                {
                    section.Controls.Add(field, 0, row);
                }
                else
                {
                    var header = new TableLayoutPanel { AutoSize = true,
                        Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1,
                        Margin = new Padding(0, 12, 0, 8) };
                    header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 40F));
                    header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
                    icon.Size = new Size(32, 32);
                    icon.SizeMode = PictureBoxSizeMode.Zoom;
                    icon.Margin = new Padding(0);
                    field.Font = new Font("Segoe UI", 11F, FontStyle.Bold);
                    field.Margin = new Padding(0, 4, 0, 0);
                    header.Controls.Add(icon, 0, 0);
                    header.Controls.Add(field, 1, 0);
                    section.Controls.Add(header, 0, row);
                }
            }
            EventHandler sizeChoices = (sender, args) =>
            {
                var width = Math.Max(100, section.ClientSize.Width - section.Padding.Horizontal - 24);
                foreach (Control field in section.Controls)
                {
                    if (!(field is CheckBox checkbox)) continue;
                    var text = TextRenderer.MeasureText(checkbox.Text, checkbox.Font,
                        new Size(width, int.MaxValue), TextFormatFlags.WordBreak);
                    checkbox.Height = Math.Max(24, text.Height + 8);
                }
            };
            section.SizeChanged += sizeChoices;
            section.FontChanged += sizeChoices;
            return section;
        }

        [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public TargetSolutionConfig Config
        {
            get
            {
                // Solution workloads configured in TargetSolutionConfig.ImportTaskSettings
                return new TargetSolutionConfig()
                {
                    ImportTaskSettings = new ImportTaskSettings()
                    {
                        ActivityLog = chkAuditLog.Checked,
                        GraphTeams = chkTeams.Checked,
                        GraphUsageReports = chkUsageReports.Checked,
                        GraphUsersMetadata = chkUserMetadata.Checked,
                        Calls = chkCalls.Checked,
                        WebTraffic = chkWeb.Checked,
                        Copilot = chkCopilot.Checked,
                        SentEmails = chkSentEmails.Checked,
                        ImportPowerPlatform = chkPowerPlatform.Checked,
                        GraphCopilotUsageReports = chkCopilotUsageReports.Checked,
                        CopilotInteractionHistory = chkCopilotInteractionHistory.Checked,
                        CopilotStudioCredits = chkCopilotStudioCredits.Checked,
                        AzureCostManagement = chkAzureCostManagement.Checked,
                        Agent365PackageCatalog = chkAgent365Catalog.Checked,
                        CopilotCostManagement = chkCopilotCostManagement.Checked,
                        ImportDlp = chkDlp.Checked
                    }
                };
            }
            set
            {
                SetGui(value);
            }
        }

        public event EventHandler SolutionSelectionChange;

        private void SetGui(TargetSolutionConfig value)
        {
            _settingGui = true;
            try
            {
                SetCheckBoxes(value);
            }
            finally
            {
                _settingGui = false;
            }
        }

        // True while a loaded config is being applied, so the preview confirmation only interrupts a person
        // ticking the box - not opening a config file that already has it on.
        private bool _settingGui;

        private void SetCheckBoxes(TargetSolutionConfig value)
        {
            chkAuditLog.Checked = value.ImportTaskSettings.ActivityLog;
            chkTeams.Checked = value.ImportTaskSettings.GraphTeams;
            chkUsageReports.Checked = value.ImportTaskSettings.GraphUsageReports;
            chkUserMetadata.Checked = value.ImportTaskSettings.GraphUsersMetadata;
            chkCalls.Checked = value.ImportTaskSettings.Calls;
            chkWeb.Checked = value.ImportTaskSettings.WebTraffic;
            chkCopilot.Checked = value.ImportTaskSettings.Copilot;
            chkSentEmails.Checked = value.ImportTaskSettings.SentEmails;
            chkPowerPlatform.Checked = value.ImportTaskSettings.ImportPowerPlatform;
            chkCopilotUsageReports.Checked = value.ImportTaskSettings.GraphCopilotUsageReports;
            chkCopilotInteractionHistory.Checked = value.ImportTaskSettings.CopilotInteractionHistory;
            chkDlp.Checked = value.ImportTaskSettings.ImportDlp;
            chkCopilotStudioCredits.Checked = value.ImportTaskSettings.CopilotStudioCredits;
            chkAzureCostManagement.Checked = value.ImportTaskSettings.AzureCostManagement;
            chkAgent365Catalog.Checked = value.ImportTaskSettings.Agent365PackageCatalog;
            chkCopilotCostManagement.Checked = value.ImportTaskSettings.CopilotCostManagement;
        }


        private void ImportJobSettingsSelection_Load(object sender, System.EventArgs e)
        {
            grpProductCfgInsights.Dock = DockStyle.Top;
        }

        private void BindHelpLinks()
        {
            BindHelpLink(lnkInteractionHistoryHelp, chkCopilotInteractionHistory);
            BindHelpLink(lnkDlpHelp, chkDlp);
            BindHelpLink(lnkStudioCreditsHelp, chkCopilotStudioCredits);
            BindHelpLink(lnkAzureCostsHelp, chkAzureCostManagement);
            BindHelpLink(lnkAgent365CatalogHelp, chkAgent365Catalog);
            BindHelpLink(lnkCopilotCostHelp, chkCopilotCostManagement);
        }

        private static void BindHelpLink(LinkLabel link, CheckBox owner)
        {
            link.AccessibleName = owner.Text + " setup documentation";
        }

        private void HelpLink_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            var url = (sender as Control)?.Tag as string;
            if (string.IsNullOrWhiteSpace(url)) return;

            try
            {
                System.Diagnostics.Process.Start(url);
            }
            catch (Exception ex)
            {
                // Opening a browser is a convenience; failing to must never take the installer down.
                MessageBox.Show(this, $"Couldn't open {url}\r\n\r\n{ex.Message}", "Open documentation",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void chkTeams_CheckedChanged(object sender, System.EventArgs e)
        {
            SolutionSelectionUIChange();
        }
        private void chkCalls_CheckedChanged(object sender, System.EventArgs e)
        {
            SolutionSelectionUIChange();
        }

        private void chkUsageReports_CheckedChanged(object sender, System.EventArgs e)
        {
            SolutionSelectionUIChange();
        }

        private void chkUserMetadata_CheckedChanged(object sender, System.EventArgs e)
        {
            SolutionSelectionUIChange();
        }

        private void chkWeb_CheckedChanged(object sender, System.EventArgs e)
        {
            SolutionSelectionUIChange();
        }

        private void chkAuditLog_CheckedChanged(object sender, System.EventArgs e)
        {
            SolutionSelectionUIChange();
        }

        internal const string CopilotCostPreviewConfirmation =
            "Copilot credit history uses a separately connected delegated reader account.\r\n\r\n"
            + "- A portal administrator with 'Portal.Administration' connects the reader from "
            + "Administration > Service configuration in the web app.\r\n"
            + "- The portal explains the Graph delegated permissions, admin consent and reader role needed.\r\n"
            + "- It needs the solution's Azure storage account (Table storage) and will not run without it.\r\n\r\n"
            + "Turn on Copilot credit history?";

        private void chkCopilotCostManagement_CheckedChanged(object sender, EventArgs e)
        {
            if (_settingGui || !chkCopilotCostManagement.Checked) return;

            var answer = MessageBox.Show(this, CopilotCostPreviewConfirmation, "Copilot credit history (preview)",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (answer != DialogResult.Yes)
            {
                chkCopilotCostManagement.Checked = false;
            }
        }

        private void SolutionSelectionUIChange()
        {
            SolutionSelectionChange?.Invoke(this, EventArgs.Empty);
        }

    }
}

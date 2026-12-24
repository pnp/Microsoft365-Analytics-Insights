using App.ControlPanel;
using App.ControlPanel.Engine;
using App.ControlPanel.Engine.Entities;
using App.ControlPanel.Frames;
using App.ControlPanel.Frames.InstallWizard;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Tests.UnitTests.InstallTests
{
    [TestClass]
    public class InstallerLayoutTests
    {
        [TestMethod]
        public void ExactLayoutFixture_ResizesDockedContentDespiteTrackingCap()
        {
            RunOnSta(() =>
            {
                using (var form = new Form { StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000), ShowInTaskbar = false })
                using (var footer = new Panel { Dock = DockStyle.Bottom })
                {
                    var tracking = SystemInformation.MaxWindowTrackSize;
                    var cap = new Size(Math.Min(tracking.Width, 660) - 50, Math.Min(tracking.Height, 500) - 50);
                    InstallerTestWindow.CapWindow(form, cap);
                    form.Controls.Add(footer);
                    form.Show();
                    var requested = new Size(900, 650);
                    form.ClientSize = requested;
                    Assert.AreEqual(cap, InstallerTestWindow.Bounds(form).Size, "A normal resize must hit the per-window cap.");
                    Console.WriteLine($"Desktop: {Screen.PrimaryScreen.Bounds.Size}; working area: {Screen.PrimaryScreen.WorkingArea.Size}; maximum tracking: {tracking}; per-window cap: {cap}.");
                    InstallerTestWindow.Resize(form, requested, clientSize: true);
                    Assert.AreEqual(requested.Height, footer.Bottom, "WinForms must lay out children again at the exact size.");
                    Assert.AreEqual(requested.Width, footer.Width);
                }
            });
        }

        [TestMethod]
        public void StaWatchdog_FailsABlockedActionWithoutRetryingIt()
        {
            var release = new TaskCompletionSource<bool>();
            var finished = new TaskCompletionSource<bool>();
            var attempts = 0;
            try
            {
                var failure = Assert.ThrowsException<AssertFailedException>(() => RunOnSta(() =>
                {
                    Interlocked.Increment(ref attempts);
                    // Bound the fixture itself so a broken watchdog cannot hang this regression test.
                    release.Task.Wait(TimeSpan.FromSeconds(10));
                    finished.TrySetResult(true);
                }, TimeSpan.FromMilliseconds(250)));

                StringAssert.Contains(failure.Message, nameof(StaWatchdog_FailsABlockedActionWithoutRetryingIt));
                StringAssert.Contains(failure.Message, "STA phase:");
                StringAssert.Contains(failure.Message, "visible top-level windows:");
            }
            finally
            {
                release.TrySetResult(true);
                Assert.IsTrue(finished.Task.Wait(TimeSpan.FromSeconds(120)), "The synthetic blocked action must be released.");
            }
            Assert.AreEqual(1, attempts);
        }

        [DataTestMethod]
        [DataRow(560, 480, 1.0f)]
        [DataRow(480, 360, 1.0f)]
        [DataRow(900, 650, 1.5f)]
        [DataRow(1028, 620, 2.0f)]
        public void DatabaseUpgrade_ActionsStayVisibleAndContentRemainsReachable(int width, int height, float scale)
        {
            RunOnSta(() =>
            {
                using (var form = new DatabaseUpgradeForm())
                {
                    form.StartPosition = FormStartPosition.Manual;
                    form.Location = new Point(-3000, -3000);
                    InstallerTestWindow.Show(form);
                    if (scale != 1.0f)
                    {
                        form.Scale(new SizeF(scale, scale));
                        foreach (var control in form.Controls.Cast<Control>())
                            control.Font = new Font(control.Font.FontFamily, control.Font.Size * scale);
                    }
                    var confirm = Find<CheckBox>(form, "chkConfirm");
                    var upgrade = Find<Button>(form, "btnUpgrade");
                    var close = Find<Button>(form, "btnCancel");
                    Assert.IsFalse(upgrade.Enabled, "Opening the dialog must not bypass confirmation.");
                    foreach (var size in new[] { new Size(width, height), new Size(width + 200, height + 200), new Size(width, height) })
                    {
                        // The scaled minimum can exceed the first viewport. Apply the same minimum-size adjustment as on a small screen.
                        FitToWorkingArea(form, new Rectangle(form.Location, InstallerTestWindow.WindowSizeForClient(form, size)));
                        InstallerTestWindow.Resize(form, size, clientSize: true);
                        foreach (var control in new Control[] { confirm, upgrade, close })
                        {
                            var bounds = form.RectangleToClient(control.Parent.RectangleToScreen(control.Bounds));
                            Assert.IsTrue(form.ClientRectangle.Contains(bounds),
                                control.Name + " must stay entirely inside the dialog: " + bounds);
                            Assert.IsTrue(control.Height >= control.GetPreferredSize(new Size(control.Width, 0)).Height,
                                control.Name + " must not clip its text.");
                        }
                        var viewport = Find<Panel>(form, "upgradeViewport");
                        foreach (var name in new[] { "txtConnectionString", "txtEntraSecret", "txtLog" })
                        {
                            var field = Find<TextBox>(form, name);
                            viewport.ScrollControlIntoView(field);
                            Application.DoEvents();
                            var bounds = viewport.RectangleToClient(field.Parent.RectangleToScreen(field.Bounds));
                            Assert.IsTrue(viewport.ClientRectangle.Contains(bounds),
                                name + " must be reachable by scrolling: field=" + bounds + "; viewport=" + viewport.ClientRectangle
                                + "; group=" + field.Parent.Bounds + "; scroll=" + viewport.AutoScrollPosition);
                            Assert.IsTrue(field.Width >= 100, name + " must retain a usable editing width.");
                        }
                        Assert.IsFalse(viewport.HorizontalScroll.Visible, "The dialog must not require horizontal scrolling.");
                        var footer = Find<TableLayoutPanel>(form, "upgradeFooter");
                        Assert.IsFalse(viewport.Bounds.IntersectsWith(footer.Bounds), "Scrolling must not obscure the actions.");
                    }
                    Find<TextBox>(form, "txtConnectionString").Text =
                        "data source=contoso.database.windows.net;initial catalog=Analytics;";
                    Assert.IsTrue(Find<GroupBox>(form, "grpEntra").Enabled);
                    confirm.Checked = true;
                    Assert.IsTrue(upgrade.Enabled);
                    var setLoading = typeof(DatabaseUpgradeForm).GetMethod("SetLoadingState", BindingFlags.Instance | BindingFlags.NonPublic);
                    setLoading.Invoke(form, new object[] { true });
                    Assert.IsFalse(upgrade.Enabled);
                    Assert.IsTrue(close.Enabled, "Read-only autodetection must remain abandonable.");
                    var progress = Find<ProgressBar>(form, "progressBar");
                    Assert.IsTrue(form.ClientRectangle.Contains(form.RectangleToClient(progress.Parent.RectangleToScreen(progress.Bounds))));
                    setLoading.Invoke(form, new object[] { false });
                    Assert.IsTrue(upgrade.Enabled);
                    Assert.IsTrue(upgrade.Focus(), "The upgrade action must remain keyboard-reachable.");
                    var directory = Environment.GetEnvironmentVariable("INSTALLER_PREVIEW_DIR");
                    if (!string.IsNullOrEmpty(directory))
                    {
                        using (var image = new Bitmap(form.Width, form.Height))
                        {
                            form.DrawToBitmap(image, new Rectangle(Point.Empty, form.Size));
                            image.Save(System.IO.Path.Combine(directory, $"schema-upgrade-{width}-{height}.png"));
                        }
                    }
                    close.PerformClick();
                    Assert.IsFalse(form.Visible, "The visible Close action must still work.");
                }
            });
        }

        [DataTestMethod]
        [DataRow(null)]
        [DataRow("  preserved invalid disabled value  ")]
        public void HealthMonitoring_DisabledEmailRoundTripsWithoutNormalisation(string email)
        {
            RunOnSta(() =>
            {
                using (var page = new AzurePaaSConfigControl())
                {
                    page.HealthMonitoring = new Common.Entities.Installer.HealthMonitoringConfig
                    {
                        Enabled = false, NotificationEmail = email, MissingHeartbeatMinutes = -123
                    };
                    Assert.AreEqual(email, page.HealthMonitoring.NotificationEmail);
                    Assert.AreEqual(-123, page.HealthMonitoring.MissingHeartbeatMinutes);
                    Assert.AreEqual(0, page.HealthMonitoring.ValidatInputAndGetErrors().Count);
                }
            });
        }
        [DataTestMethod]
        [DataRow(false, 0)]
        [DataRow(false, int.MinValue)]
        [DataRow(true, 14)]
        [DataRow(true, 1441)]
        public void HealthMonitoring_OutOfRangeSavedThresholdLoadsWithoutLosingValidation(bool enabled, int minutes)
        {
            RunOnSta(() =>
            {
                using (var wizard = new InstallSPOSitesControl())
                {
                    var config = SolutionInstallConfig.NewConfig();
                    config.HealthMonitoring.Enabled = enabled;
                    config.HealthMonitoring.NotificationEmail = "operator@contoso.example";
                    config.HealthMonitoring.MissingHeartbeatMinutes = minutes;
                    wizard.ConfigureUI(config);
                    var settings = wizard.GetConfigurationState().HealthMonitoring;
                    Assert.AreEqual(minutes, settings.MissingHeartbeatMinutes, "Opening a config must not silently change it.");
                    Assert.AreEqual(enabled, settings.Enabled);
                    Assert.AreEqual(enabled ? 1 : 0, settings.ValidatInputAndGetErrors().Count);
                }
            });
        }

        [DataTestMethod]
        [DataRow(600, 500, 1.0f, false)]
        [DataRow(900, 750, 1.5f, false)]
        [DataRow(1200, 1000, 2.0f, false)]
        [DataRow(600, 500, 1.0f, true)]
        [DataRow(900, 750, 1.5f, true)]
        [DataRow(1200, 1000, 2.0f, true)]
        public void HealthMonitoring_FieldsAndNoticeRemainReachable_WhenResizedOrScaled(int width, int height, float scale, bool expanded)
        {
            RunOnSta(() =>
            {
                using (var page = new AzurePaaSConfigControl())
                using (var host = ShowControl(page, new Size(width, height)))
                {
                    page.HealthMonitoring = new Common.Entities.Installer.HealthMonitoringConfig
                    {
                        Enabled = true, NotificationEmail = "operator@contoso.example"
                    };
                    if (scale != 1.0f)
                    {
                        page.Scale(new SizeF(scale, scale));
                        page.Font = new Font(page.Font.FontFamily, page.Font.Size * scale);
                        Application.DoEvents();
                    }
                    if (expanded)
                    {
                        ClickLink(Find<LinkLabel>(page, "lnkHealthDetails"));
                        Application.DoEvents();
                    }
                    var content = Find<TableLayoutPanel>(page, "insightsServiceContent");
                    var fields = new Control[]
                    {
                        Find<CheckBox>(page, "chkHealthMonitoring"),
                        Find<TextBox>(page, "txtHealthEmail"),
                        Find<NumericUpDown>(page, "numHealthMinutes")
                    };
                    foreach (var field in fields)
                    {
                        page.ScrollControlIntoView(field);
                        Application.DoEvents();
                        Assert.IsTrue(page.ClientRectangle.IntersectsWith(page.RectangleToClient(
                            field.Parent.RectangleToScreen(field.Bounds))), field.Name + " must remain reachable by scrolling.");
                    }
                    Assert.IsFalse(page.HorizontalScroll.Visible, "Hosting settings must not require horizontal scrolling.");
                    var check = (CheckBox)fields[0];
                    Assert.IsTrue(check.Width >= check.GetPreferredSize(check.Size).Width, "Alert opt-in must not clip.");
                    var notice = content.Controls.OfType<Label>().Last();
                    Assert.IsTrue(notice.AutoSize, "Cost and health limitations must wrap.");
                    CaptureHealthPreview(host, width, height, expanded ? "expanded-fields" : "fields");
                    page.ScrollControlIntoView(notice);
                    Application.DoEvents();
                    Assert.IsTrue(page.ClientRectangle.IntersectsWith(page.RectangleToClient(
                        notice.Parent.RectangleToScreen(notice.Bounds))), "The expanded cost/coverage notice must be reachable.");
                    Assert.IsFalse(page.HorizontalScroll.Visible);
                    CaptureHealthPreview(host, width, height, expanded ? "expanded-notice" : "notice");
                    var helper = Find<Label>(page, "lblHealthThresholdHelp");
                    Assert.IsTrue(helper.Height >= helper.GetPreferredSize(new Size(helper.Width, 0)).Height,
                        "The heartbeat explanation must wrap without clipping.");
                    if (expanded)
                    {
                        var details = Find<TableLayoutPanel>(page, "healthMonitoringDetails");
                        foreach (var label in details.Controls.OfType<Label>())
                            Assert.IsTrue(label.Height >= label.GetPreferredSize(new Size(label.Width, 0)).Height,
                                "Monitoring help must not clip: " + label.Text);
                        page.ScrollControlIntoView(Find<LinkLabel>(page, "lnkHealthWiki"));
                        Application.DoEvents();
                        Assert.IsFalse(page.HorizontalScroll.Visible);
                        CaptureHealthPreview(host, width, height, "expanded-guide");
                    }
                }
            });
        }

        [TestMethod]
        public void HealthMonitoring_HelpWorksWhenDisabled_WithoutChangingConfiguration()
        {
            RunOnSta(() =>
            {
                using (var page = new AzurePaaSConfigControl())
                using (var host = ShowControl(page, new Size(800, 650)))
                {
                    page.HealthMonitoring = new Common.Entities.Installer.HealthMonitoringConfig
                    {
                        Enabled = false, NotificationEmail = "operator@contoso.example", MissingHeartbeatMinutes = 30
                    };
                    var minutes = Find<NumericUpDown>(page, "numHealthMinutes");
                    StringAssert.Contains(minutes.AccessibleDescription, "no heartbeat");
                    StringAssert.Contains(minutes.AccessibleDescription, "every 5 minutes");
                    var link = Find<LinkLabel>(page, "lnkHealthDetails");
                    var details = Find<TableLayoutPanel>(page, "healthMonitoringDetails");
                    Assert.IsFalse(details.Visible);
                    Assert.IsTrue(link.Enabled, "Help must remain available when monitoring is disabled.");
                    ClickLink(link);
                    Assert.IsTrue(details.Visible);
                    Assert.IsTrue(Find<LinkLabel>(details, "lnkHealthWiki").TabStop,
                        "The documentation link must be reachable by keyboard.");
                    var text = string.Join("\n", details.Controls.OfType<Label>().Select(label => label.Text));
                    StringAssert.Contains(text, "24 hours");
                    StringAssert.Contains(text, "Client-secret expiry is unknown");
                    StringAssert.Contains(text, "Changing this screen alone does not update Azure");
                    ClickLink(link);
                    Assert.IsFalse(details.Visible);
                    Assert.IsTrue(link.Focused || link.CanFocus);
                    Assert.IsFalse(page.HealthMonitoring.Enabled);
                    Assert.AreEqual(30, page.HealthMonitoring.MissingHeartbeatMinutes);
                    Assert.AreEqual("operator@contoso.example", page.HealthMonitoring.NotificationEmail);
                }
            });
        }

        [TestMethod]
        public void TeamsChannelBudget_AdvancedSettingSurvivesWizardAndLegacyConfigReset()
        {
            RunOnSta(() =>
            {
                using (var wizard = new InstallSPOSitesControl())
                {
                    var config = SolutionInstallConfig.NewConfig();
                    config.TeamsMaxChannelsPerTeamPerCycle = 8;
                    wizard.ConfigureUI(config);
                    Assert.AreEqual(8, wizard.GetConfigurationState().TeamsMaxChannelsPerTeamPerCycle);
                    wizard.ConfigureUI(SolutionInstallConfig.NewConfig());
                    Assert.AreEqual(0, wizard.GetConfigurationState().TeamsMaxChannelsPerTeamPerCycle);
                }
            });
        }

        [TestMethod]
        public void ConversationContent_SavedSettingsSurviveTheWizard()
        {
            RunOnSta(() =>
            {
                using (var wizard = new InstallSPOSitesControl())
                {
                    var config = SolutionInstallConfig.NewConfig();
                    config.ConversationContent.FullCaptureEnabled = true;
                    config.ConversationContent.RetentionDays = 14;
                    wizard.ConfigureUI(config);
                    var state = wizard.GetConfigurationState().ConversationContent;
                    Assert.IsTrue(state.FullCaptureEnabled);
                    Assert.AreEqual(14, state.RetentionDays);
                    wizard.ConfigureUI(SolutionInstallConfig.NewConfig());
                    Assert.IsFalse(wizard.GetConfigurationState().ConversationContent.FullCaptureEnabled);
                }
            });
        }

        /// <summary>The Overview at the main window's default client size and its minimum window size: what is kept and who
        /// can read it are separate rows, so neither ends in an ellipsis, and every row shows its full text on hover.</summary>
        [DataTestMethod]
        [DataRow(1180, 800, true)]
        [DataRow(1000, 680, false)]
        public void Overview_ConversationContentRowsFitWithoutEllipsis_AndEveryRowHasItsTooltip(int width, int height, bool clientSize)
        {
            RunOnSta(() =>
            {
                using (var form = ShowWizardInMainWindow(new Size(width, height), clientSize))
                {
                    var wizard = Find<InstallSPOSitesControl>(form, "installSPOSitesControl");
                    var navigator = Find<TreeView>(wizard, "navigator");
                    var facts = Find<ListView>(wizard, "configurationFacts");
                    foreach (var historyOn in new[] { true, false })
                    {
                        foreach (var content in ConversationContentStates())
                        {
                            var config = SolutionInstallConfig.NewConfig();
                            config.ConversationContent = content;
                            config.SolutionConfig.ImportTaskSettings.CopilotInteractionHistory = historyOn;
                            wizard.ConfigureUI(config);
                            navigator.SelectedNode = navigator.Nodes.Find("tabTargets", true).Single();
                            navigator.SelectedNode = navigator.Nodes.Find("tabOverview", true).Single();
                            Application.DoEvents();
                            AssertConversationRowsFit(facts, content, historyOn, $"Overview at {width}x{height}");
                        }
                    }
                }
            });
        }

        [TestMethod]
        public void DeploymentReview_ConversationContentRowsFitWithoutEllipsis_AtDefaultAndMinimumSize()
        {
            RunOnSta(() =>
            {
                foreach (var historyOn in new[] { true, false })
                {
                    foreach (var content in ConversationContentStates())
                    {
                        var config = SolutionInstallConfig.NewConfig();
                        config.ConversationContent = content;
                        config.SolutionConfig.ImportTaskSettings.CopilotInteractionHistory = historyOn;
                        using (var review = ShowReviewAtItsDesignedSize(config, "Web traffic"))
                        {
                            var facts = Find<ListView>(review, "reviewFacts");
                            AssertConversationRowsFit(facts, content, historyOn, "Review dialog at its default size");
                            InstallerTestWindow.Resize(review, InstallerTestWindow.ReviewMinimumSize, clientSize: false);
                            AssertConversationRowsFit(facts, content, historyOn, "Review dialog at its minimum size");
                        }
                    }
                }
            });
        }

        /// <summary>Off, summaries, full capture, and both; kept content uses the longest retention period allowed.</summary>
        private static Common.Entities.Installer.ConversationContentInstallConfig[] ConversationContentStates()
        {
            const int longest = Common.Entities.ConversationContent.ConversationContentSettings.MaxRetentionDays;
            return new[]
            {
                new Common.Entities.Installer.ConversationContentInstallConfig(),
                new Common.Entities.Installer.ConversationContentInstallConfig { SummariesEnabled = true, RetentionDays = longest },
                new Common.Entities.Installer.ConversationContentInstallConfig { FullCaptureEnabled = true, RetentionDays = longest },
                new Common.Entities.Installer.ConversationContentInstallConfig { FullCaptureEnabled = true, SummariesEnabled = true, RetentionDays = longest }
            };
        }

        /// <summary>A Details-view cell wider than its column is drawn with an ellipsis. 12 px is the cell's own text margin.
        /// Capture runs only inside the interaction-history import, so with that workload deselected kept content is shown as
        /// configured but not captured.</summary>
        private static void AssertConversationRowsFit(ListView facts, Common.Entities.Installer.ConversationContentInstallConfig content,
            bool historyOn, string where)
        {
            where += content.FullCaptureEnabled ? content.SummariesEnabled ? " (both" : " (full" : content.SummariesEnabled ? " (summaries" : " (off";
            where += historyOn ? ", history import on)" : ", history import off)";
            Assert.IsTrue(facts.ShowItemToolTips, where + ": rows must show their full text on hover.");
            foreach (ListViewItem item in facts.Items)
                Assert.AreEqual(item.Text + ": " + item.SubItems[1].Text, item.ToolTipText, where + ": every row needs its tooltip.");
            var rows = facts.Items.Cast<ListViewItem>().Where(item => item.Text.StartsWith("Conversation ")).ToArray();
            CollectionAssert.AreEqual(new[] { "Conversation content", "Conversation access" }, rows.Select(row => row.Text).ToArray(), where);
            Assert.IsTrue(facts.Columns[0].Width + facts.Columns[1].Width <= facts.ClientSize.Width, where + ": the value column runs past the list.");
            foreach (var row in rows)
            {
                var text = row.SubItems[1].Text;
                var needed = TextRenderer.MeasureText(text, facts.Font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width + 12;
                Assert.IsTrue(needed <= facts.Columns[1].Width,
                    $"{where}: '{text}' needs {needed}px but its column is {facts.Columns[1].Width}px, so it ends in an ellipsis.");
            }
            var kept = content.FullCaptureEnabled
                ? content.SummariesEnabled ? "Full prompts and responses, and response summaries" : "Full prompts and responses"
                : content.SummariesEnabled ? "Response summaries only" : null;
            Assert.AreEqual(kept == null ? "New capture off; earlier content readable until it expires"
                : !historyOn ? "Configured, but history import is off: no new capture" : $"{kept}; kept {content.RetentionDays} days",
                rows[0].SubItems[1].Text, where);
            // Switching capture off deletes nothing and takes no access away, so the same roles read earlier content until it expires.
            Assert.AreEqual("Portal.ConversationContent or conversation_content_reader", rows[1].SubItems[1].Text, where);
        }

        [TestMethod]
        public void HealthMonitoring_RoundTripsThroughWizard_AndOptOutDisablesFields()
        {
            RunOnSta(() =>
            {
                using (var wizard = new InstallSPOSitesControl())
                {
                    var config = SolutionInstallConfig.NewConfig();
                    config.HealthMonitoring.NotificationEmail = "operator@contoso.example";
                    config.HealthMonitoring.MissingHeartbeatMinutes = 30;
                    wizard.ConfigureUI(config);
                    Assert.IsTrue(Find<TextBox>(wizard, "txtHealthEmail").Enabled);
                    Assert.IsTrue(Find<NumericUpDown>(wizard, "numHealthMinutes").Enabled);
                    var roundTrip = wizard.GetConfigurationState();
                    Assert.IsTrue(roundTrip.HealthMonitoring.Enabled);
                    Assert.AreEqual("operator@contoso.example", roundTrip.HealthMonitoring.NotificationEmail);
                    Assert.AreEqual(30, roundTrip.HealthMonitoring.MissingHeartbeatMinutes);
                    Find<CheckBox>(wizard, "chkHealthMonitoring").Checked = false;
                    Assert.IsFalse(Find<TextBox>(wizard, "txtHealthEmail").Enabled);
                    Assert.IsFalse(Find<NumericUpDown>(wizard, "numHealthMinutes").Enabled);
                    Assert.IsFalse(wizard.GetConfigurationState().HealthMonitoring.Enabled);
                }
            });
        }

        [TestMethod]
        public void Welcome_ExplainsConfigurationDoesNotDeploy_AndRetainsRiskAcknowledgement()
        {
            RunOnSta(() =>
            {
                using (var form = new MainForm())
                {
                    var welcome = Find<GroupBox>(form, "grpStart");
                    var start = Find<Button>(welcome, "btnStartInstall");
                    var disclaimer = Find<CheckBox>(welcome, "chkDisclaimer");
                    disclaimer.Checked = true;
                    disclaimer.Checked = false;
                    Assert.IsFalse(start.Enabled);
                    disclaimer.Checked = true;
                    Assert.IsTrue(start.Enabled);
                    StringAssert.Contains(start.Text, "Configure solution");
                    StringAssert.Contains(Find<Label>(welcome, "lblInstallDesc").Text, "does not start installation");
                    Assert.IsNull(form.AcceptButton, "Enter must not become an installation shortcut.");
                    Assert.AreEqual(DockStyle.Fill, Find<TableLayoutPanel>(form, "welcomeLayout").Dock);
                    Assert.IsTrue(Find<Label>(form, "lblIntroText").AutoSize);
                    Assert.IsTrue(Find<Label>(welcome, "label1").AutoSize);
                    Assert.AreEqual(DockStyle.Fill, Find<InstallSPOSitesControl>(form, "installSPOSitesControl").Dock);
                }
            });
        }

        [TestMethod]
        public void MainWindow_MinimumSizeKeepsWelcomeAndDeploymentActionsVisible()
        {
            RunOnSta(() =>
            {
                using (var form = CreateMainWindow())
                {
                    InstallerTestWindow.Show(form);
                    InstallerTestWindow.Resize(form, InstallerTestWindow.MainMinimumSize, clientSize: false);
                    var welcome = Find<GroupBox>(form, "grpStart");
                    var welcomeLayout = Find<TableLayoutPanel>(welcome, "welcomeLayout");
                    Assert.IsTrue(welcomeLayout.ClientRectangle.Contains(Find<Button>(welcome, "btnStartInstall").Bounds));
                    var page = Find<InstallSolutionControl>(form, "installSolutionControl1");
                    var installs = 0;
                    page.Install += (sender, args) => installs++;
                    Find<CheckBox>(welcome, "chkDisclaimer").Checked = true;
                    Find<Button>(welcome, "btnStartInstall").PerformClick();
                    Assert.AreEqual(0, installs, "Entering the wizard must not start deployment.");
                    var navigator = Find<TreeView>(form, "navigator");
                    navigator.SelectedNode = navigator.Nodes.Find("tabInstall", true).Single();
                    Application.DoEvents();
                    var layout = Find<TableLayoutPanel>(page, "installLayout");
                    var log = Find<ListView>(page, "lstLog");
                    var actions = Find<FlowLayoutPanel>(page, "actionLayout");
                    Assert.IsTrue(layout.ClientRectangle.Contains(actions.Bounds));
                    var logBounds = layout.RectangleToClient(log.Parent.RectangleToScreen(log.Bounds));
                    Assert.IsTrue(layout.ClientRectangle.Contains(logBounds));
                    Assert.IsTrue(log.Height >= 100, "The minimum window size must leave a useful log viewport.");
                    Assert.IsFalse(logBounds.IntersectsWith(actions.Bounds), "The log must not extend underneath the actions.");
                    var wizard = Find<InstallSPOSitesControl>(form, "installSPOSitesControl");
                    Assert.IsFalse(Find<TableLayoutPanel>(wizard, "workspaceLayout").Bounds
                        .IntersectsWith(Find<TableLayoutPanel>(wizard, "navigationLayout").Bounds));
                }
            });
        }

        [TestMethod]
        public void Navigation_BackNextAndStepCountsFollowVisiblePages_WithoutChangingConfiguration()
        {
            RunOnSta(() =>
            {
                using (var wizard = new InstallSPOSitesControl())
                using (var host = ShowControl(wizard, new Size(1100, 750)))
                {
                    var config = SolutionInstallConfig.NewConfig();
                    config.SolutionConfig.ImportTaskSettings.WebTraffic = false;
                    config.SolutionConfig.ImportTaskSettings.ActivityLog = false;
                    wizard.ConfigureUI(config);
                    var navigator = Find<TreeView>(wizard, "navigator");
                    var back = Find<Button>(wizard, "btnBack");
                    var next = Find<Button>(wizard, "btnNext");
                    var step = Find<Label>(wizard, "lblStep");
                    Assert.IsFalse(back.Enabled);
                    Assert.IsTrue(next.Enabled);
                    Assert.AreEqual($"Step 1 of {Nodes(navigator).Length}: Overview", step.Text);
                    Assert.AreEqual("&Next: Workloads", next.Text);
                    next.PerformClick();
                    Assert.AreEqual("tabTargets", navigator.SelectedNode.Name);
                    Assert.IsTrue(back.Enabled);
                    back.PerformClick();
                    Assert.AreEqual("tabOverview", navigator.SelectedNode.Name);

                    config.SolutionConfig.ImportTaskSettings.WebTraffic = true;
                    wizard.ConfigureUI(config);
                    Assert.AreEqual($"Step 1 of {Nodes(navigator).Length}: Overview", step.Text);
                    Assert.AreEqual(1, navigator.Nodes.Find("tabSharePoint", true).Length);
                    navigator.SelectedNode = navigator.Nodes.Find("tabSharePoint", true).Single();
                    Assert.AreEqual("&Next: Release && packages", next.Text);
                    next.PerformClick();
                    Assert.AreEqual("tabSources", navigator.SelectedNode.Name);
                    Assert.AreEqual("&Next: Review && deploy", next.Text);
                    next.PerformClick();
                    Assert.AreEqual("tabInstall", navigator.SelectedNode.Name);
                    Assert.IsFalse(next.Enabled);
                    Assert.IsTrue(back.Enabled);
                    Assert.AreEqual($"Step {Nodes(navigator).Length} of {Nodes(navigator).Length}: Review & deploy", step.Text);
                    back.PerformClick();
                    Assert.AreEqual("tabSources", navigator.SelectedNode.Name);
                    Assert.IsTrue(wizard.GetConfigurationState().SolutionConfig.ImportTaskSettings.WebTraffic);
                    Assert.AreEqual(config.ConfigSchemaVersion, wizard.GetConfigurationState().ConfigSchemaVersion);
                }
            });
        }

        [TestMethod]
        public void Navigation_WorkingStateDisablesBothDirections_AndRestoresThem()
        {
            RunOnSta(() =>
            {
                using (var form = new MainForm())
                {
                    var wizard = Find<InstallSPOSitesControl>(form, "installSPOSitesControl");
                    var navigator = Find<TreeView>(wizard, "navigator");
                    navigator.SelectedNode = navigator.Nodes.Find("tabCredentials", true).Single();
                    var setState = typeof(InstallSPOSitesControl).GetMethod("SetFormGUIState",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    setState.Invoke(wizard, new object[] { AppWaitState.Working });
                    Assert.IsFalse(Find<Button>(wizard, "btnBack").Enabled);
                    Assert.IsFalse(Find<Button>(wizard, "btnNext").Enabled);
                    navigator.SelectedNode = navigator.Nodes.Find("tabTargets", true).Single();
                    Assert.AreEqual("tabCredentials", navigator.SelectedNode.Name, "A running operation must block direct sidebar navigation.");
                    setState.Invoke(wizard, new object[] { AppWaitState.Ready });
                    Assert.IsTrue(Find<Button>(wizard, "btnBack").Enabled);
                    Assert.IsTrue(Find<Button>(wizard, "btnNext").Enabled);
                }
            });
        }

        [DataTestMethod]
        [DataRow(600, 500, 1.0f)]
        [DataRow(900, 620, 1.0f)]
        [DataRow(900, 750, 1.5f)]
        [DataRow(1200, 1000, 2.0f)]
        [DataRow(1028, 749, 2.0f)]
        public void InstallPage_OptionsAndActionsDoNotOverlap_WhenResizedOrScaled(int width, int height, float scale)
        {
            RunOnSta(() =>
            {
                using (var page = new InstallSolutionControl())
                using (var host = ShowControl(page, new Size(width, height)))
                {
                    var layout = Find<TableLayoutPanel>(page, "installLayout");
                    if (scale != 1.0f)
                    {
                        page.Scale(new SizeF(scale, scale));
                        layout.Font = new Font(layout.Font.FontFamily, layout.Font.Size * scale);
                        Application.DoEvents();
                    }
                    var options = Find<TableLayoutPanel>(page, "tasksLayout");
                    var checkboxes = options.Controls.Cast<CheckBox>().OrderBy(control => control.Top).ToArray();
                    for (var i = 0; i < checkboxes.Length; i++)
                    {
                        Assert.IsTrue(options.ClientRectangle.Contains(checkboxes[i].Bounds), checkboxes[i].Name);
                        Assert.IsTrue(checkboxes[i].Height >= checkboxes[i].GetPreferredSize(checkboxes[i].Size).Height,
                            checkboxes[i].Name + " text must not clip.");
                        if (i > 0) Assert.IsFalse(checkboxes[i].Bounds.IntersectsWith(checkboxes[i - 1].Bounds));
                    }
                    var log = Find<ListView>(page, "lstLog");
                    var actions = Find<FlowLayoutPanel>(page, "actionLayout");
                    Assert.IsTrue(log.Height >= 100, $"Log viewport must retain 100px; actual={log.Bounds}, layout={layout.Bounds}, actions={actions.Bounds}.");
                    var operations = Find<OperationCentreControl>(page, "operationCentre");
                    Assert.IsTrue(operations.MinimumSize.Height >= 100 + log.Margin.Vertical,
                        "The outer percent row must enforce enough height for its nested viewport.");
                    var logBounds = layout.RectangleToClient(log.Parent.RectangleToScreen(log.Bounds));
                    Assert.IsFalse(logBounds.IntersectsWith(actions.Bounds),
                        $"Log={logBounds}; parent={log.Parent.Bounds}; actions={actions.Bounds}; rows={string.Join(",", layout.GetRowHeights())}");
                    Assert.IsTrue(layout.ClientRectangle.Contains(actions.Bounds), "Action buttons must stay reachable.");
                    var buttons = actions.Controls.Cast<Button>().Where(button => button.Visible).ToArray();
                    foreach (var button in buttons)
                    {
                        Assert.IsTrue(actions.ClientRectangle.Contains(button.Bounds), button.Name);
                        Assert.IsTrue(button.Width >= button.GetPreferredSize(button.Size).Width,
                            button.Name + " text must not clip.");
                    }
                    foreach (var left in buttons)
                    foreach (var right in buttons.Where(button => button != left))
                        Assert.IsFalse(left.Bounds.IntersectsWith(right.Bounds));
                    Assert.AreEqual(4, checkboxes.Length);
                    Assert.IsTrue(Find<Label>(page, "lblDeploymentNotice").AutoSize);
                    Assert.AreEqual(0, log.Items.Count, "Designer placeholder messages must be cleared on load.");
                }
            });
        }

        [TestMethod]
        public void InstallPage_RunningAndCancellationKeepLogAvailable_AndDoNotChangeTasks()
        {
            RunOnSta(() =>
            {
                using (var page = new InstallSolutionControl())
                using (var host = ShowControl(page, new Size(800, 600)))
                {
                    page.TasksConfig = new InstallTasksConfig
                    {
                        InstallLatestSolutionContent = true,
                        UpgradeSchema = true,
                        OpenAdminSitePostInstall = false
                    };
                    page.AllowTelemetry = true;
                    var installs = 0;
                    var tests = 0;
                    var cancellations = 0;
                    page.Install += (sender, args) => installs++;
                    page.TestConfig += (sender, args) => tests++;
                    page.CancelRequested += (sender, args) => cancellations++;
                    Find<Button>(page, "btnRunTests").PerformClick();
                    Assert.AreEqual(1, tests);
                    Assert.AreEqual(0, installs, "Testing must not raise the deployment event.");
                    Find<Button>(page, "btnInstall").PerformClick();
                    Assert.AreEqual(1, installs);
                    page.SetRunningState(true);
                    Assert.IsFalse(Find<Button>(page, "btnInstall").Visible);
                    Assert.IsFalse(Find<Button>(page, "btnRunTests").Enabled);
                    Assert.IsFalse(Find<GroupBox>(page, "grpTasks").Enabled);
                    Assert.IsTrue(Find<ListView>(page, "lstLog").Enabled);
                    Assert.IsTrue(Find<Button>(page, "btnCopyLog").Enabled);
                    var cancel = Find<Button>(page, "btnCancel");
                    Assert.IsTrue(cancel.Visible);
                    Assert.IsTrue(cancel.Enabled);
                    cancel.PerformClick();
                    cancel.PerformClick();
                    Assert.AreEqual(1, cancellations);
                    page.SetRunningState(false);
                    Assert.IsFalse(cancel.Visible);
                    Assert.IsTrue(Find<Button>(page, "btnInstall").Visible);
                    Assert.IsTrue(Find<Button>(page, "btnRunTests").Enabled);
                    Assert.IsTrue(Find<GroupBox>(page, "grpTasks").Enabled);
                    Assert.IsTrue(page.TasksConfig.InstallLatestSolutionContent);
                    Assert.IsTrue(page.TasksConfig.UpgradeSchema);
                    Assert.IsFalse(page.TasksConfig.OpenAdminSitePostInstall);
                    Assert.IsTrue(page.AllowTelemetry);
                }
            });
        }

        /// <summary>The alert email has its own row, so neither health alert row ends in an ellipsis on the Overview at the main
        /// window's default client size or its minimum window size (release audit F3).</summary>
        /// <remarks>net10: main's second row is 1000x680, the main window's minimum size with .NET Framework's default font.
        /// .NET 10's default, Segoe UI 9pt, scales the window's client area by 7/6 x 15/13, so its minimum size is 1164x779,
        /// and at 1000 px wide the value column is 420 px, 30 px short of the longest alert state. The row asks for the .NET 10
        /// minimum size; on a runner whose screen is too small for it, Windows gives the window the largest size it allows. A
        /// screen too small for that minimum also shrinks the minimum itself, to about 1022x720 on a 1024x768 screen, where the
        /// column is 442 px and the longest state does end in an ellipsis.</remarks>
        [DataTestMethod]
        [DataRow(1180, 800, true)]
        [DataRow(1164, 779, false)]
        public void Overview_HealthAlertRowsFitWithoutEllipsis(int width, int height, bool clientSize)
        {
            RunOnSta(() =>
            {
                using (var form = ShowWizardInMainWindow(new Size(width, height), clientSize))
                {
                    var wizard = Find<InstallSPOSitesControl>(form, "installSPOSitesControl");
                    var facts = Find<ListView>(wizard, "configurationFacts");
                    foreach (var alerts in HealthAlertStates())
                    {
                        var config = SolutionInstallConfig.NewConfig();
                        ApplyHealthAlerts(config, alerts);
                        wizard.ConfigureUI(config);
                        ShowWizardPage(wizard, "tabTargets");
                        ShowWizardPage(wizard, "tabOverview");
                        AssertFactsFit(facts, $"Overview at {width}x{height}, alerts {Describe(alerts)}", "Default health alerts", "Health alert email");
                    }
                }
            });
        }

        /// <summary>The review dialog shares the Overview's rows (release audit F4).</summary>
        [TestMethod]
        public void DeploymentReview_HealthAlertRowsFit_AtDefaultAndMinimumSize()
        {
            RunOnSta(() =>
            {
                foreach (var alerts in HealthAlertStates())
                {
                    var config = SolutionInstallConfig.NewConfig();
                    ApplyHealthAlerts(config, alerts);
                    ForReviewAtDefaultAndMinimumSize(config, (facts, where) =>
                        AssertFactsFit(facts, $"{where}, alerts {Describe(alerts)}", "Default health alerts", "Health alert email"));
                }
            });
        }

        /// <summary>The App Service plan row keeps the plan name and a short note (release audit F5).</summary>
        [TestMethod]
        public void DeploymentReview_AppServicePlanRowFits_AtDefaultAndMinimumSize()
        {
            RunOnSta(() =>
            {
                var config = SolutionInstallConfig.NewConfig();
                config.AppServicePlanName = "asp-contoso-analytics-insights-prod-weu1";
                ForReviewAtDefaultAndMinimumSize(config, (facts, where) =>
                {
                    AssertFactsFit(facts, where, "App Service plan");
                    StringAssert.StartsWith(facts.Items.Cast<ListViewItem>().Single(item => item.Text == "App Service plan").SubItems[1].Text,
                        config.AppServicePlanName, where);
                });
            });
        }

        /// <summary>At the review dialog's minimum size, no value the installer writes itself is cut off, whichever networking and
        /// alert options are chosen (release audit F6). Names and URLs that a user types can still be longer; the row's tooltip
        /// shows them in full.</summary>
        [TestMethod]
        public void DeploymentReview_EveryRowOfANewConfigurationFits_AtMinimumSize()
        {
            RunOnSta(() =>
            {
                foreach (var network in new[] { "off", "private", "public" })
                {
                    foreach (var alerts in new[] { true, false })
                    {
                        var config = SolutionInstallConfig.NewConfig();
                        config.NetworkConfig.Enabled = network != "off";
                        config.NetworkConfig.AllowPublicAccess = network == "public";
                        config.HealthMonitoring.Enabled = alerts;
                        using (var review = ShowReviewAtItsDesignedSize(config))
                        {
                            InstallerTestWindow.Resize(review, InstallerTestWindow.ReviewMinimumSize, clientSize: false);
                            var facts = Find<ListView>(review, "reviewFacts");
                            AssertFactsFit(facts, $"Review dialog at its minimum size, network {network}, alerts {(alerts ? "on" : "off")}",
                                facts.Items.Cast<ListViewItem>().Select(item => item.Text).Distinct().ToArray());
                        }
                    }
                }
            });
        }

        /// <summary>A wrapped grid cell cuts a word wider than its column off without an ellipsis, and a permission name or a host
        /// such as management.azure.com is one word. Every column, and its heading, stays at least as wide as its longest word
        /// at the main window's default and minimum sizes, without pushing the grid into horizontal scrolling (release audit
        /// F7). With much larger text, one wide column must not squeeze another into cutting words; the grid scrolls instead.</summary>
        [DataTestMethod]
        [DataRow(1180, 800, true, 1f)]
        [DataRow(1000, 680, false, 1f)]
        [DataRow(1000, 680, false, 1.5f)]
        public void Prerequisites_NoColumnCutsAWordInHalf(int width, int height, bool clientSize, float fontScale)
        {
            RunOnSta(() =>
            {
                var config = SolutionInstallConfig.NewConfig();
                var imports = config.SolutionConfig.ImportTaskSettings;
                foreach (var import in imports.GetType().GetProperties()
                    .Where(property => property.PropertyType == typeof(bool) && property.CanWrite && property.GetSetMethod() != null))
                    import.SetValue(imports, true);
                using (var form = ShowWizardInMainWindow(new Size(width, height), clientSize, config))
                {
                    var wizard = Find<InstallSPOSitesControl>(form, "installSPOSitesControl");
                    ShowWizardPage(wizard, "tabPrerequisites");
                    var grid = Find<DataGridView>(wizard, "prerequisiteRequirements");
                    var view = Find<ComboBox>(wizard, "prerequisiteCategory");
                    Assert.AreEqual("What to grant", view.SelectedItem.ToString());
                    view.SelectedItem = view.Items.Cast<object>().Single(item => item.ToString() == "Why, by workload");
                    Application.DoEvents();
                    Assert.AreEqual("Runtime permission", grid.Columns["Requirement"].HeaderText);
                    Assert.IsTrue(grid.Rows.Count > 0);
                    if (fontScale != 1f)
                    {
                        grid.Font = new Font(grid.Font.FontFamily, grid.Font.Size * fontScale, grid.Font.Style);
                        Application.DoEvents();
                    }
                    using (var graphics = grid.CreateGraphics())
                    {
                        foreach (var column in grid.Columns.Cast<DataGridViewColumn>().Where(column => column.Visible))
                        {
                            var heading = column.HeaderCell.InheritedStyle;
                            // A heading loses its padding, 2 px of text margin on each side, up to 2 px of theme margin and its border.
                            DataGridViewCell.MeasureTextHeight(graphics, column.HeaderText, heading.Font ?? grid.Font,
                                column.Width - heading.Padding.Horizontal - 7, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix, out var headingCut);
                            Assert.IsFalse(headingCut, $"At {width}x{height} and text x{fontScale} the {column.Width}px column cuts its heading '{column.HeaderText}' mid-word.");
                            foreach (DataGridViewRow row in grid.Rows)
                            {
                                var cell = row.Cells[column.Index];
                                var style = cell.InheritedStyle;
                                DataGridViewCell.MeasureTextHeight(graphics, Convert.ToString(cell.Value), style.Font ?? grid.Font,
                                    column.Width - style.Padding.Horizontal - 1, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix, out var cut);
                                Assert.IsFalse(cut, $"At {width}x{height} and text x{fontScale} the {column.Width}px '{column.HeaderText}' column cuts '{cell.Value}' mid-word.");
                            }
                        }
                    }
                    if (fontScale == 1f)
                        Assert.IsFalse(grid.Controls.OfType<HScrollBar>().Any(bar => bar.Visible),
                            $"At {width}x{height} the columns' minimum widths pushed the grid into horizontal scrolling.");
                }
            });
        }

        /// <summary>Opening a configuration again, or another one for the same subscription, must not list that subscription
        /// twice: each load creates a new AzureSubscription, and AzureSubscription has no value equality.</summary>
        [TestMethod]
        public void SubscriptionPicker_ReopeningAConfigurationListsItsSubscriptionOnce()
        {
            RunOnSta(() =>
            {
                using (var wizard = new InstallSPOSitesControl())
                using (var host = ShowControl(wizard, new Size(1100, 750)))
                {
                    var id = Guid.Empty.ToString();
                    foreach (var name in new[] { "Contoso subscription (synthetic)", "Contoso subscription (synthetic)", "Contoso subscription, renamed (synthetic)" })
                    {
                        var config = SolutionInstallConfig.NewConfig();
                        config.Subscription = new AzureSubscription(id, name);
                        wizard.ConfigureUI(config);
                    }
                    var picker = Find<ComboBox>(wizard, "cmbSubscriptions");
                    Assert.AreEqual(1, picker.Items.Count, "Reopening a configuration listed its subscription again.");
                    var saved = wizard.GetConfigurationState().Subscription;
                    Assert.AreEqual(id, saved.SubId);
                    Assert.AreEqual("Contoso subscription, renamed (synthetic)", saved.DisplayName, "The configuration opened last names the subscription.");

                    var other = SolutionInstallConfig.NewConfig();
                    other.Subscription = new AzureSubscription("00000000-0000-0000-0000-000000000001", "Contoso test subscription (synthetic)");
                    wizard.ConfigureUI(other);
                    Assert.AreEqual(2, picker.Items.Count, "A different subscription is still listed.");
                    Assert.AreEqual(other.Subscription.SubId, wizard.GetConfigurationState().Subscription.SubId);
                }
            });
        }

        /// <summary>Reopening a configuration whose subscription name changed only in case shows the new name. The combo box does
        /// not redraw an item replaced by one whose text differs only in case, so ComboBox.Text has the new name while the list
        /// and the closed box still show the old one; the native text is checked.</summary>
        [TestMethod]
        public void SubscriptionPicker_ShowsANameThatChangedOnlyInCase()
        {
            RunOnSta(() =>
            {
                using (var wizard = new InstallSPOSitesControl())
                using (var host = ShowControl(wizard, new Size(1100, 750)))
                {
                    ShowWizardPage(wizard, "tabPageAzureConfig");
                    var page = Find<Control>(wizard, "azureBaseConfigControl1");
                    var picker = Find<ComboBox>(page, "cmbSubscriptions");
                    foreach (var name in new[] { "Contoso subscription (synthetic)", "Contoso Subscription (Synthetic)" })
                    {
                        var config = SolutionInstallConfig.NewConfig();
                        config.Subscription = new AzureSubscription(Guid.Empty.ToString(), name);
                        wizard.ConfigureUI(config);
                        ShowWizardPage(wizard, "tabPageAzureConfig");
                        Assert.IsTrue(picker.IsHandleCreated);
                        Assert.AreEqual(1, picker.Items.Count, "Reopening a configuration listed its subscription again.");
                        Assert.AreEqual(0, picker.SelectedIndex, "The subscription is not selected.");
                        Assert.AreEqual(name, NativeListText(picker, 0), "The picker's list still shows the subscription's old name.");
                        Assert.AreEqual(name, NativeWindowText(picker), "The closed picker still shows the subscription's old name.");
                        Assert.AreEqual(name, SubscriptionToolTip(page).GetToolTip(picker));
                        Assert.AreEqual(Guid.Empty.ToString(), wizard.GetConfigurationState().Subscription.SubId);
                    }
                }
            });
        }

        /// <summary>A long subscription name can be read in the closed picker, in its drop-down list (with room for the list's
        /// scrollbar) and in a tooltip, and the refresh button moved with the wider picker (release audit F8).</summary>
        [TestMethod]
        public void SubscriptionPicker_ShowsALongSubscriptionNameInFull()
        {
            RunOnSta(() =>
            {
                const string name = "Contoso Analytics Insights production subscription (synthetic)";
                var config = SolutionInstallConfig.NewConfig();
                config.Subscription = new AzureSubscription(Guid.Empty.ToString(), name);
                using (var form = ShowWizardInMainWindow(new Size(1000, 680), false, config))
                {
                    var wizard = Find<InstallSPOSitesControl>(form, "installSPOSitesControl");
                    ShowWizardPage(wizard, "tabPageAzureConfig");
                    var page = Find<Control>(wizard, "azureBaseConfigControl1");
                    var picker = Find<ComboBox>(page, "cmbSubscriptions");
                    var refresh = Find<Button>(page, "btnRefreshSubs");
                    Assert.AreEqual(name, picker.Text);
                    var nameWidth = MeasureLine(name, picker.Font);
                    // The closed box loses its drop-down button and borders; the open list loses its borders.
                    var boxText = picker.Width - SystemInformation.VerticalScrollBarWidth - 8;
                    Assert.IsTrue(nameWidth <= boxText, $"The closed picker cuts the name: it needs {nameWidth}px and has {boxText}px.");
                    Assert.IsTrue(nameWidth <= picker.DropDownWidth - 8, $"The drop-down list cuts the name: it needs {nameWidth}px in a {picker.DropDownWidth}px list.");
                    Assert.AreEqual(name, SubscriptionToolTip(page).GetToolTip(picker));
                    Assert.IsTrue(page.ClientRectangle.Contains(refresh.Bounds), $"The refresh button {refresh.Bounds} is outside the {page.ClientSize} page.");
                    Assert.IsFalse(refresh.Bounds.IntersectsWith(picker.Bounds), "The refresh button covers the picker.");

                    const string longest = "Contoso Analytics Insights subscription for the EMEA data boundary pilot (synthetic)";
                    var subscriptions = Enumerable.Range(1, picker.MaxDropDownItems + 4)
                        .Select(i => new AzureSubscription($"00000000-0000-0000-0000-{i:D12}", i == 3 ? longest : $"Contoso subscription {i} (synthetic)"))
                        .ToList();
                    page.GetType().GetMethod("refreshSubbackgroundWorker_RunWorkerCompleted", BindingFlags.Instance | BindingFlags.NonPublic)
                        .Invoke(page, new object[] { null, new System.ComponentModel.RunWorkerCompletedEventArgs(subscriptions, null, false) });
                    Assert.AreEqual(subscriptions.Count, picker.Items.Count);
                    var listText = picker.DropDownWidth - 8 - SystemInformation.VerticalScrollBarWidth;
                    Assert.IsTrue(MeasureLine(longest, picker.Font) <= listText,
                        $"A scrolling drop-down list cuts the longest name: it needs {MeasureLine(longest, picker.Font)}px and has {listText}px.");
                    Assert.AreEqual(subscriptions[0].DisplayName, SubscriptionToolTip(page).GetToolTip(picker));
                }
            });
        }

        /// <summary>The manual subscription entry no longer covers the "Tags for Azure Resources" heading: what is below it moves
        /// down while it shows, stays on the page, and moves back when the picker returns (release audit F9).</summary>
        /// <remarks>net10: main's second row is 1000x680; see <see cref="Overview_HealthAlertRowsFitWithoutEllipsis"/> for why
        /// it is 1164x779 here. At 680 px high the Azure page is 499 px tall, and its last row ends at 570 px, or at 590 px with
        /// manual entry showing.</remarks>
        [DataTestMethod]
        [DataRow(1180, 800, true)]
        [DataRow(1164, 779, false)]
        public void SubscriptionManualEntry_DoesNotCoverTheTagsHeading_AndSwitchingBackRestoresTheLayout(int width, int height, bool clientSize)
        {
            RunOnSta(() =>
            {
                using (var form = ShowWizardInMainWindow(new Size(width, height), clientSize))
                {
                    var wizard = Find<InstallSPOSitesControl>(form, "installSPOSitesControl");
                    ShowWizardPage(wizard, "tabPageAzureConfig");
                    var page = Find<Control>(wizard, "azureBaseConfigControl1");
                    var manual = Find<GroupBox>(page, "grpSubDetails");
                    var toggle = Find<LinkLabel>(page, "btnSwitchSubscriptionInput");
                    var tops = page.Controls.Cast<Control>().ToDictionary(control => control, control => control.Top);
                    AssertChildrenOnPage(page, $"Picker at {width}x{height}");

                    ClickLink(toggle);
                    Application.DoEvents();
                    Assert.IsTrue(manual.Visible);
                    var tagsHeading = Find<Label>(page, "label8");
                    Assert.IsTrue(tagsHeading.Top >= manual.Bottom,
                        $"At {width}x{height} the manual entry {manual.Bounds} covers the '{tagsHeading.Text}' heading {tagsHeading.Bounds}.");
                    // The subscription heading's AutoSize box ends 3 px into the picker's row, as it does above the picker itself,
                    // so only what starts at or below that row is checked.
                    foreach (var sibling in page.Controls.Cast<Control>().Where(control => control != manual && control.Visible && control.Top >= manual.Top))
                        Assert.IsFalse(manual.Bounds.IntersectsWith(sibling.Bounds),
                            $"At {width}x{height} the manual entry {manual.Bounds} covers {sibling.Name} {sibling.Bounds}.");
                    AssertChildrenOnPage(page, $"Manual entry at {width}x{height}");

                    ClickLink(toggle);
                    Application.DoEvents();
                    Assert.IsFalse(manual.Visible);
                    foreach (var pair in tops)
                        Assert.AreEqual(pair.Value, pair.Key.Top, $"{pair.Key.Name} did not move back with the picker.");
                }
            });
        }

        /// <summary>The full introduction stays visible at the designed minimum and when the window is narrower.</summary>
        [DataTestMethod]
        [DataRow(700)]
        [DataRow(638)]
        public void SqlDatabaseUsers_NothingIsCutOffAtMinimumSize(int width)
        {
            RunOnSta(() =>
            {
                using (var form = new SqlDatabaseUsersForm(Array.Empty<Common.Entities.Installer.SqlDatabaseUser>()))
                {
                    form.StartPosition = FormStartPosition.Manual;
                    form.Location = new Point(-3000, -3000);
                    InstallerTestWindow.Show(form);
                    var size = new Size(width, 430);
                    FitToWorkingArea(form, new Rectangle(form.Location, size));
                    InstallerTestWindow.Resize(form, size, clientSize: false);
                    foreach (var control in form.Controls.Cast<Control>().Where(control => control.Visible))
                        Assert.IsTrue(form.ClientRectangle.Contains(control.Bounds),
                            $"{control.Name} {control.Bounds} is cut off by the {form.ClientSize} client area at the minimum size.");
                    var intro = Find<Label>(form, "lblIntro");
                    Assert.IsTrue(intro.Height >= intro.GetPreferredSize(new Size(intro.Width, 0)).Height,
                        "The complete warning must fit when it wraps in the narrower window.");
                }
            });
        }

        /// <summary>Each AutoSize group on the database upgrade form is as tall as the table docked in it, including the extra
        /// line a wrapped label needs, so neither the table's last line nor the group's frame is cut off (release audit F12).</summary>
        [DataTestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void DatabaseUpgrade_GroupsAreTallEnoughForTheirContent(bool minimumSize)
        {
            RunOnSta(() =>
            {
                using (var form = new DatabaseUpgradeForm())
                {
                    form.StartPosition = FormStartPosition.Manual;
                    form.Location = new Point(-3000, -3000);
                    form.ShowInTaskbar = false;
                    InstallerTestWindow.Show(form);
                    InstallerTestWindow.Resize(form, minimumSize ? new Size(480, 360) : new Size(640, 640), clientSize: !minimumSize);
                    var where = minimumSize ? "at the minimum size" : "at the default size";
                    var groups = new[] { "grpConnectionString", "grpEntra" }.Select(name => Find<GroupBox>(form, name)).Where(group => group.Visible).ToArray();
                    Assert.IsTrue(groups.Length > 0);
                    foreach (var group in groups)
                    {
                        foreach (var content in group.Controls.Cast<Control>().Where(control => control.Visible))
                            Assert.IsTrue(content.Bottom + group.Padding.Bottom <= group.Height,
                                $"{group.Name} {where}: {content.Name} ends at {content.Bottom}px, but the group is {group.Height}px tall.");
                    }
                }
            });
        }

        /// <summary>The main window opens at 1196x839, taller than a 1366x768 laptop's working area or a 1080p screen's at 150 %
        /// scaling. It is fitted to the working area of its screen, wherever that screen is, so the wizard's buttons stay on
        /// screen; a screen with room leaves it alone (release audit F15, F16).</summary>
        [DataTestMethod]
        [DataRow(0, 0, 1366, 728)]
        [DataRow(0, 0, 1280, 672)]
        [DataRow(1920, 0, 1366, 728)]
        [DataRow(1920, 0, 1280, 672)]
        [DataRow(-1280, 120, 1280, 672)]
        public void MainWindow_FitsTheWorkingArea(int x, int y, int width, int height)
        {
            RunOnSta(() =>
            {
                var area = new Rectangle(x, y, width, height);
                using (var form = CreateMainWindow())
                {
                    InstallerTestWindow.Show(form);
                    var designed = InstallerTestWindow.WindowSizeForClient(form, InstallerTestWindow.MainClientSize);
                    // Centred on the working area with no edge kept inside it: the top edge above it, the bottom edge below it.
                    var origin = new Point(area.X + (area.Width - designed.Width) / 2, area.Y + (area.Height - designed.Height) / 2);
                    var fitted = FitSyntheticBounds(new Rectangle(origin, designed), area);
                    Assert.AreEqual(new Rectangle(Math.Max(origin.X, area.X), area.Top, Math.Min(designed.Width, area.Width), area.Height), fitted);
                    var roomy = new Rectangle(area.Location, new Size(1920, 1040));
                    var unchanged = new Rectangle(area.Location, designed);
                    Assert.AreEqual(unchanged, FitSyntheticBounds(unchanged, roomy), "A working area with room must not resize the window.");

                    PlaceSyntheticWindow(form, fitted);
                    Assert.IsTrue(area.Contains(InstallerTestWindow.Bounds(form)), $"The window {form.Bounds} does not fit the working area {area}.");
                    Find<CheckBox>(form, "chkDisclaimer").Checked = true;
                    Find<Button>(form, "btnStartInstall").PerformClick();
                    Application.DoEvents();
                    var wizard = Find<InstallSPOSitesControl>(form, "installSPOSitesControl");
                    foreach (var button in new[] { Find<Button>(wizard, "btnBack"), Find<Button>(wizard, "btnNext") })
                        Assert.IsTrue(area.Contains(button.RectangleToScreen(button.ClientRectangle)), $"{button.Name} is off the screen.");
                    Assert.IsFalse(Find<TableLayoutPanel>(wizard, "workspaceLayout").Bounds
                        .IntersectsWith(Find<TableLayoutPanel>(wizard, "navigationLayout").Bounds));

                    PlaceSyntheticWindow(form, unchanged);
                    Assert.IsTrue(roomy.Contains(InstallerTestWindow.Bounds(form)));
                }
            });
        }

        [TestMethod]
        public void MainWindow_FitsTheActualDisplayedWindowToTheWorkingArea()
        {
            RunOnSta(() =>
            {
                using (var form = CreateMainWindow())
                {
                    var area = Screen.PrimaryScreen.WorkingArea;
                    form.Location = new Point(area.Right - 60, area.Bottom - 60);
                    InstallerTestWindow.Show(form);
                    var before = InstallerTestWindow.Bounds(form);
                    FitToWorkingArea(form, area);
                    Application.DoEvents();
                    var shown = InstallerTestWindow.Bounds(form);
                    Assert.AreEqual(form.Bounds, shown);
                    Assert.IsTrue(area.Contains(shown), $"{shown} does not fit the desktop working area {area}.");
                    Assert.AreEqual(FitSyntheticBounds(new Rectangle(before.Location, shown.Size), area).Location, shown.Location);
                }
            });
        }

        /// <summary>Fitted to a short working area, the main window is shorter than its designed minimum, so a page can be taller
        /// than the room it has. Every field and action on every wizard page can still be reached: it is in view, or its page
        /// scrolls it into view. On the Azure page this holds with the subscription picker and with manual entry, which moves
        /// what is below it down, and switching to manual entry and back with the page scrolled, down or sideways, puts
        /// everything back where it was. The Back and Next buttons stay in view, outside the scrolling page (review of release
        /// audit F15). 910x485 is a 1366x768 screen at 150 % with its taskbar; 920x600 is narrow enough to wrap the workload
        /// choices further and to scroll the Azure page sideways (review round 2).</summary>
        /// <remarks>net10: main's row is 800x600, measured with .NET Framework's default font, Microsoft Sans Serif 8.25pt.
        /// .NET 10's default, Segoe UI 9pt, scales the installer's layout by 7/6: at 800 px the Azure page is 486 px wide, and
        /// Enter manually and Refresh are 570 px apart, so the page can't show both at once. At 920 px it still scrolls sideways,
        /// by 36 px, and shows both.</remarks>
        [DataTestMethod]
        [DataRow(1092, 584)]
        [DataRow(1280, 672)]
        [DataRow(910, 485)]
        [DataRow(920, 600)]
        public void WizardPages_EveryFieldAndActionCanBeReached_InAWindowFittedToTheScreen(int width, int height)
        {
            RunOnSta(() =>
            {
                // Off the screen, like the other windows these tests show.
                var area = new Rectangle(-3000, -3000, width, height);
                var config = SolutionInstallConfig.NewConfig();
                var imports = config.SolutionConfig.ImportTaskSettings;
                foreach (var import in imports.GetType().GetProperties()
                    .Where(property => property.PropertyType == typeof(bool) && property.CanWrite && property.GetSetMethod() != null))
                    import.SetValue(imports, true);
                using (var form = ShowWizardInMainWindow(Size.Empty, false, config, area))
                {
                    Assert.IsTrue(area.Contains(form.Bounds), $"The window {form.Bounds} does not fit the working area {area}.");
                    var wizard = Find<InstallSPOSitesControl>(form, "installSPOSitesControl");
                    var pages = ((List<Panel>)typeof(InstallSPOSitesControl).GetField("_pages", BindingFlags.Instance | BindingFlags.NonPublic)
                        .GetValue(wizard)).ToArray();
                    Assert.IsTrue(pages.Any(page => page.Name == "tabSharePoint"), "Every workload is chosen, so the SharePoint page is shown.");
                    var problems = new List<string>();
                    foreach (var page in pages)
                    {
                        ShowWizardPage(wizard, page.Name);
                        var where = $"{page.Name} at {width}x{height}";
                        problems.AddRange(UnreachableControls(page, where));
                        if (page.Name == "tabPageAzureConfig") problems.AddRange(ManualSubscriptionEntryProblems(page, where));
                        foreach (var button in new[] { Find<Button>(wizard, "btnBack"), Find<Button>(wizard, "btnNext") })
                        {
                            AssertInView(button, where);
                            Assert.IsTrue(area.Contains(button.RectangleToScreen(button.ClientRectangle)), $"{where}: {button.Name} is off the screen.");
                        }
                    }
                    Assert.AreEqual(0, problems.Count, Environment.NewLine + string.Join(Environment.NewLine, problems));
                }
            });
        }

        /// <summary>The visible, enabled fields and actions on the page that are not inside the page, and every container around
        /// it, once each scrolling container around them has scrolled to them: a control past a page's scroll range.</summary>
        private static List<string> UnreachableControls(Control page, string where)
        {
            var problems = new List<string>();
            var controls = InteractiveControls(page).ToArray();
            if (controls.Length == 0) problems.Add($"{where}: the page has no fields or actions.");
            foreach (var control in controls)
            {
                for (var parent = control.Parent; parent != null; parent = parent.Parent)
                    if (parent is ScrollableControl scrolling && scrolling.AutoScroll) scrolling.ScrollControlIntoView(control);
                Application.DoEvents();
                var name = string.IsNullOrEmpty(control.Name) ? $"{control.GetType().Name} '{control.Text}'" : control.Name;
                var bounds = control.Parent.RectangleToScreen(control.Bounds);
                var clipping = Ancestors(control).FirstOrDefault(parent => !parent.RectangleToScreen(parent.ClientRectangle).Contains(bounds));
                if (clipping != null)
                    problems.Add($"{where}: {name} {bounds} cannot be scrolled into view; {clipping.Name} shows {clipping.RectangleToScreen(clipping.ClientRectangle)}.");
            }
            return problems;
        }

        private static IEnumerable<Control> Ancestors(Control control)
        {
            for (var parent = control.Parent; parent != null; parent = parent.Parent) yield return parent;
        }

        private static IEnumerable<Control> InteractiveControls(Control parent) =>
            parent.Controls.Cast<Control>().Where(control => control.Visible && control.Enabled).SelectMany(control =>
                control is ButtonBase || control is LinkLabel || control is ComboBox || control is TextBoxBase || control is UpDownBase
                    || control is ListView || control is DataGridView || control is ListBox || control is TreeView || control is TrackBar
                    || control is DateTimePicker
                    ? new[] { control } : InteractiveControls(control));

        /// <summary>Manual subscription entry takes the picker's place, beside its label, and moves what is below it down. Switch to
        /// it and back with the page scrolled as far down as it goes: everything can still be reached, and switching back puts
        /// everything where it was.</summary>
        private static List<string> ManualSubscriptionEntryProblems(Control page, string where)
        {
            var problems = new List<string>();
            var azure = Find<UserControl>(page, "azureBaseConfigControl1");
            var toggle = Find<LinkLabel>(azure, "btnSwitchSubscriptionInput");
            var manual = Find<GroupBox>(azure, "grpSubDetails");
            var label = Find<Label>(azure, "lblGUIAzureConfigSubsAvailable");
            ScrollToTheEnd(azure);
            var scrolled = -azure.AutoScrollPosition.Y;
            var picker = azure.Controls.Cast<Control>().Where(control => control.Visible)
                .ToDictionary(control => control, control => control.Location - (Size)azure.AutoScrollPosition);

            ClickLink(toggle);
            Application.DoEvents();
            Assert.IsTrue(manual.Visible, $"{where}: manual subscription entry did not open.");
            if (manual.Top != label.Top)
                problems.Add($"{where}: switched with the page scrolled by {scrolled} px, the manual entry {manual.Bounds} is not beside its label {label.Bounds}.");
            problems.AddRange(UnreachableControls(page, where + ", subscription entered manually"));

            ScrollToTheEnd(azure);
            ClickLink(toggle);
            Application.DoEvents();
            Assert.IsFalse(manual.Visible, $"{where}: manual subscription entry did not close.");
            foreach (var pair in picker)
            {
                var now = pair.Key.Location - (Size)azure.AutoScrollPosition;
                if (now != pair.Value) problems.Add($"{where}: back on the picker, {pair.Key.Name} is at {now}, not {pair.Value}.");
            }
            problems.AddRange(UnreachableControls(page, where + ", back to the picker"));

            // Scrolled sideways to Refresh, which manual entry hides, so the page cannot keep that offset while manual entry shows.
            // Switching there and straight back returns to it, with Refresh and the switch itself in view as they were.
            var refresh = Find<Control>(azure, "btnRefreshSubs");
            azure.ScrollControlIntoView(toggle);
            azure.ScrollControlIntoView(refresh);
            Application.DoEvents();
            var sideways = azure.AutoScrollPosition.X;
            var down = azure.AutoScrollPosition.Y;
            foreach (var control in new Control[] { refresh, toggle })
            {
                if (!ShownWhole(control))
                    problems.Add($"{where}: on the picker, {control.Name} {control.Bounds} cannot be scrolled into view.");
            }
            ClickLink(toggle);
            Application.DoEvents();
            ClickLink(toggle);
            Application.DoEvents();
            if (azure.AutoScrollPosition.X != sideways)
                problems.Add($"{where}: scrolled {-sideways} px sideways on the picker, switching to manual entry and back scrolls the page to {-azure.AutoScrollPosition.X} px.");
            if (azure.AutoScrollPosition.Y != down)
                problems.Add($"{where}: scrolled {-down} px down on the picker, switching to manual entry and back scrolls the page to {-azure.AutoScrollPosition.Y} px.");
            foreach (var control in new Control[] { refresh, toggle })
            {
                if (!ShownWhole(control))
                    problems.Add($"{where}: switching to manual entry and back leaves {control.Name} {control.Parent.RectangleToScreen(control.Bounds)} cut off by the page {azure.RectangleToScreen(azure.ClientRectangle)}.");
            }
            return problems;
        }

        /// <summary>Inside the client area of every container around it, as it is now: nothing is scrolled.</summary>
        private static bool ShownWhole(Control control)
        {
            var bounds = control.Parent.RectangleToScreen(control.Bounds);
            return Ancestors(control).All(parent => parent.RectangleToScreen(parent.ClientRectangle).Contains(bounds));
        }

        /// <summary>Scrolls as far down as a user can: a page without a scroll bar does not scroll.</summary>
        private static void ScrollToTheEnd(ScrollableControl page)
        {
            if (page.VerticalScroll.Visible) page.AutoScrollPosition = new Point(-page.AutoScrollPosition.X, page.DisplayRectangle.Height);
            Application.DoEvents();
        }

        // net10: main measures the next four tests' widths with .NET Framework's default font, Microsoft Sans Serif 8.25pt, as
        // 740, 750 and 770 px. .NET 10's default, Segoe UI 9pt, scales the installer's layout by 7/6, so the same layouts are
        // 860, 870 and 900 px here. Measured on .NET 10 in a window 600 px high: manual entry scrolls (876 - width) px sideways,
        // the picker (956 - width) px, and Enter manually and Refresh can be shown together from 884 px.

        /// <summary>Manual subscription entry is narrower than the picker and its Refresh button: in a window 870 px wide the
        /// picker scrolls sideways and manual entry 6 px, and at 900 px manual entry fits. So widening the window while manual
        /// entry shows takes the page back to its left edge without anyone scrolling it. That is not the operator scrolling:
        /// switching back returns to the picker's sideways offset, clamped to the picker's range, with Enter manually and
        /// Refresh in view (review round 3).</summary>
        [TestMethod]
        public void SubscriptionManualEntry_WideningTheWindowIsNotScrollingSideways()
        {
            RunOnSta(() =>
            {
                using (var form = ShowSubscriptionPickerScrolledRight(870))
                {
                    var azure = Find<UserControl>(form, "azureBaseConfigControl1");
                    var toggle = Find<LinkLabel>(azure, "btnSwitchSubscriptionInput");
                    var refresh = Find<Control>(azure, "btnRefreshSubs");
                    var saved = -azure.AutoScrollPosition.X;
                    ClickLink(toggle);
                    Application.DoEvents();
                    Assert.IsTrue(azure.HorizontalScroll.Visible, "At 870 px wide, manual entry scrolls sideways.");
                    ResizeInManualEntry(form, azure, 900, false);
                    ClickLink(toggle);
                    Application.DoEvents();
                    var where = "Widened from 870 to 900 px in manual entry";
                    var problems = SidewaysOffsetProblems(azure, saved, where);
                    foreach (var control in new Control[] { toggle, refresh })
                    {
                        if (!ShownWhole(control))
                            problems.Add($"{where}: back on the picker, {control.Name} {control.Parent.RectangleToScreen(control.Bounds)} is cut off by the page {azure.RectangleToScreen(azure.ClientRectangle)}.");
                    }
                    Assert.AreEqual(0, problems.Count, Environment.NewLine + string.Join(Environment.NewLine, problems));
                }
            });
        }

        /// <summary>As above, with the window narrowed again, to where manual entry scrolls sideways, before switching back: a
        /// second move the page's layout makes is not the operator scrolling either. The window is as wide as before the switch,
        /// so the page is back where it was, with Enter manually whole. At this width the page can't show Refresh whole too
        /// (review round 3).</summary>
        [TestMethod]
        public void SubscriptionManualEntry_WideningAndNarrowingTheWindowIsNotScrollingSideways()
        {
            RunOnSta(() =>
            {
                using (var form = ShowSubscriptionPickerScrolledRight(870))
                {
                    var azure = Find<UserControl>(form, "azureBaseConfigControl1");
                    var toggle = Find<LinkLabel>(azure, "btnSwitchSubscriptionInput");
                    var refresh = Find<Control>(azure, "btnRefreshSubs");
                    var saved = -azure.AutoScrollPosition.X;
                    var shown = new Control[] { toggle, refresh }.ToDictionary(control => control, control => control.Parent.RectangleToScreen(control.Bounds));
                    ClickLink(toggle);
                    Application.DoEvents();
                    Assert.IsTrue(azure.HorizontalScroll.Visible, "At 870 px wide, manual entry scrolls sideways.");
                    ResizeInManualEntry(form, azure, 900, false);
                    ResizeInManualEntry(form, azure, 870, true);
                    ClickLink(toggle);
                    Application.DoEvents();
                    var where = "Widened from 870 to 900 px and narrowed to 870 px again in manual entry";
                    var problems = SidewaysOffsetProblems(azure, saved, where);
                    if (!ShownWhole(toggle))
                        problems.Add($"{where}: back on the picker, {toggle.Name} {toggle.Parent.RectangleToScreen(toggle.Bounds)} is cut off by the page {azure.RectangleToScreen(azure.ClientRectangle)}.");
                    foreach (var pair in shown)
                    {
                        var now = pair.Key.Parent.RectangleToScreen(pair.Key.Bounds);
                        if (now != pair.Value) problems.Add($"{where}: back on the picker, {pair.Key.Name} is at {now}, not where it was before the switch, {pair.Value}.");
                    }
                    Assert.AreEqual(0, problems.Count, Environment.NewLine + string.Join(Environment.NewLine, problems));
                }
            });
        }

        /// <summary>What decides, on switching back, is where the page is, not how it got there. In manual entry the operator
        /// scrolls sideways, away from where manual entry left the page, and a resize then pushes the page back onto that
        /// position: nothing of the operator's position is left, so switching back restores the picker's position. At 900 px that
        /// is the one that shows Enter manually and Refresh whole; staying at the left edge would leave Refresh off the page
        /// (review round 4).</summary>
        [TestMethod]
        public void SubscriptionManualEntry_AScrollThatAResizePushesBackToWhereManualEntryLeftIt_RestoresThePickersPosition()
        {
            RunOnSta(() =>
            {
                using (var form = ShowSubscriptionPickerScrolledRight(870))
                {
                    var azure = Find<UserControl>(form, "azureBaseConfigControl1");
                    var toggle = Find<LinkLabel>(azure, "btnSwitchSubscriptionInput");
                    var refresh = Find<Control>(azure, "btnRefreshSubs");
                    var saved = -azure.AutoScrollPosition.X;
                    ClickLink(toggle);
                    Application.DoEvents();
                    Assert.IsTrue(azure.HorizontalScroll.Visible, "At 870 px wide, manual entry scrolls sideways.");
                    ResizeInManualEntry(form, azure, 900, false);
                    ResizeInManualEntry(form, azure, 870, true);
                    var range = azure.DisplayRectangle.Width - azure.ClientSize.Width;
                    Assert.AreEqual(0, -azure.AutoScrollPosition.X, "Widened to 900 px and narrowed to 870 px again, manual entry is not at its left edge.");
                    Assert.IsTrue(range > 0, "Narrowed to 870 px again, manual entry has no sideways range to scroll.");
                    azure.AutoScrollPosition = new Point(range, -azure.AutoScrollPosition.Y);
                    Application.DoEvents();
                    var scrolledTo = -azure.AutoScrollPosition.X;
                    Assert.IsTrue(scrolledTo > 0, "The operator's sideways scroll in manual entry did not happen.");
                    ResizeInManualEntry(form, azure, 900, false);
                    Assert.AreEqual(0, -azure.AutoScrollPosition.X, "Widened to 900 px again, manual entry is not back at its left edge.");
                    ClickLink(toggle);
                    Application.DoEvents();
                    var where = $"Scrolled {scrolledTo} px sideways in manual entry at 870 px, then pushed back to the left edge, where manual entry left the page, by a resize to 900 px";
                    var problems = SidewaysOffsetProblems(azure, saved, where);
                    foreach (var control in new Control[] { toggle, refresh })
                    {
                        if (!ShownWhole(control))
                            problems.Add($"{where}: back on the picker, {control.Name} {control.Parent.RectangleToScreen(control.Bounds)} is cut off by the page {azure.RectangleToScreen(azure.ClientRectangle)}.");
                    }
                    Assert.AreEqual(0, problems.Count, Environment.NewLine + string.Join(Environment.NewLine, problems));
                }
            });
        }

        /// <summary>If the operator scrolls sideways in manual entry, switching back keeps their position, clamped to the picker's
        /// range, and still does when a resize then clamps it: in a window 860 px wide manual entry scrolls 16 px sideways, and
        /// at 870 px, 6 px (review round 3).</summary>
        [DataTestMethod]
        [DataRow(5, 0)]
        [DataRow(10, 870)]
        public void SubscriptionManualEntry_KeepsTheOperatorsSidewaysScroll(int scrollTo, int resizeTo)
        {
            RunOnSta(() =>
            {
                using (var form = ShowSubscriptionPickerScrolledRight(860))
                {
                    var azure = Find<UserControl>(form, "azureBaseConfigControl1");
                    var toggle = Find<LinkLabel>(azure, "btnSwitchSubscriptionInput");
                    ClickLink(toggle);
                    Application.DoEvents();
                    var opened = -azure.AutoScrollPosition.X;
                    Assert.IsTrue(opened > scrollTo, $"At 860 px wide, manual entry opens scrolled {opened} px sideways, not more than {scrollTo} px.");
                    azure.AutoScrollPosition = new Point(scrollTo, -azure.AutoScrollPosition.Y);
                    Application.DoEvents();
                    Assert.AreEqual(scrollTo, -azure.AutoScrollPosition.X, "The operator's sideways scroll in manual entry did not happen.");
                    var where = $"Scrolled from {opened} to {scrollTo} px sideways in manual entry";
                    if (resizeTo != 0)
                    {
                        ResizeInManualEntry(form, azure, resizeTo, true);
                        Assert.IsTrue(-azure.AutoScrollPosition.X < scrollTo, $"At {resizeTo} px wide, manual entry can still scroll {scrollTo} px sideways.");
                        where += $", then clamped to {-azure.AutoScrollPosition.X} px by a resize to {resizeTo} px";
                    }
                    var kept = -azure.AutoScrollPosition.X;
                    ClickLink(toggle);
                    Application.DoEvents();
                    var problems = SidewaysOffsetProblems(azure, kept, where);
                    Assert.AreEqual(0, problems.Count, Environment.NewLine + string.Join(Environment.NewLine, problems));
                }
            });
        }

        /// <summary>The Azure page in a main window fitted to a 600 px high working area of the given width, on the subscription
        /// picker, scrolled right to Refresh and then back just far enough to show Enter manually whole.</summary>
        private static MainForm ShowSubscriptionPickerScrolledRight(int width)
        {
            var form = ShowWizardInMainWindow(Size.Empty, false, null, new Rectangle(-3000, -3000, width, 600));
            try
            {
                ShowWizardPage(Find<InstallSPOSitesControl>(form, "installSPOSitesControl"), "tabPageAzureConfig");
                var azure = Find<UserControl>(form, "azureBaseConfigControl1");
                azure.ScrollControlIntoView(Find<Control>(azure, "btnRefreshSubs"));
                azure.ScrollControlIntoView(Find<Control>(azure, "btnSwitchSubscriptionInput"));
                Application.DoEvents();
                Assert.IsTrue(azure.AutoScrollPosition.X < 0, $"At {width} px wide, the subscription picker does not scroll sideways.");
                return form;
            }
            catch
            {
                form.Dispose();
                throw;
            }
        }

        /// <summary>Resizes the window, with no scrolling: only the page's own layout moves it. Checks that manual entry then
        /// scrolls sideways, or doesn't, as the test needs.</summary>
        private static void ResizeInManualEntry(Form form, ScrollableControl azure, int width, bool scrollsSideways)
        {
            InstallerTestWindow.Resize(form, new Size(width, form.Height), clientSize: false);
            Assert.AreEqual(scrollsSideways, azure.HorizontalScroll.Visible, $"At {width} px wide, manual entry {(scrollsSideways ? "does not scroll" : "still scrolls")} sideways.");
        }

        /// <summary>Back on the picker, the page is scrolled sideways by the given offset, clamped to the picker's range.</summary>
        private static List<string> SidewaysOffsetProblems(ScrollableControl azure, int offset, string where)
        {
            var problems = new List<string>();
            var expected = Math.Min(offset, Math.Max(0, azure.DisplayRectangle.Width - azure.ClientSize.Width));
            if (-azure.AutoScrollPosition.X != expected)
                problems.Add($"{where}: switching back to the picker scrolls the page {-azure.AutoScrollPosition.X} px sideways, not {expected} px.");
            return problems;
        }

        /// <summary>The deployment review dialog (836x739) is taller than a 1366x768 laptop's working area, and it and the database
        /// upgrade dialog (656x679) are taller than a 1080p screen's at 150 % scaling. Neither can be maximised, and centring a
        /// dialog on its owner, when it is taller than the working area, keeps only its top or its bottom edge inside it,
        /// depending on where the owner's centre is. Calculated, not observed: with its top edge kept on a 1280x672 working
        /// area, all but the top 5 px of the review dialog's Deploy now and Back to configuration buttons would have been below
        /// it; and the upgrade dialog, which shrank itself to the working area's height but didn't move, would have had the top
        /// 7 px of its title bar above the working area when centring kept its bottom edge. Each dialog is fitted to the working
        /// area of its screen when it loads, wherever that screen is, and its actions stay in view (release audit F16).</summary>
        [DataTestMethod]
        [DataRow(nameof(DeploymentReviewForm))]
        [DataRow(nameof(DatabaseUpgradeForm))]
        [DataRow(nameof(OpenAIModelBrowserForm))]
        public void Dialogs_FitTheWorkingArea_AndKeepTheirActionsInView(string dialog)
        {
            RunOnSta(() =>
            {
                using (var form = CreateDialog(dialog))
                {
                    var screen = Screen.PrimaryScreen.WorkingArea;
                    form.StartPosition = FormStartPosition.Manual;
                    form.Location = new Point(screen.Right - 60, screen.Bottom - 60);
                    form.ShowInTaskbar = false;
                    InstallerTestWindow.Show(form);
                    var loaded = Screen.FromControl(form).WorkingArea;
                    var shown = InstallerTestWindow.Bounds(form);
                    Assert.AreEqual(form.Bounds, shown);
                    Assert.IsTrue(loaded.Contains(shown), $"{dialog} opened at {shown} is not moved onto the working area {loaded} when it loads.");
                }
                foreach (var area in new[]
                {
                    new Rectangle(0, 0, 1366, 728), new Rectangle(0, 0, 1280, 672), new Rectangle(1920, 0, 1366, 728),
                    new Rectangle(1920, 0, 1280, 672), new Rectangle(-1280, 120, 1280, 672)
                })
                {
                    using (var form = CreateDialog(dialog))
                    {
                        form.StartPosition = FormStartPosition.Manual;
                        form.Location = new Point(-3000, -3000);
                        form.ShowInTaskbar = false;
                        InstallerTestWindow.Show(form);
                        var designed = InstallerTestWindow.WindowSizeForClient(form, DialogClientSize(form));
                        // Lower than centring on a main window at the top would put it: its bottom half is below the working area.
                        var origin = new Point(area.X + (area.Width - designed.Width) / 2, area.Bottom - designed.Height / 2);
                        var fitted = FitSyntheticBounds(new Rectangle(origin, designed), area);
                        Assert.AreEqual(area.Bottom, fitted.Bottom);
                        PlaceSyntheticWindow(form, fitted);
                        var where = $"{dialog} in the working area {area}";
                        Assert.IsTrue(area.Contains(InstallerTestWindow.Bounds(form)), $"{where}: the dialog {form.Bounds} does not fit.");
                        foreach (var action in DialogActions(form))
                            AssertInView(action, where);
                    }
                }
            });
        }

        /// <summary>A dialog is fitted to the screen of the owner window it is centred on: with StartPosition = CenterParent, Form
        /// centres a modal dialog on its native owner window. ShowDialog(form) also sets Form.Owner while the dialog is open, but
        /// ShowDialog() without an owner (the active window becomes the owner) and an owner that is not a Control set the owner
        /// window only, so the screen is chosen from the window, not from Form.Owner. A window with no owner, such as the main
        /// window, keeps its own screen (review of release audit F16). Both owners are read while the dialog is open: WinForms
        /// puts Form.Owner back when it closes.</summary>
        [TestMethod]
        public void Dialogs_AreFittedToTheScreenOfTheirOwnerWindow()
        {
            RunOnSta(() =>
            {
                var choose = typeof(MainForm).Assembly.GetType("App.ControlPanel.FormPlacement")?
                    .GetMethod("PlacementWindow", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                Assert.IsNotNull(choose, "A dialog is not fitted to the screen of the window that opened it.");
                using (var owner = new Form { StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -3000) })
                {
                    owner.Show();
                    Assert.AreEqual(owner.Handle, (IntPtr)choose.Invoke(null, new object[] { owner }), "A window with no owner keeps its own screen.");
                    // Activation is not deterministic on a build agent, so the window-only owner is a handle, not the active window.
                    foreach (var opener in new IWin32Window[] { owner, new NativeOwner(owner.Handle) })
                    {
                        var how = opener is Form ? "ShowDialog(form)" : "ShowDialog(an owner that is not a Control)";
                        using (var dialog = new Form { StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -2800), ShowInTaskbar = false })
                        {
                            Form managed = null;
                            var chosen = IntPtr.Zero;
                            dialog.Shown += (sender, args) =>
                            {
                                managed = dialog.Owner;
                                chosen = (IntPtr)choose.Invoke(null, new object[] { dialog });
                                dialog.Close();
                            };
                            dialog.ShowDialog(opener);
                            Assert.AreSame(opener as Form, managed, $"{how}: Form.Owner while the dialog is open.");
                            Assert.AreEqual(owner.Handle, chosen, $"{how}: the dialog is not fitted to the screen of the window that opened it.");
                        }
                    }
                }
            });
        }

        /// <summary>An owner known only by its window handle: ShowDialog sets the owner window without setting Form.Owner.</summary>
        private sealed class NativeOwner : IWin32Window
        {
            public NativeOwner(IntPtr handle) { Handle = handle; }

            public IntPtr Handle { get; }
        }

        /// <summary>The database upgrade dialog is opened with the main window as its owner, so it is centred on the main window and
        /// fitted to the main window's screen, even when another window is active (review of release audit F16).</summary>
        [TestMethod]
        public void DatabaseUpgrade_IsOwnedByTheMainWindow()
        {
            RunOnSta(() =>
            {
                using (var form = new MainForm())
                using (var other = new Form { StartPosition = FormStartPosition.Manual, Location = new Point(-3000, -2600), ShowInTaskbar = false })
                using (var watch = new System.Windows.Forms.Timer { Interval = 50 })
                {
                    var load = typeof(MainForm).GetMethod("StartForm_Load", BindingFlags.Instance | BindingFlags.NonPublic);
                    form.Load -= (EventHandler)Delegate.CreateDelegate(typeof(EventHandler), form, load);
                    form.ShowInTaskbar = false;
                    form.StartPosition = FormStartPosition.Manual;
                    form.Location = new Point(-3000, -3000);
                    form.Show();
                    other.Show();
                    SetActiveWindow(other.Handle);
                    Assert.AreEqual(other.Handle, GetActiveWindow(), "Another window is active.");
                    var owner = (IntPtr)(-1);
                    watch.Tick += (sender, args) =>
                    {
                        var upgrade = Application.OpenForms.OfType<DatabaseUpgradeForm>().FirstOrDefault();
                        if (upgrade == null || !upgrade.Visible) return;
                        watch.Stop();
                        owner = GetWindow(upgrade.Handle, 4 /* GW_OWNER */);
                        upgrade.Close();
                    };
                    watch.Start();
                    typeof(MainForm).GetMethod("upgradeDatabaseSchemaToolStripMenuItem_Click", BindingFlags.Instance | BindingFlags.NonPublic)
                        .Invoke(form, new object[] { form, EventArgs.Empty });
                    Assert.AreEqual(form.Handle, owner, "The database upgrade dialog is not owned by the main window.");
                }
            });
        }

        private static void FitToWorkingArea(Form form, Rectangle area)
        {
            PlacementMethod("FitToWorkingArea").Invoke(null, new object[] { form, area });
        }

        private static MethodInfo PlacementMethod(string name)
        {
            var method = typeof(MainForm).Assembly.GetType("App.ControlPanel.FormPlacement")?
                .GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(method, "The installer's window placement policy must implement " + name + ".");
            return method;
        }

        private static Rectangle FitSyntheticBounds(Rectangle requested, Rectangle area)
        {
            requested.Size = (Size)PlacementMethod("FitSize").Invoke(null, new object[] { requested.Size, area.Size });
            requested.Location = (Point)PlacementMethod("FitLocation").Invoke(null, new object[] { requested, area });
            return requested;
        }

        private static void PlaceSyntheticWindow(Form form, Rectangle fitted)
        {
            form.Location = fitted.Location;
            InstallerTestWindow.Resize(form, fitted.Size, clientSize: false);
            Assert.AreEqual(fitted, InstallerTestWindow.Bounds(form), "The synthetic window must have the planned native bounds.");
        }

        private static Size DialogClientSize(Form form) =>
            form is DeploymentReviewForm ? InstallerTestWindow.ReviewClientSize
            : form is DatabaseUpgradeForm ? new Size(640, 640)
            : form is OpenAIModelBrowserForm ? new Size(820, 570)
            : throw new ArgumentException("Unknown layout fixture.", nameof(form));

        private static Form CreateDialog(string dialog)
        {
            switch (dialog)
            {
                case nameof(DeploymentReviewForm): return new DeploymentReviewForm(SolutionInstallConfig.NewConfig(), new[] { "Usage reports" });
                case nameof(DatabaseUpgradeForm): return new DatabaseUpgradeForm();
                case nameof(OpenAIModelBrowserForm): return new OpenAIModelBrowserForm();
                default: throw new ArgumentOutOfRangeException(nameof(dialog), dialog, null);
            }
        }

        /// <summary>The controls that finish or leave a dialog, including the box that must be ticked before it can finish.</summary>
        private static Control[] DialogActions(Form form)
        {
            var names = form is DeploymentReviewForm ? new[] { "acknowledgeDeployment", "confirmDeployment", "cancelReview" }
                : form is DatabaseUpgradeForm ? new[] { "chkConfirm", "btnUpgrade", "btnCancel" }
                : new[] { "applyModel" };
            var actions = names.Select(name => Find<Control>(form, name)).ToList();
            if (form.CancelButton is Control cancel && !actions.Contains(cancel)) actions.Add(cancel);
            return actions.ToArray();
        }

        /// <summary>Shown, and not cut off by the dialog or by any container between the two.</summary>
        private static void AssertInView(Control control, string where)
        {
            var name = string.IsNullOrEmpty(control.Name) ? control.Text : control.Name;
            Assert.IsTrue(control.Visible, $"{where}: {name} is hidden.");
            var bounds = control.RectangleToScreen(control.ClientRectangle);
            for (var parent = control.Parent; parent != null; parent = parent.Parent)
            {
                var visible = parent.RectangleToScreen(parent.ClientRectangle);
                Assert.IsTrue(visible.Contains(bounds), $"{where}: {name} {bounds} is cut off by {parent.Name} {visible}.");
            }
        }

        /// <summary>Do not run the main window's Load handler: it reads saved preferences and proxy configuration.</summary>
        private static MainForm CreateMainWindow(SolutionInstallConfig config = null)
        {
            var form = new MainForm();
            var load = typeof(MainForm).GetMethod("StartForm_Load", BindingFlags.Instance | BindingFlags.NonPublic);
            form.Load -= (EventHandler)Delegate.CreateDelegate(typeof(EventHandler), form, load);
            form.LoadedConfig = config ?? SolutionInstallConfig.NewConfig();
            var state = typeof(MainForm).GetNestedType("MainVisualState", BindingFlags.NonPublic);
            typeof(MainForm).GetMethod("SetMenu", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(form, new[] { Enum.Parse(state, "MainMenu") });
            form.ShowInTaskbar = false;
            form.StartPosition = FormStartPosition.Manual;
            form.Location = new Point(-3000, -3000);
            return form;
        }

        private static MainForm ShowWizardInMainWindow(Size size, bool clientSize, SolutionInstallConfig config = null, Rectangle? workingArea = null)
        {
            var form = CreateMainWindow(config);
            try
            {
                InstallerTestWindow.Show(form);
                if (workingArea.HasValue)
                {
                    var desired = new Rectangle(form.Location, InstallerTestWindow.WindowSizeForClient(form, InstallerTestWindow.MainClientSize));
                    var bounds = FitSyntheticBounds(desired, workingArea.Value);
                    PlaceSyntheticWindow(form, bounds);
                    size = bounds.Size;
                    clientSize = false;
                }
                else InstallerTestWindow.Resize(form, size, clientSize);
                Find<CheckBox>(form, "chkDisclaimer").Checked = true;
                Find<Button>(form, "btnStartInstall").PerformClick();
                Application.DoEvents();
                InstallerTestWindow.AssertSize(form, size, clientSize);
                return form;
            }
            catch
            {
                form.Dispose();
                throw;
            }
        }

        private static void ShowWizardPage(Control wizard, string page)
        {
            var navigator = Find<TreeView>(wizard, "navigator");
            navigator.SelectedNode = navigator.Nodes.Find(page, true).Single();
            Application.DoEvents();
        }

        private static void ForReviewAtDefaultAndMinimumSize(SolutionInstallConfig config, Action<ListView, string> check)
        {
            using (var review = ShowReviewAtItsDesignedSize(config))
            {
                var facts = Find<ListView>(review, "reviewFacts");
                check(facts, "Review dialog at its default size");
                InstallerTestWindow.Resize(review, InstallerTestWindow.ReviewMinimumSize, clientSize: false);
                check(facts, "Review dialog at its minimum size");
            }
        }

        /// <summary>Use the design viewport; even the pre-show MinimumSize property can reflect the runner's working area.</summary>
        private static DeploymentReviewForm ShowReviewAtItsDesignedSize(SolutionInstallConfig config, string workload = "Usage reports")
        {
            var review = new DeploymentReviewForm(config, new[] { workload });
            try
            {
                InstallerTestWindow.ShowAtClientSize(review, DialogClientSize(review));
                return review;
            }
            catch
            {
                // The caller's using does not own the dialog yet: a failed check must not leave it open for the next test.
                review.Dispose();
                throw;
            }
        }

        /// <summary>Enabled with the longest threshold and a long address; enabled with no address yet; disabled.</summary>
        private static Tuple<bool, string, int>[] HealthAlertStates() => new[]
        {
            Tuple.Create(true, "health-alerts.operations-team@contoso.example", 1440),
            Tuple.Create(true, string.Empty, 15),
            Tuple.Create(false, string.Empty, 15)
        };

        private static void ApplyHealthAlerts(SolutionInstallConfig config, Tuple<bool, string, int> alerts)
        {
            config.HealthMonitoring.Enabled = alerts.Item1;
            config.HealthMonitoring.NotificationEmail = alerts.Item2;
            config.HealthMonitoring.MissingHeartbeatMinutes = alerts.Item3;
        }

        private static string Describe(Tuple<bool, string, int> alerts) =>
            !alerts.Item1 ? "off" : alerts.Item2.Length == 0 ? "on without an address" : "on with a long address";

        /// <summary>A Details-view cell wider than its column ends in an ellipsis; 12 px is the cell's own text margin.</summary>
        private static void AssertFactsFit(ListView facts, string where, params string[] settings)
        {
            Assert.IsTrue(facts.Columns[0].Width + facts.Columns[1].Width <= facts.ClientSize.Width, where + ": the value column runs past the list.");
            foreach (var setting in settings)
            {
                var rows = facts.Items.Cast<ListViewItem>().Where(item => item.Text == setting).ToArray();
                Assert.IsTrue(rows.Length > 0, $"{where}: there is no '{setting}' row.");
                foreach (var row in rows)
                {
                    var text = row.SubItems[1].Text;
                    var needed = MeasureLine(text, facts.Font) + 12;
                    Assert.IsTrue(needed <= facts.Columns[1].Width,
                        $"{where}: '{setting}' needs {needed}px but its column is {facts.Columns[1].Width}px, so '{text}' ends in an ellipsis.");
                }
            }
        }

        private static int MeasureLine(string text, Font font) =>
            TextRenderer.MeasureText(text, font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;

        /// <summary>Nothing runs off the right or the bottom of the page. (The page's description label is placed at X=-3 by its
        /// designer, so the left edge is not checked.)</summary>
        private static void AssertChildrenOnPage(Control page, string where)
        {
            foreach (var control in page.Controls.Cast<Control>().Where(control => control.Visible))
                Assert.IsTrue(control.Right <= page.ClientSize.Width && control.Bottom <= page.ClientSize.Height,
                    $"{where}: {control.Name} {control.Bounds} runs off the {page.ClientSize} page.");
        }

        private static ToolTip SubscriptionToolTip(Control page)
        {
            var field = page.GetType().GetField("_subscriptionToolTip", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field, "The subscription picker has no tooltip for a name it cannot show in full.");
            return (ToolTip)field.GetValue(page);
        }

        private static Form ShowControl(Control control, Size size)
        {
            var host = new Form();
            try
            {
                control.Dock = DockStyle.Fill;
                host.Controls.Add(control);
                InstallerTestWindow.ShowAtClientSize(host, size);
                return host;
            }
            catch
            {
                host.Dispose();
                throw;
            }
        }

        private static void CaptureHealthPreview(Form host, int width, int height, string stage)
        {
            var directory = Environment.GetEnvironmentVariable("INSTALLER_PREVIEW_DIR");
            if (string.IsNullOrEmpty(directory)) return;
            using (var image = new Bitmap(host.Width, host.Height))
            {
                host.DrawToBitmap(image, new Rectangle(Point.Empty, host.Size));
                image.Save(System.IO.Path.Combine(directory, $"health144-{width}-{height}-{stage}.png"));
            }
        }

        private static T Find<T>(Control parent, string name) where T : Control =>
            (T)parent.Controls.Find(name, true).Single();

        private static void ClickLink(LinkLabel link) =>
            typeof(LinkLabel).GetMethod("OnLinkClicked", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(link, new object[] { new LinkLabelLinkClickedEventArgs(link.Links[0]) });

        private static TreeNode[] Nodes(TreeView navigator) => navigator.Nodes.Cast<TreeNode>()
            .SelectMany(group => group.Nodes.Cast<TreeNode>()).ToArray();

        /// <summary>The text the combo box's own list holds for an item, which is what it draws.</summary>
        private static string NativeListText(ComboBox comboBox, int index)
        {
            var length = (int)SendMessage(comboBox.Handle, 0x0149 /* CB_GETLBTEXTLEN */, (IntPtr)index, IntPtr.Zero);
            Assert.IsTrue(length >= 0, $"The combo box has no item {index}.");
            var text = new StringBuilder(length + 1);
            SendMessage(comboBox.Handle, 0x0148 /* CB_GETLBTEXT */, (IntPtr)index, text);
            return text.ToString();
        }

        /// <summary>The text a closed drop-down list shows, read from the window rather than from ComboBox.Text.</summary>
        private static string NativeWindowText(Control control)
        {
            var text = new StringBuilder(GetWindowTextLength(control.Handle) + 1);
            GetWindowText(control.Handle, text, text.Capacity);
            return text.ToString();
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, StringBuilder lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr window);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr window, StringBuilder text, int maxCount);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr window, int relationship);

        [DllImport("user32.dll")]
        private static extern IntPtr SetActiveWindow(IntPtr window);

        [DllImport("user32.dll")]
        private static extern IntPtr GetActiveWindow();

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumThreadWindows(uint threadId, EnumWindowCallback callback, IntPtr param);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr window, StringBuilder className, int maxCount);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr window);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowEnabled(IntPtr window);

        [return: MarshalAs(UnmanagedType.Bool)]
        private delegate bool EnumWindowCallback(IntPtr window, IntPtr param);

        private static string DescribeStaWindows(uint nativeThreadId)
        {
            if (nativeThreadId == 0) return "unavailable (STA has not started)";

            var windows = new List<string>();
            EnumThreadWindows(nativeThreadId, (window, _) =>
            {
                if (!IsWindowVisible(window)) return true;

                // Inspect native metadata only. Reading a same-process title can send WM_GETTEXT
                // to the very thread that timed out; its contents could also contain test data.
                var className = new StringBuilder(256);
                var name = GetClassName(window, className, className.Capacity) == 0 ? "(unknown)" : className.ToString();
                windows.Add($"{name} ({(IsWindowEnabled(window) ? "enabled" : "disabled")})");
                return windows.Count < 10;
            }, IntPtr.Zero);
            return windows.Count == 0 ? "none" : string.Join(", ", windows);
        }

        private static void RunOnSta(Action action, TimeSpan? watchdogTimeout = null, [CallerMemberName] string testName = null)
        {
            // This is a hang guard, not a performance assertion. Busy machines can take over 30 s
            // to render a healthy test. Never retry a timed-out action or dismiss its dialogs.
            var timeout = watchdogTimeout ?? TimeSpan.FromSeconds(120);
            var phase = "starting the STA";
            uint nativeThreadId = 0;
            Exception failure = null;
            var thread = new Thread(() =>
            {
                try
                {
                    Volatile.Write(ref nativeThreadId, GetCurrentThreadId());
                    Volatile.Write(ref phase, "enabling visual styles");
                    Application.EnableVisualStyles();
                    Volatile.Write(ref phase, "running the test action");
                    action();
                }
                catch (Exception ex) { failure = ex; }
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            var elapsed = Stopwatch.StartNew();
            thread.Start();
            if (!thread.Join(timeout))
            {
                var threadId = Volatile.Read(ref nativeThreadId);
                Assert.Fail($"Installer UI test {testName} did not finish after {elapsed.Elapsed:g} (limit {timeout:g}). "
                    + $"STA phase: {Volatile.Read(ref phase)}; managed thread state: {thread.ThreadState}; native thread ID: {threadId}; "
                    + $"visible top-level windows: {DescribeStaWindows(threadId)}. The background STA was not aborted.");
            }
            if (failure != null) ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}

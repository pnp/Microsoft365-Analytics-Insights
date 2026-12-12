using App.ControlPanel.Engine;
using App.ControlPanel.Engine.Entities;
using App.ControlPanel.Engine.Models;
using Azure.Identity;
using Azure.ResourceManager;
using Common.Entities.Installer;
using DataUtils;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;

namespace App.ControlPanel.Frames.InstallWizardPages
{
    public partial class AzureBaseConfigControl : UserControl
    {
        private SubscriptionInputMethod _subscriptionFormInputMethod;
        const string NO_REGION_SELECTION_TEXT = "---";
        const string PERF_TIER_TESTING = "Testing";
        const string PERF_TIER_PROD = "Production";
        public AzureBaseConfigControl()
        {
            InitializeComponent();
            lblGUIAzureConfigDesc.Top = lblGUIAzureConfigHeader.Bottom + 4;
            ConfigureTierDetails(grpTestingTierDetails, label3, lnkPlanLevelB1, label4, lnkSQLLevelBasic);
            ConfigureTierDetails(grpProdTierDetails, label6, lnkPlanLevelB2, label5, lnkSQLLevelStandard);
            flowLayoutPanel1.AutoSize = true;
            flowLayoutPanel1.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            flowLayoutPanel1.FlowDirection = FlowDirection.TopDown;
            flowLayoutPanel1.WrapContents = false;
            cmbEnvType.Items.Clear();
            cmbEnvType.Items.AddRange(new string[] { PERF_TIER_TESTING, PERF_TIER_PROD });
            if (components == null) components = new System.ComponentModel.Container();
            _subscriptionToolTip = new ToolTip(components);
            cmbSubscriptions.FontChanged += cmbSubscriptions_FontOrSizeChanged;
            cmbSubscriptions.SizeChanged += cmbSubscriptions_FontOrSizeChanged;
            // A main window fitted to a short screen is shorter than this page's design, so the page scrolls.
            AutoScroll = true;
        }

        private readonly ToolTip _subscriptionToolTip;

        // How far the controls below the subscription picker are moved down, to make room for the taller manual-entry group.
        private int _belowSubscriptionShift;

        // How far the page was scrolled sideways on the picker, and then in manual entry, when manual entry was opened.
        private int _pickerScrollX, _manualScrollX;

        private static void ConfigureTierDetails(Panel panel, Label planCaption, LinkLabel planLink,
            Label sqlCaption, LinkLabel sqlLink)
        {
            var rows = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                FlowDirection = FlowDirection.TopDown, WrapContents = false };
            foreach (var pair in new[] { new Control[] { planCaption, planLink }, new Control[] { sqlCaption, sqlLink } })
            {
                var row = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false };
                row.Controls.AddRange(pair);
                rows.Controls.Add(row);
            }
            panel.AutoSize = true;
            panel.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            panel.Controls.Add(rows);
        }

        public event EventHandler<bool> LoadingSubscriptionStateChange;

        public Func<AppRegistrationCredentials> OnNeedAppRegistrationCredentials;

        private AppRegistrationCredentials _refreshSubsAccount;
        void EnsureAzureLocationsPopulated()
        {
            if (cmbLocation.Items.Count > 0)
            {
                return;
            }
            foreach (var region in AzurePublicCloudEnumerator.GetAzureLocations().OrderBy(v => v.Name))
            {
                cmbLocation.Items.Add(region.Name);
            }
            cmbLocation.Items.Add(NO_REGION_SELECTION_TEXT);


            SetSubscriptionInputMethod(SubscriptionInputMethod.Picker);

            grpSubDetails.Location = cmbSubscriptions.Location;
        }

        private void btnRefreshUISubs()
        {
            // Get the credentials from parent
            this._refreshSubsAccount = OnNeedAppRegistrationCredentials?.Invoke();

            var accountErrors = _refreshSubsAccount.GetValidationErrors();
            if (accountErrors.Count > 0)
            {
                MessageBox.Show("Please enter valid credentials to be able to refresh Azure subscriptions.", "Can't Refresh", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            refreshSubbackgroundWorker.RunWorkerAsync();
            LoadingSubscriptionStateChange?.Invoke(this, true);
        }

        private void refreshSubbackgroundWorker_DoWork(object sender, System.ComponentModel.DoWorkEventArgs e)
        {
            e.Result = GetSubscriptions();
        }

        #region Props

        public AzureSubscription AzureSubscription
        {
            get
            {
                if (_subscriptionFormInputMethod == SubscriptionInputMethod.Picker)
                {
                    return cmbSubscriptions.SelectedItem as AzureSubscription;
                }
                else
                {
                    return new AzureSubscription(txtSubscriptionId.Text, txtSubscriptionName.Text);
                }
            }
            set
            {
                if (value != null && value.IsValidSubscription)
                {
                    // Each configuration load creates a new instance, so look for the same subscription id rather than the same
                    // object; otherwise reopening a configuration lists its subscription again.
                    var index = IndexOfSubscription(value);
                    if (index < 0)
                    {
                        cmbSubscriptions.Items.Add(value);
                    }
                    else if (string.Equals(cmbSubscriptions.GetItemText(cmbSubscriptions.Items[index]), cmbSubscriptions.GetItemText(value), StringComparison.Ordinal))
                    {
                        cmbSubscriptions.Items[index] = value;
                    }
                    else
                    {
                        // Replacing an item whose text differs only in case keeps the old text on screen: the combo box
                        // compares the two ignoring case and leaves its own list alone.
                        cmbSubscriptions.Items.RemoveAt(index);
                        cmbSubscriptions.Items.Insert(index, value);
                    }
                    cmbSubscriptions.SelectedItem = value;
                    FitSubscriptionPicker();
                    ShowSubscriptionNameAsToolTip();
                }
                else
                {
                    cmbSubscriptions.SelectedItem = null;
                }
            }
        }

        public string ResourceGroup
        {
            get { return txtResourceGroup.Text; }
            set { txtResourceGroup.Text = value; }
        }
        public string AzureLocationString
        {
            get
            {
                var location = string.Empty;
                if (cmbLocation.SelectedItem != null)
                {
                    location = cmbLocation.SelectedItem.ToString();
                }
                return location;
            }
            set
            {
                EnsureAzureLocationsPopulated();
                if (string.IsNullOrEmpty(value))
                {
                    cmbLocation.SelectedItem = NO_REGION_SELECTION_TEXT;
                }
                else
                {
                    cmbLocation.SelectedItem = value;
                }
            }
        }

        public EnvironmentTypeEnum EnvironmentType
        {
            get
            {
                if (cmbEnvType.SelectedItem?.ToString() == PERF_TIER_PROD)
                {
                    return EnvironmentTypeEnum.Production;
                }
                else
                {
                    return EnvironmentTypeEnum.Testing;
                }
            }
            set
            {
                if (value == EnvironmentTypeEnum.Production)
                {
                    cmbEnvType.SelectedItem = PERF_TIER_PROD;
                }
                else
                {
                    cmbEnvType.SelectedItem = PERF_TIER_TESTING;
                }
                RefreshPerformanceTierUI();
            }
        }

        public List<AzTag> Tags
        {
            get
            {
                return tagsEditor.Tags;
            }
            set
            {
                tagsEditor.Tags = value;
            }
        }

        #endregion

        /// <summary>
        /// Retrieves list of Azure subscriptions on worker thread
        /// </summary>
        List<AzureSubscription> GetSubscriptions()
        {
            var subs = new List<AzureSubscription>();

            var creds = new ClientSecretCredential(this._refreshSubsAccount.DirectoryId, _refreshSubsAccount.ClientId, this._refreshSubsAccount.Secret);
            var client = new ArmClient(creds);

            foreach (var sub in client.GetSubscriptions())
            {
                subs.Add(new AzureSubscription(sub.Data.SubscriptionId, sub.Data.DisplayName));
            }

            return subs;
        }

        private void refreshSubbackgroundWorker_RunWorkerCompleted(object sender, System.ComponentModel.RunWorkerCompletedEventArgs e)
        {
            LoadingSubscriptionStateChange?.Invoke(this, false);
            if (e.Error != null)
            {
                var rootError = CommonExceptionHandler.GetRootException(e.Error);
                MessageBox.Show(rootError.Message, "Couldn't Refresh Subscriptions", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
            }
            else
            {
                if (e.Result is List<AzureSubscription>)
                {
                    List<AzureSubscription> results = e.Result as List<AzureSubscription>;
                    cmbSubscriptions.Items.Clear();
                    if (results.Count > 0)
                    {
                        foreach (var sub in results)
                        {
                            cmbSubscriptions.Items.Add(sub);
                        }

                        cmbSubscriptions.SelectedIndex = 0;
                    }
                    else
                    {
                        MessageBox.Show("No subscriptions found. Does the installer account have permissions to read the subscription details?", "Refresh Subscriptions", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
                    }
                    FitSubscriptionPicker();
                    ShowSubscriptionNameAsToolTip();
                }
                else
                {
                    MessageBox.Show("Unexpected results from query.", "Couldn't Refresh Subscriptions", MessageBoxButtons.OK, MessageBoxIcon.Exclamation);
                }
            }
        }

        private void cmbSubscriptions_SelectedValueChanged(object sender, EventArgs e)
        {
            txtSubscriptionName.Text = cmbSubscriptions.SelectedText;
            ShowSubscriptionNameAsToolTip();
        }

        private void cmbSubscriptions_FontOrSizeChanged(object sender, EventArgs e) => FitSubscriptionPicker();

        private int IndexOfSubscription(AzureSubscription subscription)
        {
            for (var i = 0; i < cmbSubscriptions.Items.Count; i++)
            {
                if (ReferenceEquals(cmbSubscriptions.Items[i], subscription)
                    || (!string.IsNullOrEmpty(subscription.SubId) && cmbSubscriptions.Items[i] is AzureSubscription listed
                        && string.Equals(listed.SubId, subscription.SubId, StringComparison.OrdinalIgnoreCase)))
                {
                    return i;
                }
            }
            return -1;
        }

        /// <summary>
        /// A subscription name can be longer than the box. Make the drop-down list as wide as the longest name.
        /// </summary>
        private void FitSubscriptionPicker()
        {
            var widest = cmbSubscriptions.Items.Cast<object>()
                .Select(item => TextRenderer.MeasureText(cmbSubscriptions.GetItemText(item), cmbSubscriptions.Font,
                    System.Drawing.Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width)
                .DefaultIfEmpty(0).Max();
            var scrollBar = cmbSubscriptions.Items.Count > cmbSubscriptions.MaxDropDownItems ? SystemInformation.VerticalScrollBarWidth : 0;
            // 10 px for the list's borders and the item's text padding.
            cmbSubscriptions.DropDownWidth = Math.Max(cmbSubscriptions.Width, widest + scrollBar + 10);
        }

        /// <summary>
        /// Show the selected name as a tooltip, in case the closed box cuts it off. Call this only when the selection changes:
        /// while the box's window is being created it reports no selection, and resizes, before it restores the selection.
        /// </summary>
        private void ShowSubscriptionNameAsToolTip()
        {
            _subscriptionToolTip?.SetToolTip(cmbSubscriptions, cmbSubscriptions.SelectedItem?.ToString());
        }

        private void btnSwitchSubscriptionInput_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            SwitchSubscriptionInputMethod();
        }

        void SwitchSubscriptionInputMethod()
        {
            switch (_subscriptionFormInputMethod)
            {
                case SubscriptionInputMethod.Picker:
                    SetSubscriptionInputMethod(SubscriptionInputMethod.Manual);
                    break;
                case SubscriptionInputMethod.Manual:
                    SetSubscriptionInputMethod(SubscriptionInputMethod.Picker);
                    break;
                default:
                    throw new NotSupportedException("No idea");
            }
        }

        void SetSubscriptionInputMethod(SubscriptionInputMethod method)
        {
            // Lay the page out unscrolled: a control that has never been shown has no window, so scrolling does not move it,
            // and the manual-entry group would open below its label, by as far as the page was scrolled.
            var previous = _subscriptionFormInputMethod;
            var scrolled = AutoScrollPosition;
            AutoScrollPosition = System.Drawing.Point.Empty;

            cmbSubscriptions.Visible = (method == SubscriptionInputMethod.Picker);
            btnRefreshSubs.Visible = (method == SubscriptionInputMethod.Picker);

            grpSubDetails.Visible = (method == SubscriptionInputMethod.Manual);

            switch (method)
            {
                case SubscriptionInputMethod.Picker:
                    btnSwitchSubscriptionInput.Text = "Enter manually";
                    break;
                case SubscriptionInputMethod.Manual:
                    btnSwitchSubscriptionInput.Text = "Select from list";
                    break;
                default:
                    throw new NotSupportedException("No idea what to do");
            }

            _subscriptionFormInputMethod = method;
            MakeRoomForManualSubscription(method == SubscriptionInputMethod.Manual);

            // Manual entry is narrower than the picker and its Refresh button, so it can't scroll as far sideways. Going back
            // to the picker returns to the picker's own sideways position if the page is still where manual entry left it,
            // and leaves the page where it is if the operator has scrolled it somewhere else. What decides is where the page is
            // now, not how it got there: OnLayout moves "where manual entry left it" with a resize, and a scroll that a resize
            // has since pushed back onto that position has left nothing of the operator's to keep.
            var x = -scrolled.X;
            if (method == SubscriptionInputMethod.Picker && previous == SubscriptionInputMethod.Manual && x == _manualScrollX)
            {
                x = _pickerScrollX;
            }
            AutoScrollPosition = new System.Drawing.Point(x, -scrolled.Y);
            if (method == SubscriptionInputMethod.Manual)
            {
                _pickerScrollX = -scrolled.X;
                _manualScrollX = -AutoScrollPosition.X;
            }
        }

        // A resize moves the page sideways by itself: layout clamps the position to the new scroll range, and returns it to the
        // left edge when the sideways scroll bar goes. That is not the operator scrolling, so while manual entry shows and the
        // page is still where manual entry left it, the position that switching back to the picker compares with moves with it.
        protected override void OnLayout(LayoutEventArgs e)
        {
            var before = -AutoScrollPosition.X;
            base.OnLayout(e);
            if (_subscriptionFormInputMethod == SubscriptionInputMethod.Manual && before == _manualScrollX)
            {
                _manualScrollX = -AutoScrollPosition.X;
            }
        }

        /// <summary>
        /// The manual-entry group takes the picker's place but is taller, so it covered the "Tags for Azure Resources" heading.
        /// While the group shows, move everything below the picker down to clear it; move it back when the group hides.
        /// </summary>
        private void MakeRoomForManualSubscription(bool manual)
        {
            var firstBelow = label8.Top - _belowSubscriptionShift;
            var shift = manual ? Math.Max(0, grpSubDetails.Bottom + 6 - firstBelow) : 0;
            if (shift == _belowSubscriptionShift)
            {
                return;
            }
            var threshold = label8.Top;
            SuspendLayout();
            foreach (Control control in Controls)
            {
                if (control != grpSubDetails && control.Top >= threshold)
                {
                    control.Top += shift - _belowSubscriptionShift;
                }
            }
            ResumeLayout();
            _belowSubscriptionShift = shift;
        }

        enum SubscriptionInputMethod
        {
            Picker,
            Manual
        }

        private void btnRefreshSubs_Click(object sender, EventArgs e)
        {
            btnRefreshUISubs();
        }

        private void cmbEnvType_SelectedIndexChanged(object sender, EventArgs e)
        {
            RefreshPerformanceTierUI();
        }

        private void RefreshPerformanceTierUI()
        {
            grpProdTierDetails.Visible = cmbEnvType.SelectedItem?.ToString() == PERF_TIER_PROD;
            grpTestingTierDetails.Visible = cmbEnvType.SelectedItem?.ToString() != PERF_TIER_PROD;
        }

        private void lnkPlanLevelB1_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            OpenUrl("https://azure.microsoft.com/en-us/pricing/details/app-service/windows/");
        }

        private void lnkSQLLevelBasic_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            OpenUrl("https://azure.microsoft.com/en-us/pricing/details/azure-sql-database/single/");
        }

        private void lnkPlanLevelB2_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            OpenUrl("https://azure.microsoft.com/en-us/pricing/details/app-service/windows/");
        }

        private void lnkSQLLevelStandard_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            OpenUrl("https://azure.microsoft.com/en-us/pricing/details/azure-sql-database/single/");
        }

        void OpenUrl(string url)
        {
            System.Diagnostics.Process.Start(url);
        }

        private void AzureBaseConfigControl_Load(object sender, EventArgs e)
        {
            RefreshPerformanceTierUI();
        }
    }
}

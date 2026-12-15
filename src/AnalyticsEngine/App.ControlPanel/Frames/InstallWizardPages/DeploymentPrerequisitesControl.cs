using App.ControlPanel.Engine;
using App.ControlPanel.Engine.Prerequisites;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

namespace App.ControlPanel.Frames.InstallWizard
{
    /// <summary>
    /// The installer's prerequisites page. It opens on what has to be granted, ordered by who does it. The owner filter
    /// narrows the list to one person's items; the other views explain each grant by workload or list everything.
    /// Built in code: there is no designer file.
    /// </summary>
    public sealed class DeploymentPrerequisitesControl : UserControl
    {
        private const string GrantsView = "grants";
        private const string WorkloadsView = "workloads";
        private const string OptionalResourcesView = "optional-resources";
        private const string AllView = "all";
        private const string WikiReference = "https://github.com/pnp/Microsoft365-Analytics-Insights/wiki";
        private const string GrantsHelp = "What has to be registered, consented or assigned for the selected imports, grouped by who does it. "
            + "Items marked Installer (automatic) are assigned by the installer during deployment and need no action. "
            + "Blockers are listed first whatever their category. Azure resources and setup checks are under All requirements. "
            + "Choose an owner under Show items for to see everything one person has to do.";
        private const string AllHelp = "Every item for the current selections, most urgent first: blockers, then required items, checks and optional extras. "
            + "Each item's details say who sets it up and whether the installer does it for you.";
        private const string InstallerHelp = "Installer (automatic): no action needed. The installer does these during deployment; they are listed so that the owners can review them.";
        private const string WorkloadsHelp = "For each selected import, these are the runtime app's API permissions/connections and the reason it needs them. "
            + "Graph and Office 365 Management APIs are different audiences. Optional extras are labelled; a 'None' row means no Graph/Activity API application grant, not that the workload needs no setup.";
        private const string OptionalResourcesHelp = "These add-on services are currently selected. Review what functionality would be lost and where to turn provisioning off. "
            + "Service Bus is required while Teams calls import is selected. ";

        private readonly TableLayoutPanel _layout;
        private readonly Label _title = new Label
        {
            Name = "prerequisiteTitle", Text = "Deployment prerequisites", AutoSize = true, Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 0, 8)
        };
        private readonly Label _summary = new Label { Name = "prerequisiteSummary", AutoSize = true, Dock = DockStyle.Fill, UseMnemonic = false };
        private readonly ComboBox _ownerFilter = new ComboBox
        {
            Name = "prerequisiteOwner", DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Show the items for one owner"
        };
        private readonly Label _selection = new Label { Name = "prerequisiteWorkloads", AutoSize = true, Dock = DockStyle.Fill, UseMnemonic = false };
        private readonly Label _status = new Label { Name = "prerequisiteStatus", AutoSize = true, Dock = DockStyle.Fill, UseMnemonic = false };
        private readonly Label _categoryHelp = new Label
        {
            Name = "prerequisiteCategoryHelp", AutoSize = true, Dock = DockStyle.Fill, UseMnemonic = false,
            Margin = new Padding(0, 0, 0, 8)
        };
        private readonly ComboBox _category = new ComboBox
        {
            Name = "prerequisiteCategory", DropDownStyle = ComboBoxStyle.DropDownList,
            Width = 310, AccessibleName = "Prerequisite view or category"
        };
        private readonly DataGridView _requirements = new DataGridView
        {
            Name = "prerequisiteRequirements", Dock = DockStyle.Fill, ReadOnly = true,
            AllowUserToAddRows = false, AllowUserToDeleteRows = false, AllowUserToResizeRows = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells,
            RowHeadersVisible = false, MultiSelect = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            BackgroundColor = SystemColors.Window, BorderStyle = BorderStyle.FixedSingle,
            AccessibleName = "Requirements for the selected workloads", AutoGenerateColumns = false
        };
        private readonly RichTextBox _details = new RichTextBox
        {
            Name = "prerequisiteDetails", Dock = DockStyle.Fill, ReadOnly = true, DetectUrls = false,
            ScrollBars = RichTextBoxScrollBars.Vertical, BorderStyle = BorderStyle.FixedSingle, BackColor = SystemColors.Window,
            AccessibleName = "Selected requirement, scope, setup responsibility and checks"
        };
        private readonly LinkLabel _reference = new LinkLabel
        {
            Name = "prerequisiteReference", AutoSize = true, Text = "Open re&ference",
            AccessibleDescription = "Opens the reference for the selected requirement in your browser."
        };
        private Font _titleFont;
        private Font _boldFont;
        private Font _detailTitleFont;
        private DeploymentPrerequisiteReport _report;
        private PrerequisiteDetail _shownDetail;
        private PrerequisiteOwner? _owner;
        private bool _refreshingCategories;
        private bool _refreshingOwners;
        private bool _populating;
        private bool _viewChosen;

        private sealed class ViewChoice
        {
            public string Key { get; }
            public PrerequisiteCategory? Category { get; }
            private readonly string _label;
            public ViewChoice(string key, string label, PrerequisiteCategory? category = null)
            { Key = key; Category = category; _label = label; }
            public override string ToString() => _label;
        }

        private sealed class OwnerChoice
        {
            public PrerequisiteOwner? Owner { get; }
            private readonly string _label;
            public OwnerChoice(PrerequisiteOwner? owner, string label) { Owner = owner; _label = label; }
            public override string ToString() => _label;
        }

        [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public Func<SolutionInstallConfig> ConfigurationProvider { get; set; }

        [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public DeploymentPrerequisiteReport Report => _report;

        public DeploymentPrerequisitesControl()
        {
            Name = "deploymentPrerequisites";
            Font = new Font("Segoe UI", 9F);
            AutoScaleMode = AutoScaleMode.Font;
            AutoScroll = true;
            _layout = new TableLayoutPanel
            {
                Name = "prerequisiteLayout", Dock = DockStyle.Top, Padding = new Padding(16),
                ColumnCount = 1, RowCount = 9, MinimumSize = new Size(0, Font.Height * 38)
            };
            _layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (var row = 0; row < 4; row++) _layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _layout.RowStyles.Add(new RowStyle(SizeType.Percent, 58));
            _layout.RowStyles.Add(new RowStyle(SizeType.Percent, 42));
            for (var row = 6; row < 9; row++) _layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            UpdateFonts();
            _layout.Controls.Add(_title, 0, 0);
            _summary.Margin = new Padding(0, 0, 0, 8);
            _layout.Controls.Add(_summary, 0, 1);
            var toolbar = new FlowLayoutPanel
            {
                Name = "prerequisiteActions", Dock = DockStyle.Fill, AutoSize = true,
                WrapContents = true, Margin = new Padding(0, 0, 0, 8)
            };
            toolbar.Controls.Add(LabelledChoice("prerequisiteView", "&View:", _category));
            toolbar.Controls.Add(LabelledChoice("prerequisiteOwnerFilter", "Sho&w items for:", _ownerFilter));
            var refresh = new Button
            {
                Name = "refreshPrerequisites", Text = "&Refresh", AutoSize = true,
                Padding = new Padding(6, 3, 6, 3), Margin = new Padding(0, 2, 6, 2)
            };
            refresh.Click += Refresh_Click;
            var export = new Button
            {
                Name = "exportPrerequisites", Text = "&Export Markdown...", AutoSize = true,
                Padding = new Padding(6, 3, 6, 3), Margin = new Padding(0, 2, 0, 2),
                AccessibleDescription = "Save the full prerequisites report, regardless of the view or owner filter. No credentials or entered resource values are included."
            };
            export.Click += Export_Click;
            // The buttons wrap as one group, and Anchor Left centres each group vertically in its toolbar row.
            var buttons = new FlowLayoutPanel
            {
                Name = "prerequisiteButtons", AutoSize = true, WrapContents = false,
                Anchor = AnchorStyles.Left, Margin = new Padding(0)
            };
            buttons.Controls.Add(refresh);
            buttons.Controls.Add(export);
            toolbar.Controls.Add(buttons);
            _layout.Controls.Add(toolbar, 0, 2);
            _layout.Controls.Add(_categoryHelp, 0, 3);
            _requirements.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            _requirements.DefaultCellStyle.Padding = new Padding(5);
            _requirements.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            // Requirement stays column 0 because it is visible in every view; display order is set separately.
            _requirements.Columns.Add(Column("Requirement", "Requirement", 30));
            _requirements.Columns.Add(Column("Identity", "Identity / type", 22));
            _requirements.Columns.Add(Column("Workloads", "Needed for", 20));
            _requirements.Columns.Add(Column("Why", "Why needed", 35));
            _requirements.Columns.Add(Column("Status", "Status", 11));
            _requirements.Columns.Add(Column("Category", "Category", 16));
            _requirements.Columns.Add(Column("Owner", "Owner", 18));
            _requirements.Columns.Add(Column("When", "When", 13));
            var displayOrder = new[] { "Status", "Requirement", "Category", "Identity", "Owner", "When", "Workloads", "Why" };
            for (var index = 0; index < displayOrder.Length; index++) _requirements.Columns[displayOrder[index]].DisplayIndex = index;
            FitShortColumns();
            _requirements.CellFormatting += Requirements_CellFormatting;
            _requirements.CurrentCellChanged += Requirements_CurrentCellChanged;
            _requirements.DefaultCellStyleChanged += Requirements_CellStyleChanged;
            _requirements.ColumnHeadersDefaultCellStyleChanged += Requirements_CellStyleChanged;
            _requirements.Resize += Requirements_Resize;
            _layout.Controls.Add(_requirements, 0, 4);
            var detailLayout = new TableLayoutPanel
            {
                Name = "prerequisiteDetailLayout", Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2,
                Margin = new Padding(0, 8, 0, 0)
            };
            detailLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            detailLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            detailLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            detailLayout.Controls.Add(_details, 0, 0);
            detailLayout.Controls.Add(_reference, 0, 1);
            _reference.LinkClicked += Reference_LinkClicked;
            _layout.Controls.Add(detailLayout, 0, 5);
            _selection.Margin = new Padding(0, 10, 0, 0);
            _layout.Controls.Add(_selection, 0, 6);
            _layout.Controls.Add(new Label
            {
                Name = "prerequisiteNotice", Text = DeploymentPrerequisiteReport.ScopeNotice, UseMnemonic = false,
                AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 8, 0, 0)
            }, 0, 7);
            _status.Text = DeploymentPrerequisiteReport.PrivacyNotice;
            _status.Margin = new Padding(0, 4, 0, 0);
            _layout.Controls.Add(_status, 0, 8);
            Controls.Add(_layout);
            _category.SelectedIndexChanged += Category_SelectedIndexChanged;
            _ownerFilter.SelectedIndexChanged += Owner_SelectedIndexChanged;
            RefreshConfiguration(new SolutionInstallConfig());
        }

        /// <summary>Keeps a label beside its drop-down when the toolbar wraps.</summary>
        private static FlowLayoutPanel LabelledChoice(string name, string label, ComboBox choice)
        {
            var pair = new FlowLayoutPanel
            {
                Name = name, AutoSize = true, WrapContents = false,
                Anchor = AnchorStyles.Left, Margin = new Padding(0, 2, 12, 2)
            };
            pair.Controls.Add(new Label
            {
                Name = name + "Label", Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 6, 0)
            });
            choice.Margin = new Padding(0);
            pair.Controls.Add(choice);
            choice.SizeChanged += Choice_SizeChanged;
            Choice_SizeChanged(choice, EventArgs.Empty);
            return pair;
        }

        private static void Choice_SizeChanged(object sender, EventArgs e)
        {
            var choice = (ComboBox)sender;
            choice.Parent.MinimumSize = new Size(0, choice.Height + choice.Margin.Vertical);
        }

        private static DataGridViewTextBoxColumn Column(string name, string title, int weight) =>
            new DataGridViewTextBoxColumn
            {
                Name = name, HeaderText = title, FillWeight = weight, MinimumWidth = 60,
                SortMode = DataGridViewColumnSortMode.Automatic
            };

        private void UpdateFonts()
        {
            var previous = new[] { _titleFont, _boldFont, _detailTitleFont };
            _titleFont = new Font(Font.FontFamily, Font.Size * 2, FontStyle.Bold);
            _boldFont = new Font(Font, FontStyle.Bold);
            _detailTitleFont = new Font(Font.FontFamily, Font.Size * 1.25F, FontStyle.Bold);
            _title.Font = _titleFont;
            _summary.Font = _boldFont;
            ApplyRowFonts();
            FitShortColumns();
            foreach (var font in previous) font?.Dispose();
        }

        /// <summary>Lets the short columns wrap between words without clipping a word, at any font size.</summary>
        private void FitShortColumns()
        {
            if (_requirements.Columns.Count == 0) return;
            FitWords("Status", Enum.GetValues(typeof(PrerequisiteStatus)).Cast<PrerequisiteStatus>()
                .Select(DeploymentPrerequisiteReport.StatusTitle));
            FitWords("Category", Enum.GetValues(typeof(PrerequisiteCategory)).Cast<PrerequisiteCategory>()
                .Select(DeploymentPrerequisiteReport.CategoryTitle));
            FitWords("Owner", Enum.GetValues(typeof(PrerequisiteOwner)).Cast<PrerequisiteOwner>()
                .Select(DeploymentPrerequisiteReport.OwnerTitle));
            FitWords("When", Enum.GetValues(typeof(PrerequisiteStage)).Cast<PrerequisiteStage>()
                .Select(DeploymentPrerequisiteReport.StageTitle));
            FitColumnsToWidth();
        }

        private void FitWords(string column, IEnumerable<string> titles)
        {
            // Blocker rows are bold, so measure in bold.
            var widest = titles.SelectMany(title => title.Split(' ')).Max(word => TextRenderer.MeasureText(word, _boldFont).Width);
            _requirements.Columns[column].MinimumWidth = Math.Max(60, widest + _requirements.DefaultCellStyle.Padding.Horizontal + 6);
        }

        protected override void OnFontChanged(EventArgs e)
        {
            base.OnFontChanged(e);
            if (_layout == null) return;
            UpdateFonts();
            _layout.MinimumSize = new Size(0, Font.Height * 38);
            // A font change resets the formatting of the whole details box, so draw it again.
            RenderDetail(_shownDetail);
            UpdateLayoutHeight();
        }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            UpdateLayoutHeight();
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (!disposing) return;
            _titleFont?.Dispose();
            _boldFont?.Dispose();
            _detailTitleFont?.Dispose();
        }

        private void UpdateLayoutHeight()
        {
            if (_layout == null) return;
            FitToItems(_category);
            FitToItems(_ownerFilter);
            var width = Math.Max(100, ClientSize.Width - _layout.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth);
            var headerAndFooter = _layout.Padding.Vertical;
            foreach (Control control in _layout.Controls)
            {
                var row = _layout.GetRow(control);
                if (row == 4 || row == 5) continue;
                headerAndFooter += control.GetPreferredSize(new Size(Math.Max(100, width - control.Margin.Horizontal), 0)).Height
                    + control.Margin.Vertical;
            }
            // Grow the page instead of letting wrapped selections squeeze either reading viewport away.
            _layout.Height = Math.Max(ClientSize.Height, headerAndFooter + Font.Height * 22);
        }

        private static void FitToItems(ComboBox choice)
        {
            if (choice.Items.Count > 0)
                choice.Width = choice.Items.Cast<object>().Max(item => TextRenderer.MeasureText(item.ToString(), choice.Font).Width)
                    + SystemInformation.VerticalScrollBarWidth + 24;
        }

        public void RefreshConfiguration(SolutionInstallConfig config)
        {
            _report = DeploymentPrerequisites.Build(config);
            var blockers = CountStatus(PrerequisiteStatus.Blocker);
            _summary.Text = "Selected imports: " + _report.Workloads.Count
                + (blockers > 0 ? "  |  Blockers: " + blockers : "")
                + "  |  Required: " + CountStatus(PrerequisiteStatus.Required)
                + "  |  Checks: " + CountStatus(PrerequisiteStatus.Check)
                + "  |  Optional: " + CountStatus(PrerequisiteStatus.Optional);
            _selection.Text = _report.Workloads.Count == 0 ? "No workloads selected. Choose workloads to build an import-specific request."
                : "Selected: " + string.Join(", ", _report.Workloads);
            _selection.Text += _report.OptionalComponents.Count == 0 ? "\r\nNo Text Analytics, Service Bus or Azure OpenAI add-on is selected."
                : "\r\nSelected add-on services: " + string.Join("; ", _report.OptionalComponents.Select(c =>
                    c.Name + (c.CanRemoveWithoutChangingImports ? "" : " (required for Calls)")))
                + ". Review Selected optional resources to see what could be left out.";
            if (config.SolutionConfig?.ImportTaskSettings?.Calls == true && !config.ServiceBusEnabled)
                _selection.Text += "\r\nTeams calls import requires Service Bus, but Service Bus provisioning is currently off.";
            _status.Text = DeploymentPrerequisiteReport.PrivacyNotice;
            RefreshOwners();
            RefreshViews();
            if (_owner.HasValue && !ViewShowsOwner(SelectedView, _owner.Value)) SelectView(AllView);
            PopulateRequirements();
            UpdateLayoutHeight();
        }

        private int CountStatus(PrerequisiteStatus status) => _report.Requirements.Count(r => r.Status == status);

        private void RefreshOwners()
        {
            _refreshingOwners = true;
            _ownerFilter.BeginUpdate();
            try
            {
                var groups = _report.ByOwner();
                if (_owner.HasValue && !groups.Any(g => g.Key == _owner.Value)) _owner = null;
                _ownerFilter.Items.Clear();
                _ownerFilter.Items.Add(new OwnerChoice(null, "Everyone (" + _report.Requirements.Count + ")"));
                foreach (var group in groups)
                    _ownerFilter.Items.Add(new OwnerChoice(group.Key,
                        DeploymentPrerequisiteReport.OwnerTitle(group.Key) + " (" + group.Value.Count + ")"));
            }
            finally
            {
                _ownerFilter.EndUpdate();
                _refreshingOwners = false;
            }
            SelectOwner();
        }

        private void SelectOwner()
        {
            _refreshingOwners = true;
            try
            {
                _ownerFilter.SelectedItem = _ownerFilter.Items.Cast<OwnerChoice>().First(choice => choice.Owner == _owner);
            }
            finally
            {
                _refreshingOwners = false;
            }
        }

        private ViewChoice SelectedView => _category.SelectedItem as ViewChoice;

        private void RefreshViews()
        {
            var previous = _viewChosen ? SelectedView?.Key : null;
            _refreshingCategories = true;
            _category.BeginUpdate();
            try
            {
                _category.Items.Clear();
                if (_report.Requirements.Any(InGrantsView))
                    _category.Items.Add(new ViewChoice(GrantsView, "What to grant"));
                if (_report.WorkloadPermissions.Count > 0)
                    _category.Items.Add(new ViewChoice(WorkloadsView, "Why, by workload"));
                if (_report.OptionalComponents.Count > 0)
                    _category.Items.Add(new ViewChoice(OptionalResourcesView, "Selected optional resources"));
                _category.Items.Add(new ViewChoice(AllView, "All requirements"));
                foreach (var category in _report.Requirements.Select(r => r.Category).Distinct().OrderBy(c => c))
                    _category.Items.Add(new ViewChoice("category-" + category, DeploymentPrerequisiteReport.CategoryTitle(category), category));
                _category.SelectedItem = _category.Items.Cast<ViewChoice>().FirstOrDefault(v => v.Key == previous) ?? _category.Items[0];
            }
            finally
            {
                _category.EndUpdate();
                _refreshingCategories = false;
            }
        }

        private void SelectView(string key)
        {
            _refreshingCategories = true;
            try
            {
                _category.SelectedItem = _category.Items.Cast<ViewChoice>().First(v => v.Key == key);
            }
            finally
            {
                _refreshingCategories = false;
            }
        }

        /// <summary>An owner filter only narrows All requirements, or a category in which that owner has items.</summary>
        private bool ViewShowsOwner(ViewChoice view, PrerequisiteOwner owner) =>
            view != null && (view.Key == AllView
                || view.Category.HasValue && _report.Requirements.Any(r => r.Category == view.Category.Value && r.Owners.Contains(owner)));

        private static bool InGrantsView(DeploymentRequirement requirement) => requirement.Status == PrerequisiteStatus.Blocker
            || requirement.Category != PrerequisiteCategory.AzureResources && requirement.Category != PrerequisiteCategory.OperationalChecks;

        private void RefreshCurrentConfiguration()
        {
            if (ConfigurationProvider != null) RefreshConfiguration(ConfigurationProvider());
        }

        private void PopulateRequirements()
        {
            if (_report == null) return;
            var sortedColumn = _requirements.SortedColumn;
            var sortOrder = _requirements.SortOrder;
            _populating = true;
            try
            {
                // Clear first: hiding a column that holds the current cell would move or reset it mid-update.
                _requirements.Rows.Clear();
                var view = SelectedView;
                var key = view?.Key ?? GrantsView;
                ConfigureColumns(key);
                if (key == WorkloadsView) AddWorkloadRows();
                else if (key == OptionalResourcesView) AddOptionalRows();
                else AddRequirementRows(key, view?.Category);
                ApplyRowFonts();
                if (sortedColumn != null && sortedColumn.Visible && sortOrder != SortOrder.None)
                    _requirements.Sort(sortedColumn, sortOrder == SortOrder.Descending ? ListSortDirection.Descending : ListSortDirection.Ascending);
                if (_requirements.Rows.Count > 0) _requirements.CurrentCell = _requirements.Rows[0].Cells["Requirement"];
            }
            finally
            {
                _populating = false;
            }
            FitColumnsToLongestWords();
            ShowSelectedRequirement();
        }

        /// <summary>
        /// A wrapped cell cuts a word that is wider than its column, with no ellipsis, and a permission name such as
        /// CopilotCostManagement-Assignment.Read.All or a host such as management.azure.com is one word. Keep every column,
        /// and its heading, at least as wide as its longest word. When the words cannot all fit, which only happens with
        /// much larger text, the grid scrolls sideways rather than cutting them.
        /// </summary>
        private void FitColumnsToLongestWords()
        {
            foreach (DataGridViewColumn column in _requirements.Columns)
            {
                var cellStyle = column.InheritedStyle;
                var headingStyle = column.HeaderCell.InheritedStyle;
                var widestCell = _requirements.Rows.Cast<DataGridViewRow>()
                    .Select(row => row.Cells[column.Index])
                    .Where(cell => cell.InheritedStyle.WrapMode != DataGridViewTriState.False)
                    .Select(cell => WidestWord(cell.FormattedValue, cell.InheritedStyle.Font ?? _requirements.Font))
                    .DefaultIfEmpty(0).Max();
                var widestHeading = WidestWord(column.HeaderText, headingStyle.Font ?? _requirements.Font);
                // A cell loses its padding and 1 px border; keep 1 px to spare. A heading also loses 2 px of text margin
                // on each side and up to 2 px of theme margin.
                column.MinimumWidth = Math.Max(60, Math.Max(widestCell + cellStyle.Padding.Horizontal + 2,
                    widestHeading + headingStyle.Padding.Horizontal + 8));
            }
            FitColumnsToWidth();
        }

        private static int WidestWord(object text, Font font) =>
            Convert.ToString(text).Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(word => TextRenderer.MeasureText(word, font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width)
                .DefaultIfEmpty(0).Max();

        private void AddRequirementRows(string key, PrerequisiteCategory? category)
        {
            IEnumerable<DeploymentRequirement> items;
            string help;
            if (key == GrantsView)
            {
                items = _report.Requirements.Where(InGrantsView)
                    .OrderBy(r => r.Status == PrerequisiteStatus.Blocker ? 0 : 1).ThenBy(r => r.Owners[0]).ThenBy(r => r.Category)
                    .ThenBy(r => r.Identity, StringComparer.Ordinal).ThenBy(r => r.Name, StringComparer.Ordinal);
                help = GrantsHelp;
            }
            else if (category.HasValue)
            {
                items = _report.Requirements.Where(r => r.Category == category.Value)
                    .OrderBy(r => r.Status).ThenBy(r => r.Stage).ThenBy(r => r.Name, StringComparer.Ordinal);
                help = DeploymentPrerequisiteReport.CategoryDescription(category.Value);
            }
            else
            {
                items = _report.Requirements.OrderBy(r => r.Status).ThenBy(r => r.Stage).ThenBy(r => r.Category)
                    .ThenBy(r => r.Name, StringComparer.Ordinal);
                help = AllHelp;
            }
            if (_owner.HasValue)
            {
                var owner = _owner.Value;
                items = items.Where(r => r.Owners.Contains(owner));
                help = (owner == PrerequisiteOwner.Installer ? InstallerHelp
                    : "Showing only the items for " + DeploymentPrerequisiteReport.OwnerTitle(owner) + ". Choose Everyone to see every item.") + " " + help;
            }
            _categoryHelp.Text = help;
            foreach (var requirement in items)
            {
                // Status, category and stage stay enum values so that sorting follows urgency; CellFormatting shows their titles.
                var row = _requirements.Rows.Add(requirement.Name, requirement.Identity, string.Join(", ", requirement.Workloads), null,
                    requirement.Status, requirement.Category, requirement.OwnerText, requirement.Stage);
                _requirements.Rows[row].Tag = requirement;
            }
        }

        private void AddWorkloadRows()
        {
            _categoryHelp.Text = WorkloadsHelp;
            foreach (var permission in _report.WorkloadPermissions)
            {
                var name = permission.Requirement.Category == PrerequisiteCategory.OptionalEnrichment && !permission.NoApplicationGrant
                    ? "Optional: " + permission.Permission : permission.Permission;
                var row = _requirements.Rows.Add(name, permission.ApiAndType, permission.Workload, permission.Why);
                _requirements.Rows[row].Tag = permission;
            }
        }

        private void AddOptionalRows()
        {
            _categoryHelp.Text = OptionalResourcesHelp + DeploymentPrerequisiteReport.RemovalNotice;
            foreach (var component in _report.OptionalComponents)
            {
                var row = _requirements.Rows.Add(component.Name, component.Status, component.FunctionalityLost, component.HowToRemove);
                _requirements.Rows[row].Tag = component;
            }
        }

        private void ConfigureColumns(string key)
        {
            var permissions = key == WorkloadsView;
            var optional = key == OptionalResourcesView;
            var requirements = !permissions && !optional;
            var columns = _requirements.Columns;
            columns["Requirement"].HeaderText = optional ? "Selected component" : permissions ? "Runtime permission" : "Requirement";
            columns["Identity"].HeaderText = optional ? "Can it be left out?" : permissions ? "API / type" : "Identity / type";
            columns["Workloads"].HeaderText = optional ? "Functionality lost" : permissions ? "Workload" : "Needed for";
            columns["Why"].HeaderText = optional ? "What to change" : "Why needed";
            columns["Why"].Visible = !requirements;
            columns["Status"].Visible = requirements;
            columns["Owner"].Visible = requirements;
            columns["When"].Visible = requirements;
            columns["Requirement"].FillWeight = requirements ? 30 : 28;
            columns["Workloads"].FillWeight = optional ? 30 : requirements ? 20 : 22;
            columns["Why"].FillWeight = optional ? 30 : 35;
            // The details pane carries the long text of a requirement, so keep those rows short enough to scan.
            var wrap = requirements ? DataGridViewTriState.False : DataGridViewTriState.NotSet;
            columns["Identity"].DefaultCellStyle.WrapMode = wrap;
            columns["Workloads"].DefaultCellStyle.WrapMode = wrap;
            FitColumnsToWidth();
        }

        /// <summary>
        /// On a narrow page, leaves out secondary columns, which the details pane repeats, so that the
        /// Requirement column keeps its room instead of the grid scrolling sideways.
        /// </summary>
        private void FitColumnsToWidth()
        {
            if (_requirements.Columns.Count == 0) return;
            _requirements.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
            var columns = _requirements.Columns;
            var view = SelectedView;
            var key = view?.Key ?? GrantsView;
            columns["Identity"].Visible = true;
            if (key == WorkloadsView || key == OptionalResourcesView)
            {
                columns["Category"].Visible = false;
                columns["Workloads"].Visible = true;
                _requirements.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
                return;
            }
            var room = _requirements.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 2;
            columns["Category"].Visible = view?.Category.HasValue != true;
            columns["Workloads"].Visible = true;
            columns["When"].Visible = true;
            foreach (var secondary in new[] { "Category", "Workloads", "Identity", "When" })
            {
                var needed = Math.Max(Font.Height * 9, columns["Requirement"].MinimumWidth)
                    + columns.Cast<DataGridViewColumn>().Where(column => column.Visible && column.Name != "Requirement")
                        .Sum(column => column.MinimumWidth);
                if (needed <= room) break;
                columns[secondary].Visible = false;
            }
            // Fill can overflow after a word minimum grows; reserve every minimum before sharing the spare space.
            var visible = columns.Cast<DataGridViewColumn>().Where(column => column.Visible).ToArray();
            var spare = Math.Max(0, room - visible.Sum(column => column.MinimumWidth));
            var weight = visible.Sum(column => column.FillWeight);
            foreach (var column in visible)
                column.Width = column.MinimumWidth + (int)(spare * column.FillWeight / weight);
        }

        private void Requirements_Resize(object sender, EventArgs e) => FitColumnsToWidth();

        private void ApplyRowFonts()
        {
            foreach (DataGridViewRow row in _requirements.Rows)
                row.DefaultCellStyle.Font = (row.Tag as DeploymentRequirement)?.Status == PrerequisiteStatus.Blocker ? _boldFont : null;
        }

        private void Requirements_CellFormatting(object sender, DataGridViewCellFormattingEventArgs e)
        {
            switch (e.Value)
            {
                case PrerequisiteStatus status:
                    e.Value = DeploymentPrerequisiteReport.StatusTitle(status);
                    e.FormattingApplied = true;
                    break;
                case PrerequisiteCategory category:
                    e.Value = DeploymentPrerequisiteReport.CategoryTitle(category);
                    e.FormattingApplied = true;
                    break;
                case PrerequisiteStage stage:
                    e.Value = DeploymentPrerequisiteReport.StageTitle(stage);
                    e.FormattingApplied = true;
                    break;
            }
        }

        private void ShowSelectedRequirement()
        {
            PrerequisiteDetail detail = null;
            string reference = null;
            switch (_requirements.CurrentRow?.Tag)
            {
                case WorkloadPermissionRow permission:
                    detail = permission.Detail;
                    reference = permission.Requirement.Reference;
                    break;
                case OptionalAzureComponent component:
                    detail = component.Detail;
                    reference = WikiReference;
                    break;
                case DeploymentRequirement requirement:
                    detail = requirement.Detail;
                    reference = requirement.Reference;
                    break;
            }
            RenderDetail(detail);
            _reference.Text = "Open re&ference" + (Uri.TryCreate(reference, UriKind.Absolute, out var uri) ? " - " + uri.Host : "");
            _reference.Tag = reference;
            _reference.Enabled = reference != null;
        }

        private void RenderDetail(PrerequisiteDetail detail)
        {
            _shownDetail = detail;
            _details.Clear();
            if (detail == null)
                AppendDetail("No requirements in this view for the current selections.", _details.Font);
            else
            {
                AppendDetail(detail.Title, _detailTitleFont);
                if (!string.IsNullOrEmpty(detail.Summary)) AppendDetail("\n" + detail.Summary, _details.Font);
                foreach (var section in detail.Sections)
                {
                    AppendDetail("\n\n" + section.Key, _boldFont);
                    AppendDetail("\n" + section.Value, _details.Font);
                }
            }
            _details.Select(0, 0);
            _details.ScrollToCaret();
        }

        private void AppendDetail(string text, Font font)
        {
            _details.SelectionStart = _details.TextLength;
            _details.SelectionLength = 0;
            _details.SelectionFont = font;
            _details.SelectedText = text.Replace("\r\n", "\n");
        }

        public void ExportMarkdown(string fileName)
        {
            RefreshCurrentConfiguration();
            File.WriteAllText(fileName, _report.ToMarkdown(), new UTF8Encoding(false));
        }

        private void Refresh_Click(object sender, EventArgs e) => RefreshCurrentConfiguration();

        private void Category_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (_refreshingCategories) return;
            _viewChosen = true;
            if (_owner.HasValue && !ViewShowsOwner(SelectedView, _owner.Value))
            {
                _owner = null;
                SelectOwner();
            }
            PopulateRequirements();
            UpdateLayoutHeight();
        }

        private void Owner_SelectedIndexChanged(object sender, EventArgs e)
        {
            if (_refreshingOwners) return;
            _owner = (_ownerFilter.SelectedItem as OwnerChoice)?.Owner;
            if (_owner.HasValue && !ViewShowsOwner(SelectedView, _owner.Value))
            {
                SelectView(AllView);
                _viewChosen = true;
            }
            PopulateRequirements();
            UpdateLayoutHeight();
        }

        private void Requirements_CurrentCellChanged(object sender, EventArgs e)
        {
            if (!_populating) ShowSelectedRequirement();
        }

        // Not FontChanged: the grid raises that before it copies the new font into its cell styles.
        private void Requirements_CellStyleChanged(object sender, EventArgs e) => FitColumnsToLongestWords();

        private void Export_Click(object sender, EventArgs e)
        {
            using (var dialog = new SaveFileDialog
            {
                Title = "Export deployment prerequisites", Filter = "Markdown document (*.md)|*.md",
                DefaultExt = "md", AddExtension = true, OverwritePrompt = true, FileName = "deployment-prerequisites.md"
            })
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    ExportMarkdown(dialog.FileName);
                    _status.Text = "Markdown exported. " + DeploymentPrerequisiteReport.PrivacyNotice;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
                {
                    MessageBox.Show(this, "The prerequisites document could not be saved. Choose a writable location and try again.",
                        "Export prerequisites", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
        }

        private void Reference_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            if (!(_reference.Tag is string url)) return;
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception)
            {
                MessageBox.Show(this, "The reference could not be opened. References are also included in the exported Markdown.",
                    "Prerequisites reference", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }
    }
}

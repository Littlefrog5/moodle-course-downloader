using MoodleCourseDownloader.Core;
using static MoodleCourseDownloader.MainForm;

namespace MoodleCourseDownloader;

internal sealed class BatchDownloadReviewForm : Form
{
    private const string All = "全部分类";
    private const string NeedsReview = "待确认";
    private static readonly (CourseMaterialCategory Category, string Label)[] FolderTargets =
    [
        (CourseMaterialCategory.Assignment, "Assignment 作业"),
        (CourseMaterialCategory.Lecture, "Lecture 讲义"),
        (CourseMaterialCategory.Tutorial, "Tutorial 习题"),
        (CourseMaterialCategory.Lab, "Lab 实验"),
        (CourseMaterialCategory.Others, "Others 其他")
    ];
    private readonly CourseBatchDownload _job;
    private readonly IReadOnlyList<MoodleCookie> _cookies;
    private readonly bool _archive;
    private readonly Dictionary<int, ReviewRow> _rows = new();
    private readonly HashSet<int> _organizeSelection = new();
    private readonly List<Button> _folderButtons = new();
    private readonly DataGridView _grid = new() { Name = "DownloadReviewGrid" };
    private readonly DataGridViewCheckBoxColumn _downloadColumn = new() { Name = "Download", HeaderText = "下载", Width = 60 };
    private readonly DataGridViewCheckBoxColumn _organizeColumn = new()
        { Name = "Organize", HeaderText = "选择", Width = 60, ReadOnly = true, Visible = false };
    private readonly ComboBox _filter = new() { Name = "DownloadCategoryFilter" };
    private readonly Button _checkVisible = new() { Name = "CheckVisibleDownloadFiles" };
    private readonly Button _uncheckVisible = new() { Name = "UncheckVisibleDownloadFiles" };
    private readonly Button _organize = new() { Name = "ToggleDownloadOrganizer" };
    private readonly Button _selectVisible = new() { Name = "SelectVisibleForCategory" };
    private readonly Button _clearSelection = new() { Name = "ClearCategorySelection" };
    private readonly Button _undo = new() { Name = "UndoDownloadCategory" };
    private readonly Button _confirm = new() { Name = "ConfirmDownloadReview" };
    private readonly Button _scanAgain = new() { Name = "RetryDownloadScan" };
    private readonly Button _failures = new() { Name = "ShowDownloadScanFailures" };
    private readonly Label _status = new() { Name = "DownloadReviewStatus" };
    private readonly Label _counts = BarLabel("");
    private readonly Label _organizeCount = BarLabel("", "OrganizeSelectionCount");
    private readonly Label _feedback = BarLabel("", "DownloadOrganizationFeedback");
    private readonly FlowLayoutPanel _folders = ActionBar();
    private readonly FlowLayoutPanel _moveFeedback = ActionBar();
    private BatchDownloadPreview? _preview;
    private CancellationTokenSource? _scan;
    private CategoryChange[] _lastMove = [];
    private bool _organizing;
    private bool _rendering;

    internal BatchDownloadReviewForm(CourseBatchDownload job, IReadOnlyList<MoodleCookie> cookies,
        string title, string directory, bool archive, Font font)
    {
        _job = job;
        _cookies = cookies;
        _archive = archive;
        Name = "BatchDownloadReview";
        Text = $"下载清单 · {title}";
        Font = font;
        AutoScaleMode = AutoScaleMode.Font;
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(1060, 660);
        MinimumSize = new Size(760, 480);
        ShowInTaskbar = false;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 8 };
        for (int row = 0; row < layout.RowCount; row++)
            layout.RowStyles.Add(row == 3 ? new(SizeType.Percent, 100) : new(SizeType.AutoSize));
        Controls.Add(layout);

        var target = new Label
        {
            Text = $"保存到 {directory}", AccessibleName = $"保存到 {directory}",
            AutoEllipsis = true, Dock = DockStyle.Fill, Height = Font.Height + 8,
            TextAlign = ContentAlignment.MiddleLeft
        };
        layout.Controls.Add(target, 0, 0);
        var selection = ActionBar();
        selection.Controls.Add(BarLabel("筛选"));
        ConfigureCombo(_filter, "筛选归类", 128);
        _filter.Items.AddRange([All, NeedsReview]);
        foreach (var category in Enum.GetValues<CourseMaterialCategory>())
            _filter.Items.Add(category);
        _filter.SelectedIndex = 0;
        _filter.SelectedIndexChanged += (_, _) => RenderRows();
        selection.Controls.Add(_filter);
        AddButton(selection, _organize, "整理分类", (_, _) => ToggleOrganizer());
        AddButton(selection, _checkVisible, "勾选列表", (_, _) => SetChecked(true));
        AddButton(selection, _uncheckVisible, "清空勾选", (_, _) => SetChecked(false));
        AddButton(selection, _selectVisible, "全选列表", (_, _) => SetOrganizeSelection(true));
        AddButton(selection, _clearSelection, "清空选择", (_, _) => SetOrganizeSelection(false));
        selection.Controls.Add(_counts);
        layout.Controls.Add(selection, 0, 1);

        _folders.Controls.Add(_organizeCount);
        _folders.Controls.Add(BarLabel("移到"));
        foreach (var (category, label) in FolderTargets)
        {
            var button = new Button { Name = $"MoveDownloadTo{category}", AccessibleName = $"移到 {label}" };
            _folderButtons.Add(button);
            AddButton(_folders, button, label, (_, _) => ApplyCategory(category));
        }
        layout.Controls.Add(_folders, 0, 2);

        ConfigureGrid();
        layout.Controls.Add(_grid, 0, 3);

        _moveFeedback.Controls.Add(_feedback);
        AddButton(_moveFeedback, _undo, "撤销上次", (_, _) => UndoCategory());
        layout.Controls.Add(_moveFeedback, 0, 4);

        _status.Dock = DockStyle.Fill;
        _status.AutoEllipsis = true;
        _status.Height = Font.Height + 8;
        _status.Margin = new Padding(0, 6, 0, 0);
        layout.Controls.Add(_status, 0, 5);
        var scanActions = ActionBar();
        AddButton(scanActions, _scanAgain, "重试扫描", async (_, _) => await ScanAsync());
        AddButton(scanActions, _failures, "查看扫描失败", (_, _) =>
            ShowBatchText(this, Font, "扫描失败", FormatBatchFailures(_preview!.Failures)));
        layout.Controls.Add(scanActions, 0, 6);

        var footer = ActionBar();
        footer.FlowDirection = FlowDirection.RightToLeft;
        footer.Anchor = AnchorStyles.Right;
        AddButton(footer, _confirm, "确认", (_, _) => ConfirmSelection());
        var cancel = new Button { Name = "CancelDownloadReview", DialogResult = DialogResult.Cancel };
        AddButton(footer, cancel, "取消", null);
        CancelButton = cancel;
        layout.Controls.Add(footer, 0, 7);

        Shown += async (_, _) => await ScanAsync();
        UpdateActions();
    }

    internal IReadOnlyList<BatchDownloadSelection> Selection { get; private set; } = [];

    private void ConfigureGrid()
    {
        _grid.Dock = DockStyle.Fill;
        _grid.AccessibleName = "下载清单";
        _grid.BackgroundColor = SystemColors.Window;
        _grid.BorderStyle = BorderStyle.FixedSingle;
        _grid.RowHeadersVisible = false;
        _grid.AllowUserToAddRows = _grid.AllowUserToDeleteRows = _grid.AllowUserToResizeRows = false;
        _grid.MultiSelect = false;
        _grid.SelectionMode = DataGridViewSelectionMode.CellSelect;
        _grid.RowTemplate.Height = Font.Height + 10;
        _grid.Columns.Add(_downloadColumn);
        _grid.Columns.Add(_organizeColumn);
        AddTextColumn("FileName", "文件名", 32, 145);
        AddTextColumn("Course", "课程", 20, 115);
        AddTextColumn("Source", "Moodle 来源", 21, 120);
        AddTextColumn("Category", "归类目录", 10, 94);
        AddTextColumn("Evidence", "归类依据", 17, 120);
        _grid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_grid.IsCurrentCellDirty && _grid.CurrentCell?.OwningColumn == _downloadColumn)
                _grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        _grid.CellValueChanged += (_, e) =>
        {
            if (_rendering || e.RowIndex < 0 || e.ColumnIndex != _downloadColumn.Index)
                return;
            var row = _grid.Rows[e.RowIndex];
            if (row.Tag is ReviewRow item)
                item.Checked = row.Cells[_downloadColumn.Index].Value is true;
            UpdateActions();
        };
        _grid.CellMouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left && e.RowIndex >= 0)
                ToggleOrganizeSelection(_grid.Rows[e.RowIndex]);
        };
        _grid.KeyDown += (_, e) =>
        {
            if (_organizing && e.KeyData == Keys.Space && _grid.CurrentRow is { } view)
            {
                e.SuppressKeyPress = true;
                ToggleOrganizeSelection(view);
            }
        };
    }

    private void AddTextColumn(string name, string heading, float fillWeight, int minimumWidth) =>
        _grid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = name, HeaderText = heading, ReadOnly = true, SortMode = DataGridViewColumnSortMode.NotSortable,
            AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, FillWeight = fillWeight, MinimumWidth = minimumWidth
        });

    private async Task ScanAsync()
    {
        if (_scan is not null)
            return;
        using var cancellation = new CancellationTokenSource();
        _scan = cancellation;
        _status.Text = "正在扫描课程目录和文件名…";
        UpdateActions();
        var progress = new Progress<BatchDownloadProgress>(info =>
        {
            if (IsDisposed || !ReferenceEquals(_scan, cancellation) || cancellation.IsCancellationRequested)
                return;
            string stage = info.Stage == BatchDownloadStage.ReadingCourses ? "读取目录" : "扫描文件及文件夹";
            _status.Text = $"{stage} {info.Completed}/{info.Total} · {DisplayItem(info.CurrentItem)}";
        });

        try
        {
            var result = await Task.Run(() => _job.PrepareAsync(_cookies, progress, cancellation.Token));
            if (IsDisposed || cancellation.IsCancellationRequested)
                return;
            _preview = result;
            foreach (BatchDownloadPreviewItem item in result.Files)
                _rows.TryAdd(item.Id, new ReviewRow(item));
            RenderRows(keepScroll: true);
            string status = result switch
            {
                { NeedsLogin: true } => "会话已过期。请关闭清单，刷新课程后重新打开。",
                { Failures.Count: > 0 } => $"{result.Failures.Count} 项扫描失败。可重试扫描，或继续处理清单中勾选的文件。",
                { Files.Count: 0 } => "没有扫描到可下载的文件。",
                _ => "扫描完成。"
            };
            if (result.SkippedActivities > 0 && !result.NeedsLogin)
                status += $" 另有 {result.SkippedActivities} 项活动可在 Moodle 查看。";
            _status.Text = status;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            _scan = null;
            if (!IsDisposed)
                UpdateActions();
        }
    }

    private void RenderRows(bool keepScroll = false)
    {
        int firstIndex = keepScroll ? _grid.FirstDisplayedScrollingRowIndex : -1;
        int? firstId = firstIndex >= 0 ? ((ReviewRow)_grid.Rows[firstIndex].Tag!).Item.Id : null;
        int restoredIndex = -1;
        var visibleSelections = new HashSet<int>();
        _rendering = true;
        _grid.SuspendLayout();
        try
        {
            _grid.Rows.Clear();
            foreach (BatchDownloadPreviewItem item in _preview?.Files ?? [])
            {
                ReviewRow row = _rows[item.Id];
                if (_filter.SelectedItem is CourseMaterialCategory category && row.Category != category ||
                    Equals(_filter.SelectedItem, NeedsReview) && row.ReviewReason is null)
                    continue;
                string source = $"{item.Section} / {item.SourceFolder ?? item.Activity}";
                string evidence = Explain(row);
                int index = _grid.Rows.Add(row.Checked, false, DisplayItem(item.FileName), DisplayItem(item.Course),
                    DisplayItem(source), row.Category.ToString(), evidence);
                DataGridViewRow view = _grid.Rows[index];
                view.Tag = row;
                view.Cells["FileName"].ToolTipText = DisplayItem(item.FileName);
                view.Cells["Course"].ToolTipText = DisplayItem(item.Course);
                view.Cells["Source"].ToolTipText = DisplayItem(source);
                view.Cells["Evidence"].ToolTipText = evidence;
                if (_organizing)
                {
                    bool selected = _organizeSelection.Contains(item.Id);
                    if (selected) visibleSelections.Add(item.Id);
                    ShowOrganizeSelection(view, selected);
                }
                if (item.Id == firstId)
                    restoredIndex = index;
            }
            _organizeSelection.IntersectWith(visibleSelections);
            _grid.ClearSelection();
            if (firstIndex >= 0 && _grid.Rows.Count > 0)
                _grid.FirstDisplayedScrollingRowIndex = restoredIndex >= 0 ? restoredIndex : Math.Min(firstIndex, _grid.Rows.Count - 1);
        }
        finally
        {
            _grid.ResumeLayout();
            _rendering = false;
        }
        UpdateActions();
    }

    private static string Explain(ReviewRow row)
    {
        if (row.Manual)
            return "手动归类";
        var item = row.Item;
        var assessment = item.Assessment;
        var evidence = assessment.Evidence;
        var parts = new List<string>();
        if (row.ReviewReason is { } reason) parts.Add($"待确认：{ClassificationReasonText(reason)}");
        if (evidence.HasFlag(CourseMaterialEvidence.Cst210LabFileName)) parts.Add("CST210 · 原文件名标明 Lab 编号");
        if (evidence.HasFlag(CourseMaterialEvidence.ActivityTitle)) parts.Add("Moodle 标题");
        if (evidence.HasFlag(CourseMaterialEvidence.FileName)) parts.Add("原文件名");
        if (evidence.HasFlag(CourseMaterialEvidence.FolderName)) parts.Add($"文件夹「{DisplayItem(assessment.FolderName!)}」");
        if (evidence.HasFlag(CourseMaterialEvidence.CourseConvention)) parts.Add("课程命名规律");
        if (evidence.HasFlag(CourseMaterialEvidence.SectionName)) parts.Add($"章节「{DisplayItem(item.Section)}」");
        return string.Join(" · ", parts);
    }

    private void SetChecked(bool value)
    {
        _rendering = true;
        try
        {
            foreach (DataGridViewRow view in _grid.Rows)
            {
                ((ReviewRow)view.Tag!).Checked = value;
                view.Cells[_downloadColumn.Index].Value = value;
            }
        }
        finally { _rendering = false; }
        UpdateActions();
    }

    private void ToggleOrganizer()
    {
        if (!_organize.Enabled)
            return;
        _organizing = !_organizing;
        _organizeSelection.Clear();
        if (_organizing)
        {
            _organizeColumn.Visible = true;
            _downloadColumn.Visible = false;
        }
        else
        {
            _downloadColumn.Visible = true;
            _organizeColumn.Visible = false;
        }
        _grid.AccessibleName = _organizing ? "整理分类清单，点击课件行或按空格选择" : "下载清单";
        foreach (DataGridViewRow view in _grid.Rows)
            ShowOrganizeSelection(view, false);
        UpdateActions();
        if (_organizing && _grid.CanFocus)
            _grid.Focus();
    }

    private void ToggleOrganizeSelection(DataGridViewRow view)
    {
        if (!_organizing || _scan is not null || view.Tag is not ReviewRow row)
            return;
        bool selected = _organizeSelection.Add(row.Item.Id);
        if (!selected)
            _organizeSelection.Remove(row.Item.Id);
        ShowOrganizeSelection(view, selected);
        UpdateActions();
    }

    private void SetOrganizeSelection(bool selected)
    {
        _organizeSelection.Clear();
        foreach (DataGridViewRow view in _grid.Rows)
        {
            if (selected)
                _organizeSelection.Add(((ReviewRow)view.Tag!).Item.Id);
            ShowOrganizeSelection(view, selected);
        }
        UpdateActions();
    }

    private void ShowOrganizeSelection(DataGridViewRow view, bool selected)
    {
        view.Cells[_organizeColumn.Index].Value = selected;
        if (!_organizing)
        {
            view.DefaultCellStyle = null;
            return;
        }

        bool highContrast = SystemInformation.HighContrast;
        Color background = selected ? (highContrast ? SystemColors.Highlight : Color.FromArgb(226, 239, 251)) : SystemColors.Window;
        Color foreground = selected && highContrast ? SystemColors.HighlightText : SystemColors.WindowText;
        view.DefaultCellStyle.BackColor = view.DefaultCellStyle.SelectionBackColor = background;
        view.DefaultCellStyle.ForeColor = view.DefaultCellStyle.SelectionForeColor = foreground;
    }

    private void ApplyCategory(CourseMaterialCategory category)
    {
        if (!_organizing || _scan is not null || _organizeSelection.Count == 0)
            return;
        var changes = new List<CategoryChange>();
        foreach (int id in _organizeSelection)
        {
            ReviewRow row = _rows[id];
            if (row.Category == category && row.Manual)
                continue;
            changes.Add(new(row, row.Category, row.Manual));
            row.Category = category;
            row.Manual = true;
        }
        if (changes.Count > 0)
            _lastMove = changes.ToArray();
        _feedback.Text = changes.Count > 0 ? $"已将 {changes.Count} 份归入 {category}" : $"所选课件已归入 {category}";
        _organizeSelection.Clear();
        RenderRows(keepScroll: true);
        if (_grid.CanFocus)
            _grid.Focus();
    }

    private void UndoCategory()
    {
        if (_scan is not null || _lastMove.Length == 0)
            return;
        foreach (var change in _lastMove)
        {
            change.Row.Category = change.Category;
            change.Row.Manual = change.Manual;
        }
        _feedback.Text = $"已撤销上次归类，恢复 {_lastMove.Length} 份课件";
        _lastMove = [];
        RenderRows(keepScroll: true);
        if (_grid.CanFocus)
            _grid.Focus();
    }

    private void UpdateActions()
    {
        int checkedCount = _rows.Values.Count(row => row.Checked);
        int selectedCount = _organizeSelection.Count;
        int visibleCount = _grid.Rows.Count;
        _counts.Text = _organizing ? "点课件行选择或取消" : $"显示 {visibleCount}/{_rows.Count} 份";
        _organizeCount.Text = $"已选 {selectedCount} 份";
        bool ready = _scan is null && _preview is not null;
        _grid.Enabled = _filter.Enabled = ready;
        _organize.Text = _organizing ? "完成整理" : "整理分类";
        _organize.Enabled = ready && (_organizing || _rows.Count > 0);
        _checkVisible.Visible = _uncheckVisible.Visible = !_organizing;
        _checkVisible.Enabled = _uncheckVisible.Enabled = ready && visibleCount > 0;
        _selectVisible.Visible = _clearSelection.Visible = _folders.Visible = _organizing;
        _selectVisible.Enabled = ready && visibleCount > selectedCount;
        _clearSelection.Enabled = ready && selectedCount > 0;
        foreach (Button folder in _folderButtons)
            folder.Enabled = ready && selectedCount > 0;
        _moveFeedback.Visible = _feedback.Text.Length > 0;
        _undo.Visible = _lastMove.Length > 0;
        _undo.Enabled = ready && _lastMove.Length > 0;
        _confirm.Enabled = ready && selectedCount == 0 && checkedCount > 0 && _preview?.NeedsLogin == false;
        string verb = _archive ? "归档" : "下载";
        _confirm.Text = _preview is { Failures.Count: > 0, NeedsLogin: false }
            ? $"{verb}已列出的 {checkedCount} 份" : $"{verb} {checkedCount} 份";
        _failures.Visible = ready && _preview is { Failures.Count: > 0 };
        _scanAgain.Visible = ready && _preview is { Failures.Count: > 0, NeedsLogin: false };
    }

    private void ConfirmSelection()
    {
        if (!_confirm.Enabled)
            return;
        Selection = _rows.Values.Where(row => row.Checked)
            .Select(row => new BatchDownloadSelection(row.Item.Id, row.Category, row.Manual)).ToArray();
        DialogResult = DialogResult.OK;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (!e.Cancel)
            _scan?.Cancel();
    }

    private static FlowLayoutPanel ActionBar() => new() { AutoSize = true, WrapContents = false, Margin = new Padding(0, 2, 0, 2) };

    private static Label BarLabel(string text, string name = "") => new()
    {
        Text = text, Name = name, AutoSize = true, Margin = new Padding(0, 9, 8, 0)
    };

    private static void ConfigureCombo(ComboBox input, string label, int width)
    {
        input.DropDownStyle = ComboBoxStyle.DropDownList;
        input.AccessibleName = label;
        input.Width = width;
        input.Margin = new Padding(0, 4, 8, 0);
    }

    private static void AddButton(Control parent, Button button, string text, EventHandler? onClick)
    {
        button.Text = text;
        button.AutoSize = true;
        button.MinimumSize = new Size(78, 30);
        button.Padding = new Padding(8, 0, 8, 0);
        button.Margin = new Padding(0, 3, 8, 2);
        if (onClick is not null)
            button.Click += onClick;
        parent.Controls.Add(button);
    }

    private sealed class ReviewRow(BatchDownloadPreviewItem item)
    {
        internal BatchDownloadPreviewItem Item { get; } = item;
        internal bool Checked { get; set; } = true;
        internal bool Manual { get; set; }
        internal CourseMaterialCategory Category { get; set; } = item.Assessment.Classification.Category;
        internal CourseMaterialReviewReason? ReviewReason => Manual ? null : Item.Assessment.Classification.ReviewReason;
    }

    private sealed record CategoryChange(ReviewRow Row, CourseMaterialCategory Category, bool Manual);
}

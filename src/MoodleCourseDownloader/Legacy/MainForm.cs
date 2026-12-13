using System.Net;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader;

public sealed partial class MainForm : Form
{
    private const string AllCourses = "全部";
    private const string OtherSemester = "others";

    private readonly MoodleClient _moodleClient = new();
    private readonly SessionStore _sessionStore = new();
    private readonly CoursePreferencesStore _preferencesStore = new();
    private readonly CourseContentPane _courseContent;
    private readonly Button _settingsButton = new();
    private CoursePreferences _preferences;

    private readonly Label _statusLabel = new();
    private readonly Label _detailsLabel = new();
    private readonly FlowLayoutPanel _semesterBar = new();
    private readonly ComboBox _yearFilter = new();
    private readonly ComboBox _semesterFilter = new();
    private readonly Label _filteredCountLabel = new();
    private readonly DataGridView _courseGrid = new();
    private readonly DataGridViewTextBoxColumn _semesterSourceColumn = new()
    {
        HeaderText = "归类依据",
        AutoSizeMode = DataGridViewAutoSizeColumnMode.DisplayedCells,
        SortMode = DataGridViewColumnSortMode.NotSortable,
        Visible = false
    };
    private readonly Label _comparisonLabel = new();
    private readonly Label _diagnosticsLabel = new();
    private readonly Button _loginButton = new();
    private readonly Button _retryButton = new();
    private readonly Button _comparisonButton = new();

    private IReadOnlyList<MoodleCookie> _activeCookies = Array.Empty<MoodleCookie>();
    private (long Id, string Name, string? Semester, bool InferredFromDates)[] _courseRows = [];
    private SessionLoadStatus _sessionLoadStatus = SessionLoadStatus.Missing;
    private CancellationTokenSource? _operationCancellation;
    private int _operationGeneration;
    private int _webViewInitializationAttempts;
    private bool _updatingCourseFilters;
    private bool _operationInProgress;
    private bool _startupStarted;
    private bool _startupFilterApplied;
    private bool _rebuildingCourseGrid;
    private long? _selectedCourseId;
    private bool _isClosing;

    public MainForm() : this(null) { }

    internal MainForm(Func<string, string?>? pickBatchDirectory)
    {
        Text = "Moodly";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(900, 630);
        Size = new Size(1120, 720);
        AutoScaleMode = AutoScaleMode.Font;
        Font = new Font("Microsoft YaHei UI", 10f);

        _preferences = _preferencesStore.Load();
        _pickBatchDirectory = pickBatchDirectory ?? PickBatchDirectory;
        _courseContent = new CourseContentPane(_moodleClient);
        _courseContent.BatchDownloadRequested += StartCourseBatchAsync;
        BuildLayout();
        Shown += OnFirstShown;
        FormClosing += OnFormClosing;
        Disposed += (_, _) => _batchCancellation?.Cancel();
    }

    private void BuildLayout()
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(24, 16, 24, 14),
            ColumnCount = 1,
            RowCount = 9,
            AutoScroll = true
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < 6; i++)
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var header = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0) };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var title = MakeLabel("XMUM Moodle", 20f, FontStyle.Bold);
        title.Margin = new Padding(0, 0, 0, 4);
        header.Controls.Add(title, 0, 0);
        ConfigureButton(_settingsButton, "设置");
        _settingsButton.MinimumSize = new Size(72, 34);
        _settingsButton.Anchor = AnchorStyles.Right;
        _settingsButton.Margin = new Padding(0);
        _settingsButton.Click += OnSettingsClicked;
        header.Controls.Add(_settingsButton, 1, 0);
        layout.Controls.Add(header, 0, 0);

        _statusLabel.Text = "等待首次检查";
        _statusLabel.Font = new Font(Font, FontStyle.Bold);
        _statusLabel.AutoSize = true;
        _statusLabel.Margin = new Padding(0, 4, 0, 6);
        layout.Controls.Add(_statusLabel, 0, 1);

        _detailsLabel.Text = "启动时会检查默认账户和已保存的会话。";
        _detailsLabel.AutoSize = true;
        _detailsLabel.Dock = DockStyle.Fill;
        _detailsLabel.Margin = new Padding(0, 0, 0, 8);
        layout.Controls.Add(_detailsLabel, 0, 2);

        var actions = new FlowLayoutPanel
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            Margin = new Padding(0, 8, 0, 8)
        };
        ConfigureButton(_loginButton, "登录 Moodle");
        ConfigureButton(_retryButton, "重试");
        _retryButton.Visible = false;
        ConfigureButton(_comparisonButton, "无会话对照");
        _comparisonButton.Visible = false;
        actions.Controls.Add(_loginButton);
        actions.Controls.Add(_retryButton);
        actions.Controls.Add(_comparisonButton);
        _loginButton.Click += OnLoginClicked;
        _retryButton.Click += OnRetryClicked;
        _comparisonButton.Click += OnComparisonClicked;
        layout.Controls.Add(actions, 0, 3);

        _comparisonLabel.Visible = false;
        _comparisonLabel.AutoSize = true;
        _comparisonLabel.Dock = DockStyle.Fill;
        _comparisonLabel.Margin = new Padding(0, 2, 0, 10);
        layout.Controls.Add(_comparisonLabel, 0, 4);

        ConfigureSemesterFilter();
        layout.Controls.Add(_semesterBar, 0, 5);

        ConfigureCourseGrid();
        var split = new SplitContainer
        {
            Dock = DockStyle.Fill,
            Size = new Size(1000, 350),
            MinimumSize = new Size(0, 220),
            FixedPanel = FixedPanel.Panel1,
            SplitterDistance = 388,
            SplitterWidth = 12,
            Panel1MinSize = 300,
            Panel2MinSize = 350,
            Margin = new Padding(0, 5, 0, 0)
        };
        split.Panel1.Controls.Add(_courseGrid);
        split.Panel2.Controls.Add(_courseContent);
        layout.Controls.Add(split, 0, 6);
        ConfigureBatchStatus();
        layout.Controls.Add(_batchStatus, 0, 7);

        UpdateDiagnostics();
        _diagnosticsLabel.AutoSize = true;
        _diagnosticsLabel.ForeColor = SystemColors.GrayText;
        _diagnosticsLabel.Margin = new Padding(0, 10, 0, 0);
        layout.Controls.Add(_diagnosticsLabel, 0, 8);

        Controls.Add(layout);
    }

    private void ConfigureSemesterFilter()
    {
        _semesterBar.AutoSize = true;
        _semesterBar.Dock = DockStyle.Fill;
        _semesterBar.Margin = new Padding(0, 4, 0, 4);
        _semesterBar.Padding = new Padding(0, 0, 0, 4);
        _semesterBar.Visible = false;

        AddCourseFilter("学年", _yearFilter, 98);
        AddCourseFilter("学期", _semesterFilter, 120);
        _semesterFilter.Items.Add(OtherSemester);
        _yearFilter.SelectedIndexChanged += (_, _) =>
        {
            if (!_updatingCourseFilters)
                UpdateCourseFilterOptions(rebuildYears: false);
        };
        _semesterFilter.SelectedIndexChanged += (_, _) =>
        {
            if (!_updatingCourseFilters)
                ApplySemesterFilter();
        };

        _filteredCountLabel.AutoSize = true;
        _filteredCountLabel.Anchor = AnchorStyles.Left;
        _filteredCountLabel.Margin = new Padding(0);
        _semesterBar.Controls.Add(_filteredCountLabel);
        ConfigureTermArchiveButton();
    }

    private void AddCourseFilter(string name, ComboBox filter, int width)
    {
        var label = new Label { Text = name, AutoSize = true, Anchor = AnchorStyles.Left };
        label.Margin = new Padding(0, 0, 8, 0);
        _semesterBar.Controls.Add(label);

        filter.AccessibleName = name;
        filter.DropDownStyle = ComboBoxStyle.DropDownList;
        filter.Width = width;
        filter.Margin = new Padding(0, 0, 12, 0);
        filter.Items.Add(AllCourses);
        filter.SelectedIndex = 0;
        _semesterBar.Controls.Add(filter);
    }

    private void ConfigureCourseGrid()
    {
        _courseGrid.AccessibleName = "已选课程列表";
        _courseGrid.Dock = DockStyle.Fill;
        _courseGrid.Margin = new Padding(0, 4, 0, 0);
        _courseGrid.Visible = false;
        _courseGrid.ReadOnly = true;
        _courseGrid.AllowUserToAddRows = false;
        _courseGrid.AllowUserToDeleteRows = false;
        _courseGrid.AllowUserToResizeRows = false;
        _courseGrid.MultiSelect = false;
        _courseGrid.RowHeadersVisible = false;
        _courseGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _courseGrid.SelectionChanged += (_, _) =>
        {
            if (!_rebuildingCourseGrid)
                ShowSelectedCourse();
        };
        _courseGrid.BackgroundColor = SystemColors.Window;
        _courseGrid.DefaultCellStyle.Padding = new Padding(6, 0, 6, 0);
        _courseGrid.RowTemplate.Height = Font.Height + 10;
        _courseGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = "课程名称",
            AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
            MinimumWidth = 150,
            SortMode = DataGridViewColumnSortMode.NotSortable
        });
        _courseGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            HeaderText = "课程 ID",
            ValueType = typeof(long),
            Width = 74,
            SortMode = DataGridViewColumnSortMode.NotSortable
        });
        _courseGrid.Columns.Add(_semesterSourceColumn);
    }

    private Label MakeLabel(string text, float size, FontStyle style = FontStyle.Regular) =>
        new()
        {
            AutoSize = true,
            MaximumSize = new Size(770, 0),
            Text = text,
            Font = new Font(Font.FontFamily, size, style),
            ForeColor = ForeColor
        };

    private static void ConfigureButton(Button button, string text)
    {
        button.AutoSize = true;
        button.MinimumSize = new Size(132, 38);
        button.Padding = new Padding(10, 4, 10, 4);
        button.Text = text;
        button.UseVisualStyleBackColor = true;
    }

    private async void OnFirstShown(object? sender, EventArgs e)
    {
        if (_startupStarted || _isClosing)
            return;

        _startupStarted = true;
        await CheckSavedSessionAsync(readDisk: true);
    }

    private async void OnRetryClicked(object? sender, EventArgs e) =>
        await CheckSavedSessionAsync(readDisk: _activeCookies.Count == 0);

    private async void OnComparisonClicked(object? sender, EventArgs e) =>
        await RunCourseQueryAsync(comparison: true);

    private async void OnLoginClicked(object? sender, EventArgs e)
    {
        if (_operationInProgress || _isClosing)
            return;

        using (var loginForm = new LoginForm())
        {
            DialogResult result = loginForm.ShowDialog(this);
            _webViewInitializationAttempts += loginForm.InitializationAttempts;
            UpdateDiagnostics();

            if (result != DialogResult.OK ||
                loginForm.AcceptedCookies is not { Count: > 0 } acceptedCookies ||
                loginForm.AcceptedProbeResult is not { } probeResult ||
                !IsPositiveResult(probeResult.Status))
                return;

            ClearCourses(cancelDownload: true);
            _usingManualSession = true;
            _activeCookies = acceptedCookies.ToArray();
        }

        string? saveNotice = TrySaveCookies(_activeCookies);
        if (saveNotice is null)
            _sessionLoadStatus = SessionLoadStatus.Loaded;

        await RunCourseQueryAsync(comparison: false, initialSaveNotice: saveNotice);
    }

    private void UpdateDiagnostics() =>
        _diagnosticsLabel.Text =
            $"进程 PID {Environment.ProcessId}　·　WebView2 初始化次数 {_webViewInitializationAttempts}";

    private async Task RunCourseQueryAsync(bool comparison, string? initialSaveNotice = null)
    {
        if (_operationInProgress || _isClosing)
            return;

        _operationInProgress = true;
        int generation = ++_operationGeneration;
        var cancellation = new CancellationTokenSource();
        _operationCancellation = cancellation;
        SetActionButtonsEnabled(false);

        if (comparison)
        {
            _comparisonLabel.Visible = true;
            _comparisonLabel.Text = "正在用无会话请求检查同一已选课接口…";
        }
        else
        {
            _statusLabel.Text = "正在通过 HTTP 读取课程列表…";
            _detailsLabel.Text = string.Empty;
            _comparisonLabel.Visible = false;
            ClearCourses();
        }

        try
        {
            if (comparison)
            {
                MoodleProbeResult anonymous = await _moodleClient.ProbeAnonymousAsync(cancellation.Token);
                if (CanUpdateUi(generation))
                    ShowComparisonResult(anonymous);
                return;
            }

            SavedMoodleAccount? account = _usingManualSession ? null : _defaultAccount;
            MoodleProbeResult result = _activeCookies.Count == 0
                ? new(ProbeStatus.AuthenticationRequired)
                : await _moodleClient.ListCoursesAsync(_activeCookies, cancellation.Token);
            if (!CanUpdateUi(generation))
                return;

            string? notice = initialSaveNotice;
            if (account is not null && result.Status == ProbeStatus.AuthenticationRequired)
            {
                _activeCookies = [];
                _statusLabel.Text = "正在登录默认 Moodle 账户…";
                (result, notice) = await SignInDefaultAsync(account, cancellation.Token);
                if (!CanUpdateUi(generation))
                    return;
            }

            if (IsPositiveResult(result.Status) && result.UpdatedCookies is { Count: > 0 })
                notice = TrySaveUpdatedCookies(result) ?? notice;

            if (account is not null && AccountContextChanged(_accountStore.Load()))
            {
                ResetAccountView();
                RenderMainResult(new(ProbeStatus.AuthenticationRequired), "本机默认账户已变更。请刷新课程。");
                _retryButton.Visible = true;
                return;
            }

            RenderMainResult(result, notice);
        }
        catch (OperationCanceledException)
        {
            if (CanUpdateUi(generation))
            {
                if (comparison)
                    _comparisonLabel.Text = "无会话对照已取消。";
                else
                    _detailsLabel.Text = "检查已取消；已保存的会话未更改。";
            }
        }
        catch (Exception)
        {
            if (CanUpdateUi(generation))
            {
                if (comparison)
                    _comparisonLabel.Text = "无会话请求失败。请检查网络后重试。";
                else
                {
                    _statusLabel.Text = "检查暂时失败";
                    _detailsLabel.Text = CombineNotices("请重试。", initialSaveNotice);
                    _retryButton.Text = "重试";
                    _retryButton.Visible = true;
                    _comparisonLabel.Visible = false;
                    _comparisonButton.Visible = false;
                }
            }
        }
        finally
        {
            if (generation == _operationGeneration)
            {
                _operationCancellation = null;
                _operationInProgress = false;
                if (!_isClosing && !IsDisposed)
                    SetActionButtonsEnabled(true);
            }
            cancellation.Dispose();
        }
    }

    private bool CanUpdateUi(int generation) =>
        !_isClosing && !IsDisposed && generation == _operationGeneration;

    private void SetActionButtonsEnabled(bool enabled)
    {
        _settingsButton.Enabled = enabled;
        _loginButton.Enabled = enabled;
        _retryButton.Enabled = enabled;
        _comparisonButton.Enabled = enabled && _comparisonButton.Visible;
        UpdateBatchControls();
    }

    private string? TrySaveUpdatedCookies(MoodleProbeResult result)
    {
        if (result.UpdatedCookies is not { Count: > 0 } updated)
            return null;

        MoodleCookie[] snapshot = updated.ToArray();
        if (snapshot.Length > 8 || snapshot.Any(cookie => !cookie.IsValid()))
            return "验证成功，但新会话未能保存；可重新登录后再试。";

        _activeCookies = snapshot;
        string? notice = TrySaveCookies(snapshot);
        if (notice is null)
            _sessionLoadStatus = SessionLoadStatus.Loaded;
        return notice;
    }

    private void RenderMainResult(MoodleProbeResult result, string? saveNotice)
    {
        _comparisonLabel.Visible = false;
        _comparisonLabel.Text = string.Empty;
        ClearCourses();
        _comparisonButton.Visible = IsPositiveResult(result.Status);
        _comparisonButton.Enabled = !_operationInProgress && _comparisonButton.Visible;
        _loginButton.Text = _sessionLoadStatus == SessionLoadStatus.Missing && _activeCookies.Count == 0
            ? "登录 Moodle"
            : "重新登录";
        _retryButton.Text = IsPositiveResult(result.Status) ? "刷新课程" : "重试";
        _retryButton.Visible = IsPositiveResult(result.Status) ||
            result.Status is ProbeStatus.NetworkError or ProbeStatus.UnexpectedResponse ||
            _sessionLoadStatus == SessionLoadStatus.Unavailable || _accountLoadStatus == SessionLoadStatus.Unavailable;

        switch (result.Status)
        {
            case ProbeStatus.Success:
                _batchNeedsRefresh = false;
                _statusLabel.Text = "登录验证成功";
                _detailsLabel.Text = CombineNotices(
                    $"已通过 HTTP 从学校读取课程，共 {result.Courses.Count} 门。",
                    saveNotice);
                ShowCourses(result.Courses);
                break;

            case ProbeStatus.NoCourses:
                _statusLabel.Text = "登录有效，暂无课程";
                _detailsLabel.Text = saveNotice ?? string.Empty;
                break;

            case ProbeStatus.AuthenticationRequired:
                _statusLabel.Text = "需要登录";
                _detailsLabel.Text = saveNotice ?? AuthenticationMessage();
                break;

            case ProbeStatus.PermissionDenied:
                _statusLabel.Text = "账号没有访问权限";
                _detailsLabel.Text = CombineNotices("请确认账号或课程权限。", saveNotice);
                break;

            case ProbeStatus.NetworkError:
                _statusLabel.Text = "网络暂不可用";
                _detailsLabel.Text = CombineNotices("请检查网络后重试。", saveNotice);
                break;

            default:
                _statusLabel.Text = "学校响应无法识别";
                _detailsLabel.Text = CombineNotices(DescribeProbeFailure(result), saveNotice);
                break;
        }
    }

    internal static string DescribeProbeFailure(MoodleProbeResult result) =>
        UiStrings.Render(WorkspaceForm.ProbeFailure(result));

    private string AuthenticationMessage()
    {
        if (_activeCookies.Count > 0)
            return "已保存的会话已过期或失效。请重新登录学校账号。";

        if (_accountLoadStatus is SessionLoadStatus.Invalid or SessionLoadStatus.Unavailable)
            return "无法读取本机保存的账户。可以点击“登录 Moodle”手动登录。";

        if (_accountLoadStatus == SessionLoadStatus.Loaded && _defaultAccount is null)
            return "当前没有默认账户。可以在“设置 → 账户”中选择，或手动登录。";

        return _sessionLoadStatus switch
        {
            SessionLoadStatus.Invalid =>
                "本机保存的会话文件无效。请重新登录以建立新会话。",
            SessionLoadStatus.Unavailable =>
                "本机保存的会话暂不可读取。请检查文件权限后重试。",
            _ =>
                "本机没有可用会话。请登录学校账号后验证。"
        };
    }

    private void ShowCourses(IReadOnlyList<CourseSample> courses)
    {
        _courseRows = courses.Select(course =>
        {
            string name = WebUtility.HtmlDecode(course.Name);
            string safeName = new(name.Where(character => !char.IsControl(character)).Take(180).ToArray());
            var (semester, inferredFromDates) = CourseSemester.Classify(course);
            return (course.Id, string.IsNullOrWhiteSpace(safeName) ? "未命名课程" : safeName, semester, inferredFromDates);
        }).ToArray();
        string? initialSemester = null;
        if (!_startupFilterApplied && _courseRows.Length > 0)
        {
            initialSemester = _preferences.ResolveStartupSemester(DateOnly.FromDateTime(DateTime.Today), AvailableSemesters());
            _startupFilterApplied = true;
        }
        UpdateCourseFilterOptions(rebuildYears: true, initialSemester);
    }

    private void ClearCourses(bool cancelDownload = false)
    {
        _courseRows = [];
        if (cancelDownload)
            ResetBatchForAccountChange();
        _courseContent.ClearCourses(cancelDownload);
        ApplySemesterFilter();
    }

    private string[] AvailableSemesters() => _courseRows.Select(row => row.Semester).OfType<string>()
        .Distinct(StringComparer.Ordinal).OrderDescending(StringComparer.Ordinal).ToArray();

    private void UpdateCourseFilterOptions(bool rebuildYears, string? initialSemester = null)
    {
        _updatingCourseFilters = true;
        try
        {
            string[] semesters = AvailableSemesters();
            if (rebuildYears)
            {
                SetFilterOptions(_yearFilter, semesters.Select(semester => semester[..4]).Distinct(StringComparer.Ordinal));
                if (initialSemester is not null)
                    _yearFilter.SelectedItem = GetYear(initialSemester);
            }

            string? year = GetFilterValue(_yearFilter);
            var options = year is null
                ? semesters.Append(OtherSemester)
                : semesters.Where(semester => GetYear(semester) == year);
            SetFilterOptions(_semesterFilter, options);
            if (initialSemester is not null)
                _semesterFilter.SelectedItem = initialSemester;
        }
        finally
        {
            _updatingCourseFilters = false;
        }
        ApplySemesterFilter();
    }

    private static void SetFilterOptions(ComboBox filter, IEnumerable<string> options)
    {
        object? previous = filter.SelectedItem;
        filter.BeginUpdate();
        try
        {
            filter.Items.Clear();
            filter.Items.Add(AllCourses);
            foreach (string option in options)
                filter.Items.Add(option);
            filter.SelectedIndex = previous is null ? 0 : Math.Max(0, filter.Items.IndexOf(previous));
        }
        finally
        {
            filter.EndUpdate();
        }
    }

    private static string? GetFilterValue(ComboBox filter) =>
        filter.SelectedIndex > 0 ? filter.SelectedItem as string : null;

    private static string? GetYear(string? semester) => semester?[..4];

    private void ApplySemesterFilter()
    {
        string? year = GetFilterValue(_yearFilter);
        string? selectedSemester = GetFilterValue(_semesterFilter);
        _rebuildingCourseGrid = true;
        try
        {
            _courseGrid.Rows.Clear();
            bool showSemesterSource = false;
            int previousIndex = -1;
            foreach (var (id, name, semester, inferredFromDates) in _courseRows)
            {
                if ((year is null || GetYear(semester) == year) &&
                    (selectedSemester is null || (semester ?? OtherSemester) == selectedSemester))
                {
                    int row = _courseGrid.Rows.Add(name, id, inferredFromDates ? "按日期推断" : string.Empty);
                    _courseGrid.Rows[row].Cells[0].ToolTipText = name;
                    if (id == _selectedCourseId)
                        previousIndex = row;
                    showSemesterSource |= inferredFromDates;
                }
            }
            _semesterSourceColumn.Visible = showSemesterSource;

            bool hasCourses = _courseRows.Length > 0;
            _semesterBar.Visible = hasCourses;
            _courseGrid.Visible = hasCourses;
            _filteredCountLabel.Text = hasCourses && (year is not null || selectedSemester is not null)
                ? $"显示 {_courseGrid.Rows.Count} / {_courseRows.Length} 门"
                : string.Empty;
            if (_courseGrid.Rows.Count > 0)
            {
                DataGridViewRow row = _courseGrid.Rows[Math.Max(0, previousIndex)];
                _courseGrid.ClearSelection();
                _courseGrid.CurrentCell = row.Cells[0];
                row.Selected = true;
            }
        }
        finally
        {
            _rebuildingCourseGrid = false;
        }
        ShowSelectedCourse();
        UpdateBatchControls();
    }

    private void ShowSelectedCourse()
    {
        if (_isClosing)
            return;
        if (_courseGrid.SelectedRows.Count > 0 && _courseGrid.SelectedRows[0] is { } row && row.Cells[1].Value is long id)
        {
            _selectedCourseId = id;
            _courseContent.SelectCourse(id, row.Cells[0].Value as string, _activeCookies);
        }
        else
        {
            _courseContent.SelectCourse(null, null, []);
        }
    }

    private void ShowComparisonResult(MoodleProbeResult result)
    {
        _comparisonLabel.Visible = true;
        _comparisonLabel.Text = result.Status switch
        {
            ProbeStatus.Success => "对照未通过。匿名请求返回了课程数据。",
            ProbeStatus.NoCourses =>
                "对照未确认登录限制。匿名请求返回了空课程列表。",
            ProbeStatus.AuthenticationRequired =>
                "对照通过。接口要求登录，未返回课程数据。",
            ProbeStatus.PermissionDenied =>
                "匿名请求被学校拒绝，未返回课程数据。",
            ProbeStatus.NetworkError =>
                "对照请求网络异常。请检查网络后重试。",
            _ =>
                "对照响应无法识别。请稍后重试。"
        };
    }

    private static bool IsPositiveResult(ProbeStatus status) =>
        status is ProbeStatus.Success or ProbeStatus.NoCourses;

    private static string CombineNotices(string message, string? notice) =>
        string.IsNullOrWhiteSpace(notice) ? message : $"{message} {notice}";

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && _batchCancellation is not null)
        {
            e.Cancel = true;
            _closeAfterBatch = true;
            CancelBatch();
            return;
        }
        _isClosing = true;
        _operationGeneration++;
        _operationCancellation?.Cancel();
        _batchCancellation?.Cancel();
    }
}

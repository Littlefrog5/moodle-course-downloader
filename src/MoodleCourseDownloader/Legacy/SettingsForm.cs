using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader;

internal sealed class SettingsForm : Form
{
    private readonly CoursePreferencesStore _store;
    private readonly AccountStore _accountStore;
    private readonly RadioButton _automaticOption = new();
    private readonly RadioButton _allCoursesOption = new();
    private readonly RadioButton _fixedSemesterOption = new();
    private readonly ComboBox _semesterPicker = new();
    private readonly Label _errorLabel = new();

    public SettingsForm(
        CoursePreferences current,
        IEnumerable<string> availableSemesters,
        CoursePreferencesStore store,
        AccountStore accountStore)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(availableSemesters);
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _accountStore = accountStore;
        Preferences = current;

        Text = "启动设置";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(480, 310);
        AutoScaleMode = AutoScaleMode.Font;
        Font = new Font("Microsoft YaHei UI", 10f);

        BuildLayout(availableSemesters);
        ConfigureInitialSelection(current);
    }

    internal CoursePreferences Preferences { get; private set; }

    private void BuildLayout(IEnumerable<string> availableSemesters)
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(24, 20, 24, 18),
            ColumnCount = 1,
            RowCount = 4
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var note = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(420, 0),
            Text = "选择启动时显示的课程学期。设置将在下次启动时应用。",
            Margin = new Padding(0, 0, 0, 18)
        };
        layout.Controls.Add(note, 0, 0);

        var options = new FlowLayoutPanel
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Margin = new Padding(0)
        };

        ConfigureOption(_automaticOption, "跟随本机日期");
        ConfigureOption(_allCoursesOption, "全部课程");
        ConfigureOption(_fixedSemesterOption, "指定学期");
        _automaticOption.Margin = new Padding(0, 0, 0, 12);
        _allCoursesOption.Margin = new Padding(0, 0, 0, 12);
        _fixedSemesterOption.Margin = new Padding(0, 0, 0, 4);
        options.Controls.Add(_automaticOption);
        options.Controls.Add(_allCoursesOption);
        options.Controls.Add(_fixedSemesterOption);

        _semesterPicker.AccessibleName = "指定学期";
        _semesterPicker.DropDownStyle = ComboBoxStyle.DropDownList;
        _semesterPicker.Width = 390;
        _semesterPicker.Margin = new Padding(26, 0, 0, 0);
        var semesters = new HashSet<string>(StringComparer.Ordinal);
        foreach (string semester in availableSemesters)
        {
            if (!string.IsNullOrWhiteSpace(semester))
                semesters.Add(semester);
        }

        if (Preferences.Mode == StartupCourseFilterMode.FixedSemester &&
            Preferences.Semester is { Length: > 0 } savedSemester)
            semesters.Add(savedSemester);

        _semesterPicker.Items.AddRange(semesters
            .OrderByDescending(static semester => semester, StringComparer.Ordinal)
            .Cast<object>()
            .ToArray());
        options.Controls.Add(_semesterPicker);
        layout.Controls.Add(options, 0, 1);

        _errorLabel.AutoSize = true;
        _errorLabel.MaximumSize = new Size(420, 0);
        _errorLabel.ForeColor = Color.Firebrick;
        _errorLabel.Margin = new Padding(0, 8, 0, 8);
        layout.Controls.Add(_errorLabel, 0, 2);

        var buttons = new FlowLayoutPanel
        {
            AutoSize = true,
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            Margin = new Padding(0)
        };
        var saveButton = new Button { AutoSize = true, Text = "保存", UseVisualStyleBackColor = true };
        var cancelButton = new Button { AutoSize = true, Text = "取消", UseVisualStyleBackColor = true };
        var accountsButton = new Button { AutoSize = true, Text = "账户…", UseVisualStyleBackColor = true, Name = "ManageAccounts" };
        saveButton.Click += OnSaveClicked;
        cancelButton.DialogResult = DialogResult.Cancel;
        accountsButton.Click += (_, _) =>
        {
            using var accounts = new AccountsForm(_accountStore);
            accounts.ShowDialog(this);
        };
        buttons.Controls.Add(saveButton);
        buttons.Controls.Add(cancelButton);
        buttons.Controls.Add(accountsButton);
        layout.Controls.Add(buttons, 0, 3);

        AcceptButton = saveButton;
        CancelButton = cancelButton;
        Controls.Add(layout);

        _fixedSemesterOption.CheckedChanged += (_, _) =>
            _semesterPicker.Enabled = _fixedSemesterOption.Checked;
    }

    private static void ConfigureOption(RadioButton option, string text)
    {
        option.AutoSize = true;
        option.Text = text;
        option.UseVisualStyleBackColor = true;
    }

    private void ConfigureInitialSelection(CoursePreferences current)
    {
        _automaticOption.Checked = current.Mode == StartupCourseFilterMode.Automatic ||
            current.Mode is not (StartupCourseFilterMode.All or StartupCourseFilterMode.FixedSemester);
        _allCoursesOption.Checked = current.Mode == StartupCourseFilterMode.All;
        _fixedSemesterOption.Checked = current.Mode == StartupCourseFilterMode.FixedSemester;

        if (_fixedSemesterOption.Checked && current.Semester is { Length: > 0 } semester)
            _semesterPicker.SelectedItem = semester;
        if (_semesterPicker.SelectedIndex < 0 && _semesterPicker.Items.Count > 0)
            _semesterPicker.SelectedIndex = 0;

        _semesterPicker.Enabled = _fixedSemesterOption.Checked;
    }

    private void OnSaveClicked(object? sender, EventArgs e)
    {
        CoursePreferences updated;
        if (_automaticOption.Checked)
        {
            updated = new CoursePreferences(StartupCourseFilterMode.Automatic);
        }
        else if (_allCoursesOption.Checked)
        {
            updated = new CoursePreferences(StartupCourseFilterMode.All);
        }
        else if (_fixedSemesterOption.Checked && _semesterPicker.SelectedItem is string semester)
        {
            updated = new CoursePreferences(StartupCourseFilterMode.FixedSemester, semester);
        }
        else
        {
            _errorLabel.Text = "请选择一个可用学期。";
            return;
        }

        try
        {
            updated = Preferences with { Mode = updated.Mode, Semester = updated.Semester };
            _store.Save(updated);
            Preferences = updated;
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (Exception error)
        {
            _errorLabel.Text = $"保存失败：{error.Message}";
        }
    }
}

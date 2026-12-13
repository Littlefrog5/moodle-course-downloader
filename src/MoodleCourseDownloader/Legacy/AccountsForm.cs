using System.Security.Cryptography;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader;

internal sealed class AccountsForm : Form
{
    private readonly AccountStore _store;
    private readonly ListView _accounts = new()
    {
        Name = "Accounts", AccessibleName = "已保存的 Moodle 账户", Dock = DockStyle.Fill,
        View = View.Details, FullRowSelect = true, MultiSelect = false,
        HideSelection = false, HeaderStyle = ColumnHeaderStyle.Nonclickable
    };
    private readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(520, 0) };
    private readonly Button _add;
    private readonly Button _edit;
    private readonly Button _delete;
    private readonly Button _setDefault;
    private readonly Button _clearDefault;
    private AccountLoadResult _loaded;

    private SavedMoodleAccount? Selection => _accounts.SelectedItems.Count == 1
        ? _accounts.SelectedItems[0].Tag as SavedMoodleAccount : null;

    internal AccountsForm(AccountStore store)
    {
        _store = store;
        _loaded = store.Load();
        Text = "Moodle 账户";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(620, 340);
        AutoScaleMode = AutoScaleMode.Font;
        Font = new Font("Microsoft YaHei UI", 10f);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18), ColumnCount = 1, RowCount = 4 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(new Label
        {
            AutoSize = true,
            MaximumSize = new Size(540, 0),
            Margin = new Padding(0, 0, 0, 8),
            Text = "默认账户用于启动时自动登录。密码由当前 Windows 用户加密保存在这台电脑上。"
        }, 0, 0);

        _accounts.Columns.Add("用户名", 400);
        _accounts.Columns.Add("启动账户", 125);
        _accounts.SelectedIndexChanged += (_, _) => UpdateButtons();
        layout.Controls.Add(_accounts, 0, 1);
        layout.Controls.Add(_status, 0, 2);

        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };
        _add = MakeButton("AddAccount", "新增…", (_, _) => EditAccount(null));
        _edit = MakeButton("EditAccount", "编辑…", (_, _) => { if (Selection is { } account) EditAccount(account); });
        _delete = MakeButton("DeleteAccount", "删除", (_, _) => DeleteSelection());
        _setDefault = MakeButton("SetDefaultAccount", "设为默认", (_, _) =>
        {
            if (Selection is { } account)
                ApplyChange(() => _store.SetDefault(account), account.Id);
        });
        _clearDefault = MakeButton("ClearDefaultAccount", "取消默认", (_, _) =>
            ApplyChange(() => _store.SetDefault(null), Selection?.Id));
        Button close = MakeButton("CloseAccounts", "关闭", (_, _) => Close());
        close.DialogResult = DialogResult.Cancel;
        actions.Controls.AddRange([_add, _edit, _delete, _setDefault, _clearDefault, close]);
        layout.Controls.Add(actions, 0, 3);
        Controls.Add(layout);
        CancelButton = close;
        Shown += (_, _) => UpdateButtons();
        DisplayAccounts(_loaded.DefaultAccount?.Id);
    }

    private void EditAccount(SavedMoodleAccount? account)
    {
        using var editor = new AccountEditorForm(_store, account);
        if (editor.ShowDialog(this) == DialogResult.OK)
            Reload(editor.SavedAccount?.Id);
    }

    private void DeleteSelection()
    {
        if (Selection is not { } account)
            return;

        DialogResult confirm = MessageBox.Show(this,
            $"删除“{account.Username}”？这会同时删除该账户在本机保存的密码和会话。",
            "删除已保存的账户", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
        if (confirm == DialogResult.Yes)
            ApplyChange(() => _store.Delete(account), selection: null);
    }

    private void ApplyChange(Action change, Guid? selection)
    {
        try
        {
            change();
            Reload(selection);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException)
        {
            Reload(selection);
            SetStatus("无法更新本机账户。请重试。", error: true);
        }
    }

    private void Reload(Guid? selection)
    {
        _loaded = _store.Load();
        DisplayAccounts(selection);
    }

    private void DisplayAccounts(Guid? selection)
    {
        _accounts.BeginUpdate();
        try
        {
            _accounts.Items.Clear();
            ListViewItem? selectedRow = null;
            foreach (SavedMoodleAccount profile in _loaded.Accounts)
            {
                var row = new ListViewItem(profile.Username) { Tag = profile };
                row.SubItems.Add(profile == _loaded.DefaultAccount ? "默认" : string.Empty);
                _accounts.Items.Add(row);
                if (profile.Id == selection)
                    selectedRow = row;
            }
            selectedRow ??= _accounts.Items.Count == 0 ? null : _accounts.Items[0];
            if (selectedRow is not null)
                selectedRow.Selected = true;
        }
        finally { _accounts.EndUpdate(); }

        if (_loaded.Status is SessionLoadStatus.Invalid or SessionLoadStatus.Unavailable)
            SetStatus("无法读取本机账户。仍可从主窗口手动登录。", error: true);
        else if (_accounts.Items.Count == 0)
            SetStatus("尚无保存的账户。第一个账户会设为默认。", error: false);
        else if (_loaded.DefaultAccount is null)
            SetStatus("自动登录已关闭。选择账户后可设为默认。", error: false);
        else
            SetStatus("更改立即保存，关闭设置后应用到主窗口。", error: false);
        UpdateButtons();
    }

    private void SetStatus(string text, bool error)
    {
        _status.Text = text;
        _status.ForeColor = error ? Color.Firebrick : SystemColors.GrayText;
    }

    private void UpdateButtons()
    {
        _add.Enabled = _loaded.Status is SessionLoadStatus.Missing or SessionLoadStatus.Loaded;
        _edit.Enabled = _delete.Enabled = Selection is not null;
        _setDefault.Enabled = Selection is { } account && account != _loaded.DefaultAccount;
        _clearDefault.Enabled = _loaded.DefaultAccount is not null;
    }

    private static Button MakeButton(string name, string text, EventHandler click)
    {
        var button = new Button { Name = name, Text = text, AutoSize = true, UseVisualStyleBackColor = true };
        button.Click += click;
        return button;
    }
}

internal sealed class AccountEditorForm : Form
{
    private readonly AccountStore _store;
    private readonly SavedMoodleAccount? _existing;
    private readonly TextBox _username = new() { Name = "Username", AccessibleName = "用户名", Dock = DockStyle.Fill, MaxLength = 254 };
    private readonly TextBox _password = new()
    {
        Name = "Password", AccessibleName = "密码", Dock = DockStyle.Fill, UseSystemPasswordChar = true, MaxLength = 1024,
        ImeMode = ImeMode.Disable
    };
    private readonly Label _error = new() { AutoSize = true, ForeColor = Color.Firebrick, MaximumSize = new Size(405, 0) };

    internal SavedMoodleAccount? SavedAccount { get; private set; }

    internal AccountEditorForm(AccountStore store, SavedMoodleAccount? existing)
    {
        _store = store;
        _existing = existing;
        _username.Text = existing?.Username ?? string.Empty;
        Text = existing is null ? "新增 Moodle 账户" : "编辑 Moodle 账户";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        ClientSize = new Size(465, 250);
        AutoScaleMode = AutoScaleMode.Font;
        Font = new Font("Microsoft YaHei UI", 10f);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18), ColumnCount = 1, RowCount = 7 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < 6; i++)
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.Controls.Add(new Label { AutoSize = true, Text = "用户名" }, 0, 0);
        layout.Controls.Add(_username, 0, 1);
        layout.Controls.Add(new Label { AutoSize = true, Text = existing is null ? "密码" : "新密码" }, 0, 2);
        layout.Controls.Add(_password, 0, 3);
        layout.Controls.Add(new Label
        {
            AutoSize = true,
            MaximumSize = new Size(405, 0),
            Text = existing is null ? "保存即允许下载器用此凭据登录 XMUM Moodle。" : "保留原密码时留空。修改用户名时，请输入对应账户的密码。"
        }, 0, 4);
        layout.Controls.Add(_error, 0, 5);

        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft };
        var save = new Button { Name = "SaveAccount", Text = "保存", AutoSize = true, UseVisualStyleBackColor = true };
        var cancel = new Button { Text = "取消", AutoSize = true, UseVisualStyleBackColor = true, DialogResult = DialogResult.Cancel };
        save.Click += OnSave;
        actions.Controls.AddRange([save, cancel]);
        layout.Controls.Add(actions, 0, 6);
        Controls.Add(layout);
        AcceptButton = save;
        CancelButton = cancel;
        FormClosing += (_, _) => _password.Clear();
    }

    private void OnSave(object? sender, EventArgs e)
    {
        try
        {
            SavedAccount = _existing is null
                ? _store.Add(_username.Text, _password.Text)
                : _store.Update(_existing, _username.Text, _password.TextLength == 0 ? null : _password.Text);
            _password.Clear();
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (System.Text.EncoderFallbackException)
        {
            _error.Text = "密码包含无法保存的字符。";
        }
        catch (ArgumentException ex) { _error.Text = ex.Message; }
        catch (InvalidOperationException ex) { _error.Text = ex.Message; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            _error.Text = "无法在本机保存账户。请重试。";
        }
    }
}

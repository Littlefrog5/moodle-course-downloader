using System.ComponentModel;
using System.Diagnostics;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader;

internal sealed partial class CourseContentPane : UserControl
{
    private readonly MoodleClient _client;
    private readonly Label _heading = new();
    private readonly Label _notice = new();
    private readonly CourseDirectoryTree _directory = new();
    private readonly Panel _content = new();
    private readonly Button _back = new();
    private readonly Button _download = new();
    private readonly Button _openMoodle = new();
    private readonly Button _retry = new();
    private readonly ToolTip _tooltip = new();
    private readonly Font _headingFont = new("Microsoft YaHei UI", 12, FontStyle.Bold);
    private readonly Dictionary<long, IReadOnlyList<MoodleCourseSection>> _directoryCache = new();

    private IReadOnlyList<MoodleCookie> _cookies = [];
    private long? _courseId;
    private string? _courseTitle;
    private MoodleCourseItem? _item;
    private TreeNode? _scrollPosition;
    private string? _fileName;
    private byte[]? _previewBytes;
    private bool _canDownload;
    private CourseFilePreview? _preview;
    private CancellationTokenSource? _request;
    private CancellationTokenSource? _saveRequest;

    internal CourseContentPane(MoodleClient client)
    {
        _client = client;
        AccessibleName = "课件详情";
        Dock = DockStyle.Fill;
        Margin = new Padding(0);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Margin = new Padding(0) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < 3; i++)
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        _heading.Dock = DockStyle.Fill;
        _heading.Height = 30;
        _heading.Font = _headingFont;
        _heading.AutoEllipsis = true;
        _heading.TextAlign = ContentAlignment.MiddleLeft;
        _heading.Margin = new Padding(0);
        layout.Controls.Add(_heading, 0, 0);

        var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0) };
        AddAction(actions, _back, "返回课件目录", (_, _) => BackToDirectory());
        AddAction(actions, _download, "下载文件", async (_, _) => await SaveFileAsync());
        ConfigureBatchSelection(actions);
        AddAction(actions, _openMoodle, "在 Moodle 打开", (_, _) => OpenInMoodle());
        AddAction(actions, _retry, "重试目录", async (_, _) => await LoadDirectoryAsync());
        layout.Controls.Add(actions, 0, 1);

        _notice.Dock = DockStyle.Fill;
        _notice.AutoSize = true;
        _notice.Margin = new Padding(0, 5, 0, 7);
        layout.Controls.Add(_notice, 0, 2);

        _directory.Dock = DockStyle.Fill;
        _directory.AccessibleName = "按章节分组的课件目录，空格勾选，Enter 打开";
        _directory.ShowNodeToolTips = true;
        _directory.HideSelection = false;
        _directory.NodeMouseClick += async (_, e) =>
        {
            if (e.Button == MouseButtons.Left && e.Node is { Tag: MoodleCourseItem item } node &&
                !_directory.HitTest(e.Location).Location.HasFlag(TreeViewHitTestLocations.StateImage))
                await OpenItemAsync(node, item);
        };
        _directory.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && _directory.SelectedNode is TreeNode { Tag: MoodleCourseItem item } node)
            {
                e.SuppressKeyPress = true;
                await OpenItemAsync(node, item);
            }
        };

        _content.Dock = DockStyle.Fill;
        _content.Margin = new Padding(0);
        _content.Controls.Add(_directory);
        layout.Controls.Add(_content, 0, 3);
        Controls.Add(layout);

        SetHeading("课件目录");
        SetNotice("登录后，选择一门课程查看课件。");
        _directory.Visible = false;
    }

    private static void AddAction(Control parent, Button button, string text, EventHandler click)
    {
        button.Text = text;
        button.AutoSize = true;
        button.MinimumSize = new Size(0, 30);
        button.Padding = new Padding(8, 1, 8, 1);
        button.Margin = new Padding(0, 3, 6, 3);
        button.Visible = false;
        button.Click += click;
        parent.Controls.Add(button);
    }

    internal void ClearCourses(bool cancelDownload = false)
    {
        if (cancelDownload)
            _saveRequest?.Cancel();
        _directoryCache.Clear();
        SelectCourse(null, null, []);
    }

    internal void SelectCourse(long? id, string? title, IReadOnlyList<MoodleCookie> cookies)
    {
        if (_courseId == id)
            return;

        CancelRequest();
        ClosePreview();
        _courseId = id;
        _courseTitle = title;
        _cookies = cookies;
        _item = null;
        _scrollPosition = null;
        _retry.Visible = false;
        _back.Visible = false;
        _download.Visible = false;
        _openMoodle.Visible = id.HasValue;
        _directory.Nodes.Clear();
        _directory.Visible = false;
        UpdateBatchSelection();
        SetHeading(title ?? "课件目录");
        if (id is null)
        {
            SetNotice("选择一门课程查看课件。");
            return;
        }
        if (cookies.Count == 0)
        {
            SetNotice("登录后可读取课件目录。");
            return;
        }

        if (_directoryCache.TryGetValue(id.Value, out IReadOnlyList<MoodleCourseSection>? cached))
            ShowDirectory(cached);
        else
            _ = LoadDirectoryAsync();
    }

    private async Task LoadDirectoryAsync()
    {
        if (_courseId is not long courseId)
            return;

        CancellationTokenSource request = BeginRequest();
        _retry.Visible = false;
        SetNotice("正在读取课件目录…");
        try
        {
            MoodleDirectoryResult result = await _client.GetCourseDirectoryAsync(courseId, _cookies, request.Token);
            if (!IsCurrent(request))
                return;
            if (result.Sections is { } sections && result.Status == ProbeStatus.Success)
            {
                _directoryCache[courseId] = sections;
                ShowDirectory(sections);
            }
            else
            {
                ShowDirectoryFailure(result.Status);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception)
        {
            if (IsCurrent(request))
                ShowDirectoryFailure(ProbeStatus.UnexpectedResponse);
        }
        finally
        {
            EndRequest(request);
        }
    }

    private void ShowDirectory(IReadOnlyList<MoodleCourseSection> sections)
    {
        _directory.BeginUpdate();
        try
        {
            _directory.Nodes.Clear();
            foreach (MoodleCourseSection section in sections)
            {
                var heading = new TreeNode(section.Name) { ToolTipText = section.Name };
                foreach (MoodleCourseItem item in section.Items)
                {
                    string name = item.Module == "folder" ? $"文件夹 · {item.Name}" : item.Name;
                    heading.Nodes.Add(new TreeNode(name) { Tag = item, ToolTipText = name });
                }
                _directory.Nodes.Add(heading);
                heading.Expand();
            }
        }
        finally
        {
            _directory.EndUpdate();
        }

        bool hasItems = sections.Any(section => section.Items.Count > 0);
        _directory.Visible = hasItems;
        _directory.HideActivityCheckboxes();
        UpdateBatchSelection();
        SetNotice(hasItems ? DirectoryInstructions() : "这门课程暂无可查看的课件。");
    }

    private void ShowDirectoryFailure(ProbeStatus status)
    {
        SetNotice(FailureMessage(status, "课件目录"));
        _retry.Visible = status is not (ProbeStatus.AuthenticationRequired or ProbeStatus.PermissionDenied);
    }

    private async Task OpenItemAsync(TreeNode node, MoodleCourseItem item)
    {
        _scrollPosition = _directory.TopNode;
        _directory.SelectedNode = node;
        _directory.Visible = false;
        _item = item;
        UpdateBatchSelection();
        _fileName = null;
        _previewBytes = null;
        _canDownload = false;
        _back.Visible = true;
        _download.Visible = item.IsFile;
        UpdateDownloadButton();
        SetHeading(item.Name);

        if (!item.IsFile)
        {
            SetNotice(item.Module == "folder" ? "在 Moodle 打开文件夹，查看其中的文件。" : "在 Moodle 打开此活动。");
            _openMoodle.Focus();
            return;
        }

        CancellationTokenSource request = BeginRequest();
        SetNotice("正在读取文件…");
        _back.Focus();
        try
        {
            MoodleCourseFileResult file = await _client.PreviewCourseFileAsync(item.Id, _cookies, request.Token);
            if (!IsCurrent(request))
                return;
            if (file.Status != ProbeStatus.Success)
            {
                SetNotice(FailureMessage(file.Status, "文件"));
                _canDownload = file.Status == ProbeStatus.NetworkError;
                return;
            }

            _fileName = file.FileName;
            _previewBytes = file.PreviewBytes;
            _canDownload = true;
            if (file.PreviewBytes is not { } bytes || file.PreviewExtension is not { } extension)
            {
                SetNotice(file.PreviewTooLarge ? "文件大于 32 MB，可下载后查看。" : "该格式可下载后查看。");
                return;
            }

            SetNotice("正在打开预览…");
            _preview = new CourseFilePreview { Dock = DockStyle.Fill };
            _content.Controls.Add(_preview);
            await _preview.ShowFileAsync(bytes, extension, request.Token);
            if (IsCurrent(request))
                SetNotice(string.Equals(_fileName, item.Name, StringComparison.Ordinal) ? null : _fileName);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception)
        {
            if (IsCurrent(request))
            {
                ClosePreview();
                SetNotice(_canDownload ? "预览无法打开，可下载后查看。" : "文件读取失败，请重试或在 Moodle 打开。");
            }
        }
        finally
        {
            if (IsCurrent(request))
                UpdateDownloadButton();
            EndRequest(request);
        }
    }

    private void BackToDirectory()
    {
        CancelRequest();
        ClosePreview();
        _item = null;
        _fileName = null;
        _back.Visible = false;
        _download.Visible = false;
        SetHeading(_courseTitle ?? "课件目录");
        SetNotice(DirectoryInstructions());
        _directory.Visible = true;
        UpdateBatchSelection();
        if (_scrollPosition is not null)
            _directory.TopNode = _scrollPosition;
        _directory.Focus();
    }

    private async Task SaveFileAsync()
    {
        if (_item is not { IsFile: true } item || !_canDownload || _saveRequest is not null)
            return;
        using var picker = new SaveFileDialog
        {
            Title = "下载课件",
            FileName = SafeFileName(_fileName ?? item.Name, item.Id),
            OverwritePrompt = true,
            AddExtension = false
        };
        if (picker.ShowDialog(this) != DialogResult.OK)
            return;

        string target = picker.FileName;
        bool overwrite = File.Exists(target);
        string partial = Path.Combine(Path.GetDirectoryName(target)!, $".moodle-{Guid.NewGuid():N}.part");
        using var save = new CancellationTokenSource();
        _saveRequest = save;
        UpdateDownloadButton();

        try
        {
            ProbeStatus status = ProbeStatus.Success;
            await using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                if (_previewBytes is { } bytes)
                    await stream.WriteAsync(bytes, save.Token);
                else
                    status = (await _client.DownloadCourseFileAsync(item.Id, _cookies, stream, save.Token)).Status;
            }

            save.Token.ThrowIfCancellationRequested();
            if (status == ProbeStatus.Success)
            {
                File.Move(partial, target, overwrite);
                if (!IsDisposed && ReferenceEquals(item, _item))
                    SetNotice($"已保存 {Path.GetFileName(target)}");
            }
            else if (!IsDisposed && ReferenceEquals(item, _item))
            {
                SetNotice(FailureMessage(status, "文件"));
            }
        }
        catch (OperationCanceledException) when (save.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!IsDisposed && ReferenceEquals(item, _item))
                SetNotice("无法保存文件，请检查保存位置后重试。");
        }
        finally
        {
            try { File.Delete(partial); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            _saveRequest = null;
            if (!IsDisposed)
                UpdateDownloadButton();
        }
    }

    private static string SafeFileName(string name, long moduleId)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string safe = new string(name.Select(ch => Array.IndexOf(invalid, ch) >= 0 ? '_' : ch).ToArray()).Trim(' ', '.');
        if (safe.Length > 180)
        {
            string extension = Path.GetExtension(safe);
            safe = extension.Length <= 12 ? safe[..(180 - extension.Length)] + extension : safe[..180];
        }
        return safe.Length > 0 ? safe : $"Moodle-{moduleId}";
    }

    private void OpenInMoodle()
    {
        Uri? uri = _item?.Url ?? (_courseId is long id ? MoodleClient.CoursePageUri(id) : null);
        if (uri is null)
            return;
        try
        {
            using Process? browser = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            SetNotice("无法打开系统浏览器。");
        }
    }

    private static string FailureMessage(ProbeStatus status, string subject) => status switch
    {
        ProbeStatus.AuthenticationRequired => "Moodle 会话已失效。请刷新课程或重新登录。",
        ProbeStatus.PermissionDenied => $"Moodle 未允许当前账号读取{subject}。",
        ProbeStatus.NetworkError => $"暂时无法读取{subject}，请检查网络后重试。",
        _ => $"暂时无法读取{subject}，可在 Moodle 打开。"
    };

    private void SetHeading(string text)
    {
        _heading.Text = text;
        _tooltip.SetToolTip(_heading, text);
    }

    private void SetNotice(string? text)
    {
        _notice.Text = text ?? string.Empty;
        _notice.Visible = !string.IsNullOrEmpty(text);
    }

    private void UpdateDownloadButton()
    {
        _download.Enabled = _canDownload && _saveRequest is null;
        _download.Text = _saveRequest is null ? "下载文件" : "正在下载…";
    }

    private CancellationTokenSource BeginRequest()
    {
        CancelRequest();
        return _request = new CancellationTokenSource();
    }

    private bool IsCurrent(CancellationTokenSource request) =>
        !IsDisposed && ReferenceEquals(_request, request) && !request.IsCancellationRequested;

    private void EndRequest(CancellationTokenSource request)
    {
        if (ReferenceEquals(_request, request))
            _request = null;
        request.Dispose();
    }

    private void CancelRequest()
    {
        CancellationTokenSource? previous = _request;
        _request = null;
        previous?.Cancel();
    }

    private void ClosePreview()
    {
        _preview?.Dispose();
        _preview = null;
        _previewBytes = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CancelRequest();
            _saveRequest?.Cancel();
            ClosePreview();
            _tooltip.Dispose();
            _headingFont.Dispose();
        }
        base.Dispose(disposing);
    }
}

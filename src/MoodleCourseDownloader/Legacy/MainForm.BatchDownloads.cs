using System.ComponentModel;
using System.Diagnostics;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader;

public sealed partial class MainForm
{
    private readonly Func<string, string?> _pickBatchDirectory;
    private readonly Button _archiveSemester = new() { Name = "ArchiveCurrentSemester" };
    private readonly TableLayoutPanel _batchStatus = new() { Name = "BatchDownloadStatus" };
    private readonly Label _batchMessage = new() { AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ProgressBar _batchProgress = new() { AccessibleName = "批量下载进度" };
    private readonly Button _batchCancel = new() { Name = "CancelBatchDownload" };
    private readonly Button _batchRetry = new() { Name = "RetryBatchDownload" };
    private readonly Button _batchDetails = new() { Name = "BatchDownloadDetails" };
    private readonly Button _batchOpen = new() { Name = "OpenBatchLocation" };
    private readonly Button _batchDismiss = new() { Name = "DismissBatchStatus" };
    private CourseBatchDownload? _batchJob;
    private BatchDownloadReviewForm? _batchReview;
    private CancellationTokenSource? _batchCancellation;
    private BatchDownloadSummary? _batchResult;
    private string _batchTitle = string.Empty;
    private bool _batchNeedsRefresh;
    private bool _closeAfterBatch;

    private void ConfigureTermArchiveButton()
    {
        ConfigureButton(_archiveSemester, "归档本学期");
        _archiveSemester.MinimumSize = new Size(0, 32);
        _archiveSemester.Padding = new Padding(8, 1, 8, 1);
        _archiveSemester.Margin = new Padding(14, 0, 0, 0);
        _archiveSemester.Anchor = AnchorStyles.Left;
        _archiveSemester.Visible = false;
        _archiveSemester.Click += async (_, _) => await StartSemesterBatchAsync();
        _semesterBar.Controls.Add(_archiveSemester);
    }

    private void ConfigureBatchStatus()
    {
        _batchStatus.AutoSize = true;
        _batchStatus.Dock = DockStyle.Fill;
        _batchStatus.Margin = new Padding(0, 8, 0, 0);
        _batchStatus.ColumnCount = 2;
        _batchStatus.RowCount = 2;
        _batchStatus.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _batchStatus.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _batchStatus.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _batchStatus.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _batchStatus.Visible = false;

        _batchMessage.Dock = DockStyle.Fill;
        _batchMessage.Height = 24;
        _batchMessage.Margin = new Padding(0);
        _batchStatus.Controls.Add(_batchMessage, 0, 0);
        _batchStatus.SetColumnSpan(_batchMessage, 2);

        _batchProgress.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _batchProgress.Height = 12;
        _batchProgress.Margin = new Padding(0, 0, 12, 0);
        _batchStatus.Controls.Add(_batchProgress, 0, 1);
        var actions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        AddBatchStatusAction(actions, _batchCancel, "取消", (_, _) => CancelBatch());
        AddBatchStatusAction(actions, _batchRetry, "重试未完成", async (_, _) => await RetryBatchAsync());
        AddBatchStatusAction(actions, _batchDetails, "查看详情", (_, _) => ShowBatchDetails());
        AddBatchStatusAction(actions, _batchOpen, "打开保存位置", (_, _) => OpenBatchLocation());
        AddBatchStatusAction(actions, _batchDismiss, "关闭", (_, _) => DismissBatchStatus());
        _batchStatus.Controls.Add(actions, 1, 1);
    }

    private static void AddBatchStatusAction(FlowLayoutPanel actions, Button button, string text, EventHandler click)
    {
        ConfigureButton(button, text);
        button.MinimumSize = new Size(0, 30);
        button.Padding = new Padding(8, 1, 8, 1);
        button.Margin = new Padding(6, 2, 0, 0);
        button.Click += click;
        actions.Controls.Add(button);
    }

    private bool CanStartBatch => !_isClosing && !_operationInProgress && !_batchNeedsRefresh &&
        _activeCookies.Count > 0 && _batchCancellation is null && _batchReview is null;

    private void UpdateBatchControls()
    {
        if (_isClosing || IsDisposed)
            return;

        string? semester = CoursePreferences.GetAutomaticSemester(DateOnly.FromDateTime(DateTime.Today));
        int count = semester is null ? 0 : _courseRows.Count(course => course.Semester == semester);
        _archiveSemester.Text = semester is null ? "归档本学期" : $"归档本学期 {semester}（{count} 门）";
        _archiveSemester.Visible = _courseRows.Length > 0;
        _archiveSemester.Enabled = CanStartBatch && count > 0;
        _courseContent.SetBatchAvailable(CanStartBatch);
        _batchRetry.Enabled = CanStartBatch && _courseRows.Length > 0 && _batchResult is { CanRetry: true };
    }

    private Task StartCourseBatchAsync(BatchDownloadCourse course) => StartBatchAsync([course],
        course.SelectedIds is null ? "下载整科" : "下载所选");

    private Task StartSemesterBatchAsync()
    {
        string? semester = CoursePreferences.GetAutomaticSemester(DateOnly.FromDateTime(DateTime.Today));
        if (semester is null)
            return Task.CompletedTask;

        BatchDownloadCourse[] courses = _courseRows.Where(course => course.Semester == semester)
            .Select(course => new BatchDownloadCourse(course.Id, course.Name, _courseContent.CachedDirectory(course.Id)))
            .ToArray();
        return StartBatchAsync(courses, $"归档 {semester}（{courses.Length} 门）", semester);
    }

    private async Task StartBatchAsync(IReadOnlyList<BatchDownloadCourse> courses, string title, string? semester = null)
    {
        if (!CanStartBatch || courses.Count == 0)
            return;

        string? directory = _pickBatchDirectory(title);
        if (string.IsNullOrWhiteSpace(directory) || !CanStartBatch)
            return;

        CourseBatchDownload job;
        try
        {
            job = new CourseBatchDownload(_moodleClient, courses, directory, semester);
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, "无法使用所选保存目录。请选择可写入的位置。", title,
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        IReadOnlyList<MoodleCookie> cookies = _activeCookies;
        using var review = new BatchDownloadReviewForm(job, cookies, title, directory, semester is not null, Font);
        _batchReview = review;
        SynchronizationContext? uiContext = SynchronizationContext.Current;
        DialogResult decision;
        try
        {
            UpdateBatchControls();
            decision = review.ShowDialog(this);
        }
        finally
        {
            // A modal message loop can temporarily install its own context when the form is hosted.
            if (uiContext is not null && !ReferenceEquals(SynchronizationContext.Current, uiContext))
                SynchronizationContext.SetSynchronizationContext(uiContext);
            _batchReview = null;
            UpdateBatchControls();
        }
        if (decision != DialogResult.OK || !CanStartBatch || !ReferenceEquals(cookies, _activeCookies))
            return;

        job.Confirm(review.Selection);
        _batchJob = job;
        _batchTitle = title;
        await RunBatchAsync(job);
    }

    private string? PickBatchDirectory(string title)
    {
        using var picker = new FolderBrowserDialog
        {
            Description = $"{title} · 选择保存位置",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true
        };
        return picker.ShowDialog(this) == DialogResult.OK ? picker.SelectedPath : null;
    }

    private Task RetryBatchAsync() => CanStartBatch && _courseRows.Length > 0 &&
        _batchResult is { CanRetry: true } && _batchJob is { } job ? RunBatchAsync(job) : Task.CompletedTask;

    private async Task RunBatchAsync(CourseBatchDownload job)
    {
        using var cancellation = new CancellationTokenSource();
        _batchCancellation = cancellation;
        _batchResult = null;
        MoodleCookie[] cookies = _activeCookies.ToArray();
        UpdateBatchControls();
        _batchStatus.Visible = true;
        _batchProgress.Value = 0;
        _batchProgress.Visible = _batchCancel.Visible = _batchCancel.Enabled = true;
        _batchRetry.Visible = _batchDetails.Visible = _batchOpen.Visible = _batchDismiss.Visible = false;
        _batchMessage.Text = $"{_batchTitle} · 正在准备…";

        var progress = new Progress<BatchDownloadProgress>(info =>
        {
            if (!ReferenceEquals(_batchJob, job) || !ReferenceEquals(_batchCancellation, cancellation) ||
                cancellation.IsCancellationRequested || _isClosing || IsDisposed)
                return;

            _batchProgress.Maximum = Math.Max(info.Total, 1);
            _batchProgress.Value = Math.Min(info.Completed, _batchProgress.Maximum);
            string stage = info.Stage switch
            {
                BatchDownloadStage.CreatingArchive => "生成 ZIP",
                _ => "下载文件"
            };
            _batchMessage.Text = $"{_batchTitle} · {stage} {info.Completed}/{info.Total} · {DisplayItem(info.CurrentItem)}";
        });

        try
        {
            var result = await Task.Run(() => job.RunAsync(cookies, progress, cancellation.Token));
            if (ReferenceEquals(_batchJob, job) && !_isClosing && !IsDisposed)
            {
                _batchResult = result;
                _batchNeedsRefresh = result.NeedsLogin;
                ShowBatchResult(result);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (ReferenceEquals(_batchJob, job) && !_isClosing && !IsDisposed)
            {
                _batchJob = null;
                _batchMessage.Text = "批量下载中断。请检查保存位置和网络后重试。";
                _batchDismiss.Visible = true;
            }
        }
        finally
        {
            _batchCancellation = null;
            if (!_isClosing && !IsDisposed)
            {
                _batchCancel.Visible = _batchProgress.Visible = false;
                UpdateBatchControls();
                if (_closeAfterBatch)
                    Close();
            }
        }
    }

    private void ShowBatchResult(BatchDownloadSummary result)
    {
        string headline = result switch
        {
            { NeedsLogin: true } => "会话已过期，请刷新课程后重试",
            { Cancelled: true } => "已取消",
            { CanRetry: true } => "部分项目未完成",
            { ArchivePath: { } path } => $"已生成 {Path.GetFileName(path)}",
            { SavedCount: 0 } => "没有可直接下载的文件",
            _ => "下载完成"
        };
        var parts = new List<string> { $"{_batchTitle} · {headline}", $"已保存 {result.SavedCount} 份" };
        if (result.RemainingFiles > 0)
            parts.Add($"待下载 {result.RemainingFiles} 份");
        if (result.ScanFailures.Count > 0)
            parts.Add($"{result.ScanFailures.Count} 项扫描失败，未包含");
        if (result.ClassificationReviews.Count > 0)
            parts.Add($"分类待确认 {result.ClassificationReviews.Count} 份");
        if (result.SkippedActivities > 0)
            parts.Add($"请在 Moodle 查看 {result.SkippedActivities} 项活动");
        _batchMessage.Text = string.Join(" · ", parts);
        _batchRetry.Visible = result.CanRetry;
        _batchDetails.Visible = result.Failures.Count > 0 || result.ScanFailures.Count > 0 || result.ClassificationReviews.Count > 0;
        _batchOpen.Visible = result.SavedCount > 0;
        _batchDismiss.Visible = true;
    }

    private void CancelBatch()
    {
        if (_batchCancellation is not { IsCancellationRequested: false } cancellation)
            return;
        _batchCancel.Enabled = false;
        if (_batchJob is not null)
            _batchMessage.Text = $"{_batchTitle} · 正在取消…";
        cancellation.Cancel();
    }

    private void ResetBatchForAccountChange()
    {
        _batchReview?.Close();
        CancelBatch();
        DismissBatchStatus();
        _batchNeedsRefresh = false;
    }

    private void DismissBatchStatus()
    {
        _batchJob = null;
        _batchResult = null;
        _batchTitle = string.Empty;
        _batchMessage.Text = string.Empty;
        _batchStatus.Visible = false;
    }

    private void OpenBatchLocation()
    {
        if (_batchResult is not { } result)
            return;
        string? directory = result.ArchivePath is { } archive ? Path.GetDirectoryName(archive) : result.OutputDirectory;
        try
        {
            if (directory is null || !Directory.Exists(directory))
                throw new DirectoryNotFoundException();
            using var opened = Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true });
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException)
        {
            MessageBox.Show(this, "保存位置已移动或无法打开。", "打开保存位置", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ShowBatchDetails()
    {
        if (_batchResult is not { } result)
            return;

        var groups = new List<string>();
        if (result.ScanFailures.Count > 0)
            groups.Add("未包含的扫描失败项" + Environment.NewLine + FormatBatchFailures(result.ScanFailures));
        if (result.Failures.Count > 0)
            groups.Add("下载失败" + Environment.NewLine + FormatBatchFailures(result.Failures));
        if (result.ClassificationReviews.Count > 0)
            groups.Add("分类待确认（已保存到 Others）" + Environment.NewLine + string.Join(Environment.NewLine,
                result.ClassificationReviews.Select(review =>
                    $"{DisplayItem(review.Item)} · {DisplayItem(review.FileName)} · {ClassificationReasonText(review.Reason)}")));
        if (groups.Count == 0)
            return;

        ShowBatchText(this, Font, "批量下载详情", string.Join(Environment.NewLine + Environment.NewLine, groups));
    }

    internal static string FormatBatchFailures(IEnumerable<BatchDownloadFailure> failures) => string.Join(Environment.NewLine,
        failures.Select(failure => $"{DisplayItem(failure.Item)} · {BatchErrorText(failure.Error)}"));

    internal static void ShowBatchText(IWin32Window owner, Font font, string title, string text)
    {
        using var dialog = new Form
        {
            Text = title, StartPosition = FormStartPosition.CenterParent,
            Size = new Size(660, 360), MinimumSize = new Size(420, 230), ShowInTaskbar = false,
            Font = font, Padding = new Padding(12)
        };
        var details = new TextBox
        {
            Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill,
            AccessibleName = title,
            Text = text
        };
        var close = new Button { Text = "关闭", DialogResult = DialogResult.OK, Dock = DockStyle.Bottom, Height = 32 };
        dialog.Controls.Add(details);
        dialog.Controls.Add(close);
        dialog.CancelButton = close;
        dialog.ShowDialog(owner);
    }

    internal static string ClassificationReasonText(CourseMaterialReviewReason reason) =>
        UiStrings.Render(WorkspaceForm.ClassificationReason(reason));

    internal static string DisplayItem(string item) => DisplayText.DisplayItem(item);

    private static string BatchErrorText(BatchDownloadError error) => error switch
    {
        BatchDownloadError.LoginRequired => "会话已过期",
        BatchDownloadError.PermissionDenied => "当前账户无权访问",
        BatchDownloadError.SaveFailed => "无法写入目标目录",
        BatchDownloadError.ArchiveFailed => "无法生成 ZIP",
        BatchDownloadError.ReadFailed => "暂时无法读取，请检查网络或文件完整性",
        _ => "Moodle 返回了无法读取的内容"
    };
}

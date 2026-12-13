using System.Text.Json;
using MoodleCourseDownloader.Core;
using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader;

internal sealed partial class WorkspaceForm
{
    private readonly Func<int, bool> _confirmZipRead;
    private readonly Func<string, string?> _pickZipArchive;

    private bool ConfirmZipRead(int count) => MessageBox.Show(this,
        T("zip.confirmRemote", count),
        T("zip.readTitle"), MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.OK;

    private string? PickZipArchive(string name)
    {
        using var picker = new OpenFileDialog
        {
            Title = T("zip.pickForFile", name), Filter = T("zip.fileFilter"), CheckFileExists = true,
            CheckPathExists = true, Multiselect = false, RestoreDirectory = true
        };
        return picker.ShowDialog(this) == DialogResult.OK ? picker.FileName : null;
    }

    private Task CancelZipExpansionAsync(long id)
    {
        if (_review is { } review && review.Id == id) review.ZipCancellation?.Cancel();
        return Task.CompletedTask;
    }

    private async Task ExpandZipAsync(JsonElement data)
    {
        long id = Number(data, "reviewId");
        long fileId = Number(data, "fileId");
        string? key = TextValue(data, "key");
        string? mode = TextValue(data, "mode");
        if (mode is not ("auto" or "local" or "remote") || _review is not { Preview: { } preview } review ||
            review.Id != id || review.Revision != Number(data, "revision") || review.ScanCancellation is not null ||
            review.ZipCancellation is not null || _downloadCancellation is not null || _refreshing || _catalogMerging || !_libraryWrite.IsCompleted ||
            _previewRequest is not null || _catalogPicker || review.NeedsRefresh || _catalogReviewChanges.Count > 0)
        {
            Send("toast", new { message = L("zip.expandBusy") });
            return;
        }
        BatchDownloadPreviewItem[] candidates = fileId == 0 && mode == "auto"
            ? preview.Files.Where(file => file.ZipState == CourseZipState.Available).ToArray()
            : preview.Files.Where(file => file.Id == fileId && file.SelectionKey == key &&
                file.ZipState is not null && !file.ZipOriginalOnly).ToArray();
        if (candidates.Length == 0) return;

        var identity = _identity.Token;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(identity);
        CancellationToken token = cancellation.Token;
        var cache = _courseReviewCache;
        var job = review.Job;
        var library = _library.Capture();
        review.ZipCancellation = cancellation;
        review.ZipNotice = L("zip.preparing");
        _catalogRead?.Cancel();
        CancelLibraryContentCheck();
        CancelLibraryInspection(review);
        bool IsCurrent() => Current(identity) && ReferenceEquals(review, _review) && ReferenceEquals(review.Job, job) &&
            ReferenceEquals(review.ZipCancellation, cancellation);
        PublishReview(review, catalogMerge: true);
        int expanded = 0, unavailable = 0;

        bool Accept(CourseZipExpansionResult result)
        {
            if (!IsCurrent()) return false;
            if (result.Status == CourseZipExpansionStatus.NeedsSource) return true;
            // Publish each finished archive atomically, so cancelling a batch never leaves a half-expanded ZIP.
            review.Preview = result.Preview;
            ++review.Revision;
            if (result.Status == CourseZipExpansionStatus.Expanded) ++expanded; else ++unavailable;
            review.ZipNotice = candidates.Length == 1 ? result.DisplayMessage :
                L("zip.expandResult", expanded, unavailable);
            if (result.NetworkStatus == ProbeStatus.AuthenticationRequired) RequireSession();
            PublishReview(review, catalogMerge: true);
            return result.NetworkStatus != ProbeStatus.AuthenticationRequired;
        }

        try
        {
            if (mode == "local")
            {
                string? local;
                _nativeDialogOpen = true;
                try { local = _pickZipArchive(candidates[0].FileName); }
                finally { _nativeDialogOpen = false; }
                if (local is null || !IsCurrent())
                {
                    review.ZipNotice = L("zip.cancelledSelection");
                    return;
                }
                var result = await Task.Run(() => job.ExpandZipFromLocalAsync(candidates[0].Id, local, cache, token), token);
                Accept(result);
                return;
            }

            var remote = new List<BatchDownloadPreviewItem>();
            if (mode == "auto")
            {
                foreach (var file in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    review.LibraryVersions.TryGetValue((file.SelectionKey, file.FileName, file.ActivityRevision), out var version);
                    var result = await Task.Run(() => job.ExpandZipFromLibraryAsync(file.Id, library, version, cache, token), token);
                    if (!Accept(result)) return;
                    if (result.Status == CourseZipExpansionStatus.NeedsSource) remote.Add(file);
                }
            }
            else remote.AddRange(candidates);

            if (remote.Count == 0 || !IsCurrent()) return;
            token.ThrowIfCancellationRequested();
            if (!_sessionReady)
            {
                review.ZipNotice = L("zip.localMissingCount", remote.Count);
                return;
            }
            bool approved;
            _nativeDialogOpen = true;
            try { approved = _confirmZipRead(remote.Count); }
            finally { _nativeDialogOpen = false; }
            if (!approved || !IsCurrent())
            {
                review.ZipNotice = L("zip.readCancelled", expanded);
                return;
            }
            var cookies = _cookies.ToArray();
            foreach (var file in remote)
            {
                token.ThrowIfCancellationRequested();
                if (!IsCurrent() || !_sessionReady) return;
                review.ZipNotice = L("zip.readingFile", file.FileName);
                PublishReview(review, catalogMerge: true);
                var result = await Task.Run(() => job.ExpandZipFromMoodleAsync(file.Id, cookies, cache, token), token);
                if (!Accept(result)) break;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            review.ZipNotice = L("zip.expansionCancelled", expanded);
        }
        catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        {
            review.ZipNotice = L("zip.expansionFailed");
        }
        finally
        {
            if (IsCurrent())
            {
                review.ZipCancellation = null;
                PublishReview(review, catalogMerge: true);
            }
        }
    }
}

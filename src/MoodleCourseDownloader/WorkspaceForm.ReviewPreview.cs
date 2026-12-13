using System.Text.Json;
using MoodleCourseDownloader.Core;
using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader;

internal sealed partial class WorkspaceForm
{
    private Task CancelReviewPreviewAsync(long id)
    {
        if (_previewRequest is { InOrganizer: true } request && request.Id == id)
            request.Cancellation.Cancel();
        return Task.CompletedTask;
    }

    private async Task PreviewReviewFileAsync(JsonElement data)
    {
        long requestId = Number(data, "requestId");
        long reviewId = Number(data, "reviewId");
        long fileId = Number(data, "fileId");
        string? key = TextValue(data, "key");
        if (requestId <= 0)
            return;

        var identity = _identity.Token;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(identity);
        var request = new PreviewRequest(true, requestId, cancellation);
        CancellationToken token = cancellation.Token;
        try
        {
            if (!_organizerVisible || _review is not { } review || review.Id != reviewId || review.Preview is not { } preview ||
                preview.Files.FirstOrDefault(file => file.Id == fileId && file.SelectionKey == key &&
                    !file.PendingMetadata) is not { ActivityId: > 0 } item)
            {
                Send("toast", new { message = L("preview.listChanged") });
                return;
            }
            if (_previewRequest is not null || _nativeDialogOpen || review.ZipCancellation is not null)
            {
                Send("toast", new { message = L("preview.busy") });
                return;
            }

            _previewRequest = request;
            long revision = review.Revision;
            long catalogVersion = _catalogChangeVersion;
            bool StillListed() => Current(token) && _organizerVisible && ReferenceEquals(_review, review) &&
                review.Revision == revision && _catalogChangeVersion == catalogVersion &&
                (ReferenceEquals(review.Preview, preview) || review.Preview?.Files.Any(file =>
                    file.SelectionKey == item.SelectionKey && file.FileName == item.FileName &&
                    file.ActivityRevision == item.ActivityRevision && file.ZipMember == item.ZipMember) == true);

            MoodleCourseFileResult? local;
            if (item.ZipMember is not null)
            {
                local = await Task.Run(() => review.Job.PreviewZipMemberAsync(item, token, allowOffice: true), token);
                if (local is null)
                {
                    if (StillListed()) Send("toast", new { message = L("preview.zipStale") });
                    return; // ZIP member IDs are not standalone Moodle resources.
                }
            }
            else
            {
                var library = _library.Capture();
                CourseLibraryMatchScope? scope = library.ResolveDirectory(item.CourseId, library.CategoryId(item.SelectionKey,
                    item.CourseId, item.Assessment.Classification.Category)) is not null
                    ? await GetLibraryMatchScopeAsync(review, preview, token) : null;
                local = await Task.Run(() => CourseLibraryPreview.ReadLocalInScopeAsync(library, item, scope, token, allowOffice: true), token);
            }
            if (!StillListed())
                return;

            MoodleCourseFileResult file;
            if (local is not null)
            {
                file = local;
            }
            else
            {
                if (!_sessionReady || _refreshing)
                {
                    Send("toast", new { message = L("preview.noLocalFile") });
                    return;
                }
                var cookies = _cookies.ToArray();
                file = item.FolderMember is { } member
                    ? await _client.PreviewFolderFileAsync(member, cookies, token, allowOffice: true)
                    : await _client.PreviewCourseFileAsync(item.ActivityId, cookies, token, allowOffice: true);
                if (!StillListed())
                    return;
                if (file.Status != ProbeStatus.Success)
                {
                    if (file.Status == ProbeStatus.AuthenticationRequired)
                        RequireSession();
                    Send("toast", new { message = L("preview.openFailed", ProbeMessage(file.Status)) });
                    return;
                }
            }

            await PresentPreviewAsync(item.FileName, file, () => StillListed() && (local is not null || _sessionReady && !_refreshing), token,
                item.ZipMember is not null ? L("evidence.zip") : local is not null ? L("preview.localSource") : L("preview.moodleSource"),
                () => Send("reviewPreviewFinished", new { requestId }));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_previewRequest, request))
                _previewRequest = null;
            if (Current(identity))
                Send("reviewPreviewFinished", new { requestId });
        }
    }
}

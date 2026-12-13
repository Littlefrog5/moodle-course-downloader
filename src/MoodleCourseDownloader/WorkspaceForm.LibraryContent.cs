using System.Text.Json;
using MoodleCourseDownloader.Core;
using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader;

internal sealed partial class WorkspaceForm
{
    private bool _organizerVisible;
    private CancellationTokenSource? _libraryContentCheck;
    private TimeSpan _nextLocalStampCheck;
    private readonly Dictionary<string, ContentAttempt> _contentChecks = new(StringComparer.Ordinal);

    private sealed record ContentIdentity(string Name, string Category, string Directory, string Path,
        CourseLibraryLocalStamp Stamp, MoodleFileVersion? RemoteVersion);
    private sealed record ContentAttempt(ContentIdentity Identity, CourseLibraryContentCheckResult Result);

    private Task SetWorkspaceViewAsync(JsonElement data)
    {
        string? view = TextValue(data, "view");
        _organizerVisible = view == "review";
        _courseViewVisible = view == "courses";
        _settingsViewVisible = view == "settings";
        _deepVisible = view == "deep";
        if (_previewRequest is { } preview && !(preview.InOrganizer ? _organizerVisible : _courseViewVisible))
            preview.Cancellation.Cancel();
        if (!_organizerVisible) CancelLibraryContentCheck();
        if (!_deepVisible) return Task.CompletedTask;
        PublishDeepState();
        return RefreshDeepIndexAsync(force: true);
    }

    private void CancelLibraryContentCheck() => _libraryContentCheck?.Cancel();

    private async Task SetLibraryContentPreferenceAsync(JsonElement data)
    {
        bool enabled = Boolean(data, "enabled");
        try
        {
            await SavePreferenceChangeAsync(current => current with { CheckLikelyExistingFiles = enabled });
            if (!enabled) CancelLibraryContentCheck();
            if (_review is { } review) ApplyContentChecks(review);
            PublishSettings(enabled ? L("content.idleEnabled") : L("content.idleDisabled"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            PublishSettings(L("content.idleSaveFailed"));
        }
    }

    private static ContentIdentity? ContentKey(BatchDownloadPreviewItem file, CourseLibraryFileState state) =>
        state is { Status: CourseLibraryFileStatus.NameVariant, NameVariantStamp: { } stamp, Directory: { } directory, Path: { } path }
            ? new(file.FileName, state.CategoryId, directory, path, stamp, state.RemoteVersion) : null;

    private IReadOnlyDictionary<string, CourseLibraryFileState> WithContentChecks(BatchDownloadPreview preview,
        IEnumerable<CourseLibraryFileState> states, bool discardStale = false)
    {
        var byKey = preview.Files.ToDictionary(file => file.SelectionKey, StringComparer.Ordinal);
        return states.ToDictionary(state => state.Key, state =>
        {
            ContentAttempt? attempt = _contentChecks.GetValueOrDefault(state.Key);
            byKey.TryGetValue(state.Key, out var file);
            bool matches = attempt is not null && file is not null && ContentKey(file, state) == attempt.Identity;
            if (!matches && discardStale) _contentChecks.Remove(state.Key);
            // ZIP member hashes are already available from expansion, independent of the idle network-check preference.
            return file?.ZipMember is not null ? state :
                state with { ContentCheck = _preferences.CheckLikelyExistingFiles && matches ? attempt!.Result : null };
        }, StringComparer.Ordinal);
    }

    private void ApplyContentChecks(ReviewSession review)
    {
        if (review.LibraryInspection is not null || review.Preview is not { } preview || review.LibraryStates is not { } states)
            return;
        review.LibraryStates = WithContentChecks(preview, states.Values);
        PublishLibraryStatus(review, review.LibraryGeneration, checking: false, review.LibraryStates.Values.ToArray());
    }

    private async Task CheckLibraryContentsAsync()
    {
        if (!_organizerVisible || !_preferences.CheckLikelyExistingFiles || _libraryContentCheck is not null ||
            _catalogRead is not null || _catalogMerging || _catalogReviewChanges.Count > 0 ||
            _review is not { NeedsRefresh: false, Error: null, LibraryInspection: null, Preview: { } preview,
                LibraryStates: { } states } review)
            return;

        var candidates = preview.Files.Where(file => file.ZipMember is null && states.TryGetValue(file.SelectionKey, out var state) && state.NameVariantStamp is not null)
            .Select(file => (File: file, State: states[file.SelectionKey])).ToArray();
        if (candidates.Length == 0) return;
        var pending = _sessionReady ? candidates.FirstOrDefault(entry =>
            !_contentChecks.TryGetValue(entry.File.SelectionKey, out var attempt) || ContentKey(entry.File, entry.State) != attempt.Identity) : default;
        bool poll = _catalogClock.Elapsed >= _nextLocalStampCheck;
        if (!poll && pending.File is null) return;

        var identity = _identity.Token;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(identity);
        _libraryContentCheck = cancellation;
        CancellationToken token = cancellation.Token;
        long generation = review.LibraryGeneration;
        bool StillListed() => Current(identity) && _organizerVisible && ReferenceEquals(review, _review) &&
            ReferenceEquals(preview, review.Preview) && review.LibraryInspection is null && review.LibraryGeneration == generation;
        bool attempted = false;
        bool localChanged = false;
        try
        {
            if (poll)
            {
                _nextLocalStampCheck = _catalogClock.Elapsed + TimeSpan.FromSeconds(2);
                localChanged = await Task.Run(() => candidates.Any(entry =>
                {
                    token.ThrowIfCancellationRequested();
                    return !CourseLibraryContentCheck.LocalStampIsCurrent(entry.State);
                }), token);
            }
            if (localChanged || !StillListed() || token.IsCancellationRequested || CatalogBusy ||
                pending.File is not { } file || ContentKey(file, pending.State) is not { } key)
                return;

            // Count an interrupted read as an attempt as well. Only a new identity or explicit Refresh can retry it.
            _contentChecks[file.SelectionKey] = new(key, new(CourseLibraryContentStatus.Cancelled));
            attempted = true;
            var cookies = _cookies.ToArray();
            var result = await Task.Run(() => CourseLibraryContentCheck.CompareAsync(_client, file, pending.State, cookies, token), token);
            if (StillListed() && !token.IsCancellationRequested)
                _contentChecks[file.SelectionKey] = new(key, result);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            _libraryContentCheck = null;
            if (StillListed())
            {
                if (localChanged && !token.IsCancellationRequested)
                    _ = RefreshLibraryAsync(review, checkRemote: false);
                else if (attempted) ApplyContentChecks(review);
            }
        }
    }
}

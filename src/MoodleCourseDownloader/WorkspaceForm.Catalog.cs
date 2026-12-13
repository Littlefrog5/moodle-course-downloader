using System.Diagnostics;
using System.Text.Json;
using MoodleCourseDownloader.Core;
using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader;

internal sealed record WorkspaceCatalogTiming(TimeSpan Interval, TimeSpan Quiet, TimeSpan Spacing, TimeSpan Retry,
    int TickMilliseconds = 250, bool Background = true)
{
    internal static WorkspaceCatalogTiming Default { get; } = new(TimeSpan.FromMinutes(10),
        TimeSpan.FromMilliseconds(900), TimeSpan.FromMilliseconds(850), TimeSpan.FromSeconds(30));
}

internal sealed partial class WorkspaceForm
{
    private readonly CourseCatalogStore _catalogStore;
    private readonly WorkspaceCatalogTiming _catalogTiming;
    private readonly System.Windows.Forms.Timer _catalogTimer;
    private readonly Stopwatch _catalogClock = Stopwatch.StartNew();
    private readonly Dictionary<long, TimeSpan> _catalogDue = [];
    private readonly HashSet<long> _catalogReviewChanges = [];
    private IReadOnlyList<CourseSample> _catalogCourses = [];
    private long _selectedCourse;
    private int _foregroundDirectories;
    private int _catalogFailures;
    private bool _catalogRestoreAttempted;
    private bool _catalogDrag;
    private bool _catalogPicker;
    private bool _catalogDirty;
    private bool _closingAfterCatalogSave;
    private bool _catalogMerging;
    private long _catalogChangeVersion;
    private TimeSpan _catalogEarliest;
    private TimeSpan _lastCatalogInteraction;
    private CancellationTokenSource? _catalogRead;
    private Task? _catalogSave;

    private SavedMoodleAccount? CatalogAccount => _manualSession ? null : _accounts.DefaultAccount;
    private bool CatalogBusy => _refreshing || _foregroundDirectories > 0 || _previewRequest is not null || _nativeDialogOpen ||
        _downloadCancellation is not null || _review?.ScanCancellation is not null || _review?.ZipCancellation is not null ||
        _catalogDrag || _catalogPicker || _comparisonRunning || !_libraryWrite.IsCompleted;

    private async Task RestoreCatalogAsync(CancellationToken token)
    {
        if (_catalogRestoreAttempted || CatalogAccount is not { } account)
            return;
        _catalogRestoreAttempted = true;
        // Opening the shared store can re-hash a pending transfer and its backup.
        // Do that on the same worker as loading the cache, never in the window message loop.
        var scope = new DeepOrganizeScope(account.Id, account.Revision, true);
        var (snapshot, shared, marks) = await Task.Run(() =>
        {
            var catalog = _catalogStore.Load(account);
            var stored = _libraryStore.Load(account);
            var opened = _libraryStore.OpenShared(account, stored, _accountStore, token);
            // Migrate old built-in overrides only when no independent library exists.
            if (stored is null && catalog is { Overrides.Count: > 0 } && !token.IsCancellationRequested)
                opened.SetOverrides(catalog.Overrides.ToDictionary(pair => pair.Key, pair => (string?)pair.Value.ToString(), StringComparer.Ordinal));
            return (catalog, opened, _deepRegistry.TryReadMarks(scope, out var notes) ? notes : null);
        }, token);
        if (!Current(token) || ReadAccounts() || account != CatalogAccount)
            return;

        _library = shared;
        if (marks is not null && _deepMarksScope != scope)
        {
            _deepManualNotes = marks.ToDictionary(mark => mark.Key, StringComparer.Ordinal);
            _deepMarksScope = scope;
        }
        PublishLibraryOverrides();
        if (snapshot is null)
            return;

        var cache = _courseReviewCache = new(_client, _cookies);
        cache.Restore(snapshot);
        foreach (var catalog in snapshot.Catalogs)
            PublishDirectory(catalog.CourseId, catalog.Sections);
        SetCourses(snapshot.Courses, restored: true);
    }

    private void ResetCatalog()
    {
        CancelLibraryContentCheck();
        _contentChecks.Clear();
        _nextLocalStampCheck = TimeSpan.Zero;
        _catalogRead?.Cancel();
        _catalogRead = null;
        _catalogDue.Clear();
        _catalogReviewChanges.Clear();
        ++_catalogChangeVersion;
        CancelLibraryInspection(_review);
        _library = new();
        _catalogCourses = [];
        _selectedCourse = 0;
        _catalogRestoreAttempted = _catalogDrag = _catalogPicker = _catalogDirty = false;
        _catalogFailures = 0;
        _catalogEarliest = _lastCatalogInteraction = _catalogClock.Elapsed;
    }

    private void CatalogInteraction() => _lastCatalogInteraction = _catalogClock.Elapsed;

    private Task SetCatalogDragAsync(bool held)
    {
        _catalogDrag = held;
        CatalogInteraction();
        return Task.CompletedTask;
    }

    private void FlagCatalogReviewChange(long id)
    {
        CancelLibraryContentCheck();
        _catalogReviewChanges.Add(id);
        ++_catalogChangeVersion;
    }

    private async void WarmCatalogFromForeground(long id, CourseReviewCache cache, CancellationToken identity)
    {
        if (!_courses.TryGetValue(id, out var course))
            return;
        QueueCatalogSave();
        try
        {
            await Task.Run(() => cache.WarmAssessments(id, course.Name, identity), identity);
            if (Current(identity) && ReferenceEquals(cache, _courseReviewCache))
                QueueCatalogSave();
        }
        catch (OperationCanceledException) when (identity.IsCancellationRequested) { }
    }

    private void CatalogDirectoryChecked(long id) => _catalogDue[id] = _catalogClock.Elapsed + _catalogTiming.Interval;

    private async Task CheckCatalogAsync()
    {
        if (_closing || _closingAfterCatalogSave || CatalogBusy || _libraryContentCheck is not null || !Visible || WindowState == FormWindowState.Minimized ||
            _catalogClock.Elapsed - _lastCatalogInteraction < _catalogTiming.Quiet)
            return;
        if (_catalogReviewChanges.Count > 0 && !_catalogMerging && _review is { NeedsRefresh: false, Error: null })
            _ = ApplyCatalogToReviewAsync();
        else if (_catalogTiming.Background && _sessionReady && _review is { NeedsRefresh: false, Error: null } review &&
            review.LibraryInspection is null && review.LibraryDue <= _catalogClock.Elapsed && HasLibraryPaths(review, _library.Capture()))
            _ = RefreshLibraryAsync(review, checkRemote: true);
        if (!_catalogTiming.Background || !_sessionReady || _catalogRead is not null || _courseReviewCache is not { } cache ||
            _catalogClock.Elapsed < _catalogEarliest)
        {
            await CheckLibraryContentsAsync();
            return;
        }

        var current = _courses.GetValueOrDefault(_selectedCourse);
        string? semester = current?.Semester ?? CoursePreferences.GetAutomaticSemester(_today());
        var now = _catalogClock.Elapsed;
        var next = _courses.Values.Where(course => (course.Id == _selectedCourse || semester is not null && course.Semester == semester) &&
                _catalogDue.GetValueOrDefault(course.Id) <= now)
            .OrderByDescending(course => course.Id == _selectedCourse).ThenBy(course => course.Id).FirstOrDefault();
        if (next is null)
        {
            await CheckLibraryContentsAsync();
            return;
        }

        CancellationToken identity = _identity.Token;
        using var read = CancellationTokenSource.CreateLinkedTokenSource(identity);
        _catalogRead = read;
        try
        {
            var before = cache.FindDirectory(next.Id);
            var result = await cache.GetDirectoryAsync(next.Id, read.Token, revalidate: before is not null);
            if (!Current(identity) || read.IsCancellationRequested || !ReferenceEquals(_courseReviewCache, cache))
                return;
            if (result.Status is ProbeStatus.Success or ProbeStatus.PermissionDenied)
            {
                _catalogFailures = 0;
                _catalogEarliest = _catalogClock.Elapsed + _catalogTiming.Spacing;
                CatalogDirectoryChecked(next.Id);
                var after = cache.FindDirectory(next.Id);
                if (!ReferenceEquals(before, after))
                    AcceptCatalogDirectory(next, before, after);
                if (after is not null)
                    await Task.Run(() => cache.WarmAssessments(next.Id, next.Name, read.Token), read.Token);
                if (Current(identity) && !read.IsCancellationRequested && !ReferenceEquals(before, after))
                    QueueCatalogSave();
            }
            else
            {
                // Do not start a login or erase the last known list on a background failure.
                _catalogFailures = Math.Min(_catalogFailures + 1, 5);
                var delay = _catalogTiming.Retry * (1 << (_catalogFailures - 1));
                _catalogEarliest = _catalogClock.Elapsed + delay;
                _catalogDue[next.Id] = _catalogEarliest;
                if (result.Status == ProbeStatus.AuthenticationRequired && !CatalogBusy)
                    RequireSession();
            }
        }
        catch (OperationCanceledException) when (read.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_catalogRead, read))
                _catalogRead = null;
        }
    }

    private void AcceptCatalogDirectory(WorkspaceCourse course, IReadOnlyList<MoodleCourseSection>? before,
        IReadOnlyList<MoodleCourseSection>? after)
    {
        if (after is null)
            Send("directory", new { course = course.Id, error = L("session.permissionDenied"), catalogUpdate = true });
        else
            PublishDirectory(course.Id, after, catalogUpdate: true);

        bool affectsReview = _review is { } review && ReviewIncludesCourse(review, course);
        if (affectsReview)
            FlagCatalogReviewChange(course.Id);
        if (before is null)
            return; // An initial prefetch isn't itself an update notice.

        var old = before.SelectMany(section => section.Items).ToDictionary(item => item.Id);
        var current = after?.SelectMany(section => section.Items).ToArray() ?? [];
        int added = current.Count(item => item.CanBatchDownload && !old.ContainsKey(item.Id));
        bool needsFolder = current.Any(item => item.IsFolder && (!old.TryGetValue(item.Id, out var prior) ||
            prior.Name != item.Name || prior.ContentRevision != item.ContentRevision || !prior.IsFolder));
        Send("catalogNotice", new
        {
            message = needsFolder ? L("catalog.folderUpdate") :
                added > 0 ? L("catalog.added", added) : L("catalog.updated"),
            folder = needsFolder,
            course = course.Id
        });
    }

    private Task OpenCatalogNoticeAsync(long courseId, JsonElement data)
    {
        long requestId = Number(data, "organizerRequestId");
        if (ReviewOpeningBlocked)
        {
            RejectReviewRequest(requestId, L("catalog.openBusy"));
            return Task.CompletedTask;
        }
        if (_review is { } review && _courses.TryGetValue(courseId, out var course) && ReviewIncludesCourse(review, course) &&
            (review.Semester is not null || review.Courses.Any(request => request.Id == courseId && request.SelectedIds is null)))
        {
            PublishReview(review, open: true, requestId: requestId);
            if (review.ScanCancellation is not null || !_sessionReady || _refreshing)
                return Task.CompletedTask;
            ApplyPendingCatalogForScan(review);
            return ScanAsync(review);
        }
        return OpenReviewAsync("course", courseId, data);
    }

    private async Task ApplyCatalogToReviewAsync()
    {
        if (_review is not { Preview: { } previous } review || _courseReviewCache is not { } cache)
            return;
        _catalogMerging = true;
        long version = _catalogChangeVersion;
        int revision = review.Revision;
        var identity = _identity.Token;
        var courses = CurrentReviewCourses(review);
        try
        {
            var job = CourseBatchDownload.ForReview(_client, courses, review.Semester);
            var preview = await Task.Run(() => job.PrepareCachedAsync(cache, identity), identity);
            if (!Current(identity) || CatalogBusy || !ReferenceEquals(_review, review) || review.NeedsRefresh ||
                review.Error is not null || review.Revision != revision || version != _catalogChangeVersion)
                return;

            _catalogReviewChanges.Clear();
            review.Job = job;
            review.Courses = courses;
            review.KeepNewUnchecked = true;
            review.Preview = preview with { Failures = previous.Failures };
            ++review.Revision;
            PublishReview(review, catalogMerge: true);
        }
        catch (OperationCanceledException) when (identity.IsCancellationRequested) { }
        finally { _catalogMerging = false; }
    }

    private async Task SaveCatalogOverridesAsync(JsonElement data)
    {
        long requestId = Number(data, "requestId"), reviewId = Number(data, "reviewId"), revision = Number(data, "revision");
        void Reject(string key)
        {
            Send("categoryReceipt", new { requestId, reviewId, revision, saved = false, message = L(key),
                overrides = _review?.Id == reviewId ? _library.Capture().Overrides : null });
        }
        if (requestId <= 0 || _review is not { Preview: { } preview } review || review.Id != reviewId ||
            review.Revision != revision || _downloadCancellation is not null || review.ZipCancellation is not null ||
            !data.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Array ||
            changes.GetArrayLength() is 0 or > 40_000)
        { Reject("download.reviewChanged"); return; }
        var validKeys = preview.Files.ToDictionary(file => file.SelectionKey, StringComparer.Ordinal);
        var snapshot = _library.Capture();
        var updates = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var value in changes.EnumerateArray())
        {
            string? key = TextValue(value, "key");
            if (key is null || updates.ContainsKey(key) || !validKeys.TryGetValue(key, out var file) || file.PendingMetadata ||
                !value.TryGetProperty("category", out var category)) { Reject("download.reviewChanged"); return; }
            string? name = category.ValueKind == JsonValueKind.String ? category.GetString() : null;
            if (category.ValueKind == JsonValueKind.Null)
                updates[key] = null;
            else if (name is not null && snapshot.FindCategory(file.CourseId, name) is not null)
                updates[key] = name;
            else { Reject("download.reviewChanged"); return; }
        }
        bool wasPersistent = _library.Persistent;
        if (await WriteLibraryAsync(review, library => library.SetOverrides(updates)) is not bool saved) return;
        if (saved) Send("categoryReceipt", new { requestId, reviewId, revision, saved, persistent = _library.Persistent });
        else Reject("catalog.overrideSaveFailed");
        if (saved) QueueCatalogSave();
        if (wasPersistent != _library.Persistent) PublishLibraryConfiguration(review);
        _ = RefreshLibraryAsync(review, checkRemote: review.ScanCancellation is null);
    }

    private void QueueCatalogSave()
    {
        if (_closing || CatalogAccount is null || _courseReviewCache is null)
            return;
        _catalogDirty = true;
        if (_catalogSave is null || _catalogSave.IsCompleted)
            _catalogSave = SaveCatalogAsync();
    }

    private async Task SaveCatalogAsync()
    {
        while (_catalogDirty && !_closing)
        {
            // Coalesce a burst of metadata results and UI changes before writing one atomic snapshot.
            await Task.Delay(180);
            _catalogDirty = false;
            if (_closing || CatalogAccount is not { } account || _courseReviewCache is not { } cache)
                continue;
            var courses = _catalogCourses;
            // Keep the old cache format readable for rollback, but the library owns the authoritative overrides.
            var overrides = _library.Capture().Overrides.Where(pair => Enum.TryParse<CourseMaterialCategory>(pair.Value, out var category) &&
                category.ToString() == pair.Value).ToDictionary(pair => pair.Key,
                    pair => Enum.Parse<CourseMaterialCategory>(pair.Value), StringComparer.Ordinal);
            CancellationToken token = _identity.Token;
            try { await Task.Run(() => _catalogStore.Save(account, cache.Capture(courses, overrides), token), token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }

    private async Task CloseAfterCatalogSaveAsync()
    {
        _closingAfterCatalogSave = true;
        CancelLibraryContentCheck();
        _catalogRead?.Cancel();
        try
        {
            await Task.WhenAll(_libraryWrite, _preferenceWrite, _deepCommit).ConfigureAwait(
                ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            if (_catalogSave is { } save) await save;
        }
        finally { if (!_closing) Close(); }
    }
}

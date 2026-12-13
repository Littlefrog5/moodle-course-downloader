using System.Text.Json;
using MoodleCourseDownloader.Core;
using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader;

internal sealed partial class WorkspaceForm
{
    private readonly CourseLibraryStore _libraryStore;
    private CourseLibraryState _library = new();

    private void PublishLibraryOverrides() => Send("catalogOverrides", _library.Capture().Overrides
        .Select(pair => new { key = pair.Key, category = pair.Value }));

    private static object[] LibraryCourses(ReviewSession review, CourseLibrarySnapshot snapshot) => review.Courses
        .Select(request => (object)new
        {
            courseId = request.Id,
            rootDirectory = snapshot.GetCourse(request.Id).RootDirectory,
            prefixDownloadWeek = snapshot.GetCourse(request.Id).PrefixDownloadWeek,
            categories = snapshot.GetCourse(request.Id).Categories.Select(category => new
            {
                category.Id, category.Name, category.Directory,
                effectiveDirectory = snapshot.ResolveDirectory(request.Id, category.Id)
            })
        }).ToArray();

    private static bool HasLibraryPaths(ReviewSession review, CourseLibrarySnapshot snapshot) => review.Semester is null &&
        review.Courses.Select(course => snapshot.GetCourse(course.Id)).Any(course => course.RootDirectory is not null ||
            course.Categories.Any(category => category.Directory is not null));

    private void PublishLibraryConfiguration(ReviewSession review, bool weekOnly = false) => Send("libraryConfiguration", new
    {
        reviewId = review.Id, courses = LibraryCourses(review, _library.Capture()), persistent = _library.Persistent, weekOnly
    });

    private bool TryLibraryCourse(JsonElement data, out ReviewSession review, out long courseId)
    {
        review = _review!;
        courseId = Number(data, "course");
        return review is not null && review.Id == Number(data, "reviewId") && _courses.ContainsKey(courseId) &&
            review.Courses.Any(course => course.Id == Number(data, "course")) && _downloadCancellation is null;
    }

    // Enqueue on the window thread in message order. Never wait for the shared file lock here.
    private Task _libraryWrite = Task.CompletedTask;
    private Task<bool?> WriteLibraryAsync(ReviewSession review, Func<CourseLibraryState, bool> write)
    {
        var previous = _libraryWrite;
        var library = _library;
        var identity = _identity.Token;
        bool Active() => Current(identity) && ReferenceEquals(library, _library) && ReferenceEquals(review, _review);
        async Task<bool?> SaveAsync()
        {
            await previous.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            if (!Active()) return null;
            bool saved = await Task.Run(() => !identity.IsCancellationRequested && write(library));
            return Active() ? saved : null;
        }
        var pending = SaveAsync();
        _libraryWrite = pending;
        return pending;
    }

    private async Task SaveWeekPreferenceAsync(JsonElement data)
    {
        long id = Number(data, "reviewId");
        if (_organizerVisible && TryLibraryCourse(data, out var review, out long courseId) && !_catalogPicker &&
            review.ZipCancellation is null && data.TryGetProperty("enabled", out var enabled) &&
            enabled.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            bool value = enabled.GetBoolean();
            if (await WriteLibraryAsync(review, library => library.SetDownloadWeekPrefix(courseId, value)) is not bool saved) return;
            PublishLibraryConfiguration(review, weekOnly: true);
            if (!saved)
                Send("toast", new { message = L("library.weekSaveFailed") });
            if (HasLibraryPaths(review, _library.Capture()))
                _ = RefreshLibraryAsync(review, checkRemote: false);
        }
        Send("weekPreferenceFinished", new { reviewId = id });
    }

    private async Task AddLibraryCategoryAsync(JsonElement data)
    {
        if (!TryLibraryCourse(data, out var review, out long courseId))
            return;
        string? name = TextValue(data, "name")?.Trim();
        if (name is null || !CourseLibraryPaths.IsValidCategoryName(name))
        {
            Send("toast", new { message = L("library.invalidCategory") });
            return;
        }
        if (await WriteLibraryAsync(review, library => library.AddCategory(courseId, name, out _)) is not bool saved) return;
        if (!saved)
            Send("toast", new { message = L("library.categorySaveFailed") });
        PublishLibraryConfiguration(review);
        _ = RefreshLibraryAsync(review, checkRemote: review.ScanCancellation is null);
    }

    private Task ChooseLibraryPathAsync(JsonElement data)
    {
        if (!TryLibraryCourse(data, out var review, out long courseId))
        {
            CloseCatalogPicker();
            return Task.CompletedTask;
        }
        string? categoryId = TextValue(data, "category");
        var category = categoryId is null ? null : _library.Capture().FindCategory(courseId, categoryId);
        if (categoryId is not null && category is null)
        {
            CloseCatalogPicker();
            return Task.CompletedTask;
        }

        var identity = _identity.Token;
        string? destination;
        _nativeDialogOpen = true;
        try
        {
            destination = _pickDestination($"{_courses[courseId].Name} · {category?.Name ?? T("library.courseDefaultLocation")}", false);
        }
        finally { _nativeDialogOpen = false; }
        if (string.IsNullOrWhiteSpace(destination) || !Current(identity) || !ReferenceEquals(review, _review) ||
            !_courses.ContainsKey(courseId))
            return Task.CompletedTask;

        return SetLibraryPathAsync(review, courseId, categoryId, destination);
    }

    private Task ClearLibraryPathAsync(JsonElement data)
    {
        if (TryLibraryCourse(data, out var review, out long courseId))
            return SetLibraryPathAsync(review, courseId, TextValue(data, "category"), null);
        return Task.CompletedTask;
    }

    private async Task SetLibraryPathAsync(ReviewSession review, long courseId, string? categoryId, string? directory)
    {
        if (await WriteLibraryAsync(review, library => categoryId is null ? library.SetRoot(courseId, directory)
            : library.SetCategoryDirectory(courseId, categoryId, directory)) is not bool saved) return;
        if (!saved)
            Send("toast", new { message = L("library.pathSaveFailed") });
        PublishLibraryConfiguration(review);
        _ = RefreshLibraryAsync(review, checkRemote: review.ScanCancellation is null);
    }

    private Task RequestLibraryRefreshAsync(JsonElement data)
    {
        if (_review is not { LibraryInspection: null } review || review.Id != Number(data, "reviewId"))
            return Task.CompletedTask;
        if (Boolean(data, "force"))
        {
            CancelLibraryContentCheck();
            foreach (var file in review.Preview?.Files ?? []) _contentChecks.Remove(file.SelectionKey);
        }
        return RefreshLibraryAsync(review, checkRemote: review.ScanCancellation is null);
    }

    private Task<CourseLibraryMatchScope> GetLibraryMatchScopeAsync(ReviewSession review, BatchDownloadPreview preview,
        CancellationToken token)
    {
        var requests = review.Courses;
        var cache = _courseReviewCache;
        bool trustPreview = !review.NeedsRefresh && _catalogReviewChanges.Count == 0 && CourseLibraryMatchScope.IsComplete(preview);
        // A date guess or the semester selected in the UI is not a confirmed course semester.
        var semesters = requests.Where(request => _courses.GetValueOrDefault(request.Id) is
                { Semester: not null, InferredFromDates: false })
            .ToDictionary(request => request.Id, request => _courses[request.Id].Semester!);
        return Task.Run(async () =>
        {
            var known = new List<BatchDownloadPreviewItem>();
            var complete = new HashSet<long>();
            var byCourse = preview.Files.ToLookup(file => file.CourseId);
            foreach (var course in requests)
            {
                token.ThrowIfCancellationRequested();
                if (course.SelectedIds is null && trustPreview)
                {
                    known.AddRange(byCourse[course.Id]);
                    complete.Add(course.Id);
                }
                else if (cache is not null)
                {
                    // This is a cache-only reconstruction, never a request for metadata or bodies.
                    var full = await CourseBatchDownload.ForReview(_client, [course with { SelectedIds = null }])
                        .PrepareCachedAsync(cache, token).ConfigureAwait(false);
                    known.AddRange(full.Files);
                    if (CourseLibraryMatchScope.IsComplete(full)) complete.Add(course.Id);
                }
            }
            return new CourseLibraryMatchScope(known, complete, semesters);
        }, token);
    }

    private static void CancelLibraryInspection(ReviewSession? review)
    {
        if (review is null)
            return;
        review.LibraryInspection?.Cancel();
        review.LibraryInspection = null;
        review.LibraryMissingWhileChecking = null;
        review.LibraryStates = null;
    }

    private void PublishLibraryStatus(ReviewSession review, long generation, bool checking,
        IReadOnlyList<CourseLibraryFileState>? states = null) => Send("libraryStatus", new
    {
        reviewId = review.Id, review.Revision, generation, checking,
        files = (states ?? []).Select(state => new
        {
            state.Key, state.CategoryId, state.Directory, state.Path,
            status = state.Status.ToString(), detail = state.DisplayDetail, state.DecisionToken, state.CanKeepBoth,
            contentCheck = state.ContentCheck?.Status.ToString(),
            possibleUpdate = state.Status == CourseLibraryFileStatus.UpdateAvailable &&
                CourseLibraryInspector.Compare(state.Record?.Version, state.RemoteVersion) == MoodleVersionComparison.PossibleChange
        })
    });

    private async Task RefreshLibraryAsync(ReviewSession review, bool checkRemote)
    {
        if (_closing || !ReferenceEquals(_review, review) || review.ZipCancellation is not null)
            return;

        CancelLibraryContentCheck();
        CancelLibraryInspection(review);
        long generation = ++review.LibraryGeneration;
        CourseLibraryState library = _library;
        if (review.Preview is not { } preview) return;

        var identity = _identity.Token;
        using var inspection = CancellationTokenSource.CreateLinkedTokenSource(identity);
        review.LibraryInspection = inspection;
        CancellationToken token = inspection.Token;
        int revision = review.Revision;
        bool IsCurrent() => Current(identity) && !token.IsCancellationRequested && ReferenceEquals(review, _review) &&
            ReferenceEquals(inspection, review.LibraryInspection) && ReferenceEquals(library, _library) &&
            review.Revision == revision && ReferenceEquals(preview, review.Preview);

        _diagnosticLog?.Record(DiagnosticEvent.LibraryCheck, DiagnosticState.Started, review.Id, files: preview.Files.Count);
        DiagnosticState logStatus = DiagnosticState.Cancelled;
        DiagnosticError? logError = null;
        int? missing = null;
        int remoteFailures = 0;
        bool wasEnabled = review.LibraryEnabled;
        review.LibraryEnabled = HasLibraryPaths(review, library.Capture());
        if (review.LibraryEnabled) PublishLibraryStatus(review, generation, checking: true);
        try
        {
            await Task.Run(library.RefreshShared, token);
            if (!IsCurrent()) return;
            var snapshot = library.Capture();
            bool enabled = HasLibraryPaths(review, snapshot);
            if (enabled != review.LibraryEnabled)
            {
                review.LibraryEnabled = enabled;
                PublishLibraryConfiguration(review);
                if (enabled) PublishLibraryStatus(review, generation, checking: true);
            }
            if (!enabled)
            {
                if (wasEnabled) PublishLibraryStatus(review, generation, checking: false);
                logStatus = DiagnosticState.Completed;
                return;
            }
            // Coalesce a burst of incremental metadata and drag/undo operations. No request downloads a body.
            await Task.Delay(75, token);
            var scope = await GetLibraryMatchScopeAsync(review, preview, token);
            if (!IsCurrent()) return;
            var versions = new Dictionary<string, MoodleFileVersion>(StringComparer.Ordinal);
            static (string, string, long?) VersionKey(BatchDownloadPreviewItem file) => (file.SelectionKey, file.FileName, file.ActivityRevision);
            foreach (var file in preview.Files)
                if (file.ZipMember is { } zip)
                    versions.Add(file.SelectionKey, zip.Version);
                else if (review.LibraryVersions.TryGetValue(VersionKey(file), out var priorVersion))
                    versions.Add(file.SelectionKey, priorVersion);
            Task<IReadOnlyList<CourseLibraryFileState>> InspectAsync() =>
                Task.Run(() => CourseLibraryInspector.Inspect(snapshot, preview.Files, versions, token, scope: scope), token);
            var states = await InspectAsync();
            if (!IsCurrent())
                return;

            if (checkRemote && _sessionReady && !_refreshing && !review.NeedsRefresh)
            {
                var existing = states.Where(state => state.Status is not (CourseLibraryFileStatus.Unconfigured or
                    CourseLibraryFileStatus.Missing or CourseLibraryFileStatus.Unavailable or CourseLibraryFileStatus.Ambiguous or
                    CourseLibraryFileStatus.ExistingElsewhere)).Select(state => state.Key)
                    .ToHashSet(StringComparer.Ordinal);
                var cookies = _cookies.ToArray();
                // Only verified local absences can be confirmed before the remote version checks finish.
                review.LibraryMissingWhileChecking = states.Where(state => state.Status == CourseLibraryFileStatus.Missing)
                    .ToDictionary(state => state.Key, StringComparer.Ordinal);
                PublishLibraryStatus(review, generation, checking: true, states);
                foreach (var group in preview.Files.Where(file => file.ZipMember is null && existing.Contains(file.SelectionKey)).Chunk(3))
                {
                    token.ThrowIfCancellationRequested();
                    var results = await Task.WhenAll(group.Select(file => file.FolderMember is { } folder
                        ? _client.GetFolderFileVersionAsync(folder, cookies, token)
                        : _client.GetCourseFileVersionAsync(file.ActivityId, cookies, token)));
                    if (!IsCurrent())
                        return;
                    for (int i = 0; i < group.Length; i++)
                    {
                        if (results[i].Status != ProbeStatus.Success) ++remoteFailures;
                        if (results[i].Status == ProbeStatus.AuthenticationRequired)
                        {
                            RequireSession();
                            break;
                        }
                        if (results[i] is { Status: ProbeStatus.Success, Version: { } version })
                            versions[group[i].SelectionKey] = version;
                        else if (results[i].Version is { ResourceRevision: { } revisionHint } partial &&
                            versions.GetValueOrDefault(group[i].SelectionKey)?.ResourceRevision != revisionHint)
                            versions[group[i].SelectionKey] = partial;
                    }
                    if (!_sessionReady)
                        break;
                }
                if (versions.Count > 0) states = await InspectAsync();
            }

            if (!IsCurrent())
                return;
            review.LibraryVersions = preview.Files.Where(file => versions.ContainsKey(file.SelectionKey))
                .ToDictionary(VersionKey, file => versions[file.SelectionKey]);
            bool wasPersistent = library.Persistent;
            bool observe = checkRemote && _sessionReady && !_refreshing && !review.NeedsRefresh;
            var failure = await Task.Run(() =>
            {
                var matches = CourseLibraryInspector.VerifiedZipMatches(states).ToArray();
                var observations = observe ? CourseLibraryInspector.Observations(states).ToArray() : [];
                if (matches.Length + observations.Length == 0 || library.RecordInspection(observations, matches, snapshot, token))
                    return null;
                return matches.Length > 0 ? "library.zipRecordFailed" : "library.versionRecordFailed";
            }, token);
            if (!IsCurrent()) return;
            if (failure is not null) Send("toast", new { message = L(failure) });
            review.LibraryStates = WithContentChecks(preview, states, discardStale: true);
            review.LibraryDue = _catalogClock.Elapsed + _catalogTiming.Interval;
            if (wasPersistent != library.Persistent)
                PublishLibraryConfiguration(review);
            PublishLibraryStatus(review, generation, checking: false, review.LibraryStates.Values.ToArray());
            if (_diagnosticLog is not null) missing = states.Count(state => state.Status == CourseLibraryFileStatus.Missing);
            logStatus = remoteFailures == 0 ? DiagnosticState.Completed : DiagnosticState.Incomplete;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            logStatus = DiagnosticState.Failed;
            logError = DiagnosticLog.Classify(error);
            if (IsCurrent())
            {
                review.LibraryDue = _catalogClock.Elapsed + _catalogTiming.Retry;
                Send("toast", new { message = L("library.statusCheckFailed") });
                PublishLibraryStatus(review, generation, checking: false);
            }
        }
        finally
        {
            _diagnosticLog?.Record(DiagnosticEvent.LibraryCheck, logStatus, review.Id, files: preview.Files.Count,
                missing: missing, failures: remoteFailures, error: logError);
            if (ReferenceEquals(inspection, review.LibraryInspection))
            {
                review.LibraryInspection = null;
                review.LibraryMissingWhileChecking = null;
            }
        }
    }
}

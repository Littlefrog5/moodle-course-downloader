using System.Text.Json;
using MoodleCourseDownloader.Core;
using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader;

internal sealed partial class WorkspaceForm
{
    private ReviewSession? _review;
    private long _nextReviewId;
    private CourseBatchDownload? _download;
    private long? _downloadReviewId;
    private CancellationTokenSource? _downloadCancellation;
    private BatchDownloadSummary? _downloadResult;
    private UiMessage? _downloadTitle;

    private sealed class ReviewSession(long id, string key, UiMessage title, string? semester, BatchDownloadCourse[] courses, CourseBatchDownload job)
    {
        internal long Id { get; } = id;
        internal string Key { get; } = key;
        internal UiMessage Title { get; set; } = title;
        internal string? Semester { get; } = semester;
        internal BatchDownloadCourse[] Courses { get; set; } = courses;
        internal CourseBatchDownload Job { get; set; } = job;
        internal int Revision { get; set; }
        internal bool NeedsRefresh { get; set; }
        internal bool KeepNewUnchecked { get; set; }
        internal CancellationTokenSource? ScanCancellation { get; set; }
        internal CancellationTokenSource? ZipCancellation { get; set; }
        internal UiMessage? ZipNotice { get; set; }
        internal BatchDownloadPreview? Preview { get; set; }
        internal UiMessage? Error { get; set; }
        internal CancellationTokenSource? LibraryInspection { get; set; }
        internal IReadOnlyDictionary<string, CourseLibraryFileState>? LibraryStates { get; set; }
        internal IReadOnlyDictionary<string, CourseLibraryFileState>? LibraryMissingWhileChecking { get; set; }
        internal Dictionary<(string Key, string Name, long? ActivityRevision), MoodleFileVersion> LibraryVersions { get; set; } = [];
        internal long LibraryGeneration { get; set; }
        internal TimeSpan LibraryDue { get; set; }
        internal bool LibraryEnabled { get; set; }
        internal bool FromSidebar { get; set; }
    }

    private bool ReviewOpeningBlocked => _downloadCancellation is not null || _review?.ZipCancellation is not null ||
        _nativeDialogOpen || _catalogPicker || !_libraryWrite.IsCompleted;

    private void RejectReviewRequest(long requestId, UiMessage? message = null)
    {
        if (requestId > 0) Send("organizerUnavailable", new { requestId });
        if (message is not null) Send("toast", new { message });
    }

    private async Task OpenReviewAsync(string? scope, long courseId, JsonElement data, long[]? picked = null, bool cachedOnly = false,
        bool locationsOnly = false)
    {
        long requestId = Number(data, "organizerRequestId");
        bool fromSidebar = Boolean(data, "fromSidebar");
        if (ReviewOpeningBlocked || _courseReviewCache is not { } cache || cachedOnly && cache.FindDirectory(courseId) is null)
        {
            RejectReviewRequest(requestId, L("review.openBlocked"));
            return;
        }

        BatchDownloadCourse[] courses;
        UiMessage title;
        string key;
        string? semester = null;
        if (scope == "semester")
        {
            semester = CoursePreferences.GetAutomaticSemester(_today());
            courses = SemesterCourses(semester);
            title = L("review.organizeTermTitle", semester);
            key = $"semester:{semester}";
        }
        else if (scope is "course" or "selected" or "single" && _courses.TryGetValue(courseId, out var course))
        {
            if (Boolean(data, "inOrganizer") && (!_sessionReady || _refreshing) && cache.FindDirectory(course.Id) is null)
            {
                RejectReviewRequest(requestId, L("review.noCachedDirectory"));
                return;
            }
            HashSet<long>? selected = null;
            if (scope is "selected" or "single")
            {
                if (cache.FindDirectory(course.Id) is not { } sections)
                {
                    RejectReviewRequest(requestId, L("review.directoryChanged"));
                    return;
                }
                var ids = picked ?? ReadActivityIds(data);
                var downloadable = sections.SelectMany(section => section.Items).Where(item => item.CanBatchDownload)
                    .Select(item => item.Id).ToHashSet();
                selected = ids.Where(downloadable.Contains).ToHashSet();
                if (selected.Count == 0)
                {
                    RejectReviewRequest(requestId, L("review.noSelectedMaterials"));
                    return;
                }
            }
            courses = [new(course.Id, course.Name, SelectedIds: selected)];
            title = selected is null ? L("common.raw", course.Name) : L("review.downloadSelectedTitle", course.Name);
            key = selected is null ? $"course:{course.Id}" : $"course:{course.Id}:{string.Join(',', selected.Order())}";
        }
        else
        {
            RejectReviewRequest(requestId, L("review.courseChanged"));
            return;
        }

        if (courses.Length == 0)
        {
            RejectReviewRequest(requestId, L("review.noCoursesToOrganize"));
            return;
        }

        if (_review is { } previous && previous.Key == key &&
            (!cachedOnly || previous.Preview is { MissingDirectory: false } || previous.ScanCancellation is not null))
        {
            previous.FromSidebar = fromSidebar;
            if (!cachedOnly && !locationsOnly && _sessionReady && !_refreshing && previous.ScanCancellation is null &&
                (previous.NeedsRefresh || _catalogReviewChanges.Count > 0 || previous.Preview is { MissingDirectory: true } ||
                    previous.Preview?.ProvisionalFiles.Count > 0 ||
                    _deepVisible && (previous.Error is not null || previous.Preview?.Failures.Count > 0)))
            {
                ApplyPendingCatalogForScan(previous);
                await ScanAsync(previous, open: true, requestId: requestId);
            }
            else
                PublishReview(previous, open: true, requestId: requestId, checkRemote: !cachedOnly && !locationsOnly);
            return;
        }

        _review?.ScanCancellation?.Cancel();
        CancelLibraryInspection(_review);
        _catalogReviewChanges.Clear();
        var review = new ReviewSession(++_nextReviewId, key, title, semester, courses, CourseBatchDownload.ForReview(_client, courses, semester));
        review.FromSidebar = fromSidebar;
        _review = review;
        if (!cachedOnly && !locationsOnly && _sessionReady && !_refreshing)
            await ScanAsync(review, open: true, requestId: requestId);
        else
        {
            var token = _identity.Token;
            review.Preview = await review.Job.PrepareCachedAsync(cache, token);
            if (Current(token) && ReferenceEquals(review, _review))
                PublishReview(review, open: true, requestId: requestId, checkRemote: !cachedOnly && !locationsOnly);
        }
    }

    private BatchDownloadCourse[] SemesterCourses(string? semester) => _courses.Values
        .Where(course => semester is not null && course.Semester == semester)
        .Select(course => new BatchDownloadCourse(course.Id, course.Name)).ToArray();

    private static bool ReviewIncludesCourse(ReviewSession review, WorkspaceCourse course) => review.Semester is { } term
        ? term == course.Semester : review.Courses.Any(request => request.Id == course.Id) || review.Key == $"course:{course.Id}";

    private BatchDownloadCourse[] CurrentReviewCourses(ReviewSession review)
    {
        if (review.Semester is { } semester)
            return SemesterCourses(semester);
        if (review.Courses is [var request] && _courses.TryGetValue(request.Id, out var course))
        {
            review.Title = request.SelectedIds is null ? L("common.raw", course.Name) : L("review.downloadSelectedTitle", course.Name);
            return [request with { Name = course.Name }];
        }
        return [];
    }

    private void ApplyPendingCatalogForScan(ReviewSession review)
    {
        if (_catalogReviewChanges.Count > 0)
        {
            review.KeepNewUnchecked = true;
            review.NeedsRefresh = true;
            _catalogReviewChanges.Clear();
        }
    }

    private void RebuildReview(ReviewSession review)
    {
        review.Courses = CurrentReviewCourses(review);
        review.Job = CourseBatchDownload.ForReview(_client, review.Courses, review.Semester);
        review.Preview = null;
        review.NeedsRefresh = false;
        ++review.Revision;
    }

    private static long[] ReadActivityIds(JsonElement data) => data.ValueKind == JsonValueKind.Object &&
        data.TryGetProperty("activities", out var ids) && ids.ValueKind == JsonValueKind.Array
        ? ids.EnumerateArray().Where(value => value.ValueKind == JsonValueKind.Number)
            .Select(value => value.TryGetInt64(out long id) ? id : 0).ToArray() : [];

    private async Task ScanAsync(ReviewSession review, bool open = false, long requestId = 0)
    {
        if (!_sessionReady || _refreshing || _courseReviewCache is not { } cache ||
            review.ScanCancellation is not null || review.ZipCancellation is not null || !ReferenceEquals(_review, review))
            return;
        CancelLibraryContentCheck();
        ApplyPendingCatalogForScan(review);
        if (review.NeedsRefresh)
            RebuildReview(review);
        CancellationToken token = _identity.Token;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var updates = new System.Windows.Forms.Timer { Interval = 125 };
        review.ScanCancellation = cancellation;
        review.Error = null;
        _diagnosticLog?.Record(DiagnosticEvent.Scan, DiagnosticState.Started, review.Id, courses: review.Courses.Length);
        DiagnosticState logStatus = DiagnosticState.Cancelled;
        DiagnosticError? logError = null;
        var progress = new LatestScanValue<BatchDownloadProgress>();
        var partial = new LatestScanValue<BatchDownloadPreview>();
        bool IsCurrentScan() => Current(token) && ReferenceEquals(review, _review) &&
            ReferenceEquals(review.ScanCancellation, cancellation);
        updates.Tick += (_, _) =>
        {
            if (!IsCurrentScan() || cancellation.IsCancellationRequested)
                return;
            // A partial scan result is a full list. Paint the newest pending snapshot once per tick.
            if (partial.Take() is { } snapshot)
            {
                review.Preview = snapshot;
                PublishReview(review, catalogMerge: true);
            }
            if (progress.Take() is { } info)
                Send("scanProgress", new { id = review.Id, stage = info.Stage.ToString(), info.Completed, info.Total, info.CurrentItem });
        };
        try
        {
            var job = review.Job;
            review.Preview ??= await Task.Run(() => job.PrepareCachedAsync(cache, cancellation.Token), cancellation.Token);
            if (!IsCurrentScan()) return;
            cancellation.Token.ThrowIfCancellationRequested();
            var preparation = Task.Run(() => job.PrepareWithCacheAsync(cache, progress, cancellation.Token, partial), cancellation.Token);
            if (!preparation.IsCompleted)
            {
                PublishReview(review, open, requestId: requestId);
                open = false;
                updates.Start();
            }
            review.Preview = await preparation;
            logStatus = review.Preview.NeedsLogin ? DiagnosticState.SignInRequired :
                review.Preview.Failures.Count > 0 || review.Preview.MissingDirectory ? DiagnosticState.Incomplete : DiagnosticState.Completed;
            if (Current(token) && ReferenceEquals(_review, review))
            {
                if (review.Preview.NeedsLogin)
                    RequireSession();
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (IsCurrentScan() && partial.Take() is { } snapshot)
                review.Preview = snapshot;
            review.Error = L("review.scanWasPaused");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        {
            logStatus = DiagnosticState.Failed;
            logError = DiagnosticLog.Classify(ex);
            review.Error = L("review.scanIncomplete");
        }
        finally
        {
            updates.Stop();
            review.ScanCancellation = null;
            _diagnosticLog?.Record(DiagnosticEvent.Scan, logStatus, review.Id, courses: review.Courses.Length,
                files: review.Preview?.Files.Count, failures: review.Preview?.Failures.Count, skipped: review.Preview?.SkippedActivities, error: logError);
            if (logStatus is DiagnosticState.Incomplete or DiagnosticState.SignInRequired && review.Preview is { } inspected)
                _diagnosticLog?.RecordBatchErrors(DiagnosticEvent.Scan, review.Id, inspected.Failures.Select(failure => failure.Error));
            if (Current(token) && ReferenceEquals(_review, review))
            {
                QueueCatalogSave(); // Persist successful metadata even if a later read was paused.
                PublishReview(review, open, requestId: requestId);
            }
        }
    }

    private sealed class LatestScanValue<T> : IProgress<T> where T : class
    {
        private T? _value;
        public void Report(T value) => Interlocked.Exchange(ref _value, value);
        internal T? Take() => Interlocked.Exchange(ref _value, null);
    }

    private void PublishReview(ReviewSession review, bool open = false, bool catalogMerge = false, long requestId = 0,
        bool checkRemote = true, string[]? deepChangedKeys = null)
    {
        LoadDeepMarks();
        var cachedCourseIds = review.Courses.Where(course => _courseReviewCache?.FindDirectory(course.Id) is not null)
            .Select(course => course.Id).ToArray();
        Send("review", new
        {
            review.Id, review.Title, review.Semester, review.Revision, review.NeedsRefresh, open, catalogMerge, review.FromSidebar,
            organizerRequestId = open ? requestId : 0,
            review.KeepNewUnchecked,
            skipLibraryRefresh = !checkRemote, deepChangedKeys,
            courses = review.Courses.Select(course => new { course.Id, course.Name }),
            libraryCourses = LibraryCourses(review, _library.Capture()),
            libraryPersistent = _library.Persistent,
            scanning = review.ScanCancellation is not null,
            zipBusy = review.ZipCancellation is not null, review.ZipNotice,
            error = review.Error,
            files = review.Preview?.Files.Concat(review.Preview.ProvisionalFiles).Select(file => new
            {
                file.Id, key = file.SelectionKey, file.Course, file.CourseId, file.Section, file.SourceFolder, file.FileName,
                weekName = CourseDownloadName.WeekName(file),
                category = file.Assessment.Classification.Category.ToString(),
                file.PendingMetadata, needsReview = file.Assessment.Classification.ReviewReason is not null,
                deepEligible = DeepOrganizeSources.IsEligible(file), deepNote = DeepMarkNote(file),
                evidence = Explain(file), zipState = file.ZipState?.ToString(), zipMessage = file.ZipDisplayMessage, file.ZipOriginalOnly,
                zipParent = file.ZipMember?.ArchiveName, zipPath = file.ZipMember?.Path
            }),
            failures = review.Preview?.Failures.Select(FailureDetails),
            skippedActivities = review.Preview?.SkippedActivities ?? 0,
            activityNotices = ActivityNotices(review),
            needsLogin = review.Preview?.NeedsLogin ?? false,
            needsDetails = review.Preview is { } preview && (preview.MissingDirectory || preview.ProvisionalFiles.Count > 0),
            hasDirectory = cachedCourseIds.Length > 0, cachedCourseIds
        });
        if (review.ZipCancellation is null)
            _ = RefreshLibraryAsync(review, checkRemote: checkRemote && review.ScanCancellation is null && !review.NeedsRefresh);
        if (_deepVisible) PublishDeepState();
    }

    private static UiMessage Explain(BatchDownloadPreviewItem file)
    {
        var assessment = file.Assessment;
        var evidence = assessment.Evidence;
        var details = new List<UiMessage>();
        if (assessment.Classification.ReviewReason is { } reason) details.Add(ClassificationReason(reason));
        if (file.ZipMember is not null) details.Add(L("evidence.zip"));
        if (evidence.HasFlag(CourseMaterialEvidence.Cst210LabFileName)) details.Add(L("evidence.labFilename"));
        if (evidence.HasFlag(CourseMaterialEvidence.ActivityTitle)) details.Add(L("evidence.moodleTitle"));
        if (evidence.HasFlag(CourseMaterialEvidence.FileName)) details.Add(L("evidence.filename"));
        if (evidence.HasFlag(CourseMaterialEvidence.FolderName)) details.Add(L("evidence.folder", assessment.FolderName));
        if (evidence.HasFlag(CourseMaterialEvidence.CourseConvention)) details.Add(L("evidence.convention"));
        if (evidence.HasFlag(CourseMaterialEvidence.SectionName)) details.Add(L("evidence.section", file.Section));
        return details.Count > 0 ? details.Aggregate((left, right) => L("common.withDetail", left, right)) : L("evidence.general");
    }

    private Task StopScanAsync()
    {
        _review?.ScanCancellation?.Cancel();
        return Task.CompletedTask;
    }

    private async Task ConfirmReviewAsync(long id, JsonElement data)
    {
        long revision = Number(data, "revision");
        if (!_sessionReady || _refreshing || !_libraryWrite.IsCompleted || _downloadCancellation is not null || _review is not { } review ||
            review.Id != id || review.Revision != revision || review.NeedsRefresh ||
            review.Error is not null || review.ScanCancellation is not null || review.ZipCancellation is not null ||
            review.Preview is not { NeedsLogin: false } preview)
        {
            _diagnosticLog?.Record(DiagnosticEvent.Confirmation, DiagnosticState.Blocked, _review?.Id,
                reason: DiagnosticReason.ReviewUnavailable);
            CloseCatalogPicker();
            return;
        }
        if (_catalogReviewChanges.Count > 0)
        {
            _diagnosticLog?.Record(DiagnosticEvent.Confirmation, DiagnosticState.Blocked, review.Id, reason: DiagnosticReason.CatalogChanged);
            CloseCatalogPicker();
            await RejectOutdatedSelectionAsync();
            return;
        }

        var library = _library;
        var snapshot = library.Capture();
        bool useLibrary = HasLibraryPaths(review, snapshot);
        long libraryGeneration = review.LibraryGeneration;
        bool checkingLibrary = useLibrary && review.LibraryInspection is not null;
        var libraryStates = checkingLibrary ? review.LibraryMissingWhileChecking : review.LibraryStates;

        void BlockConfirmation(DiagnosticReason reason, string messageKey)
        {
            _diagnosticLog?.Record(DiagnosticEvent.Confirmation, DiagnosticState.Blocked, review.Id, reason: reason);
            CloseCatalogPicker();
            Send("toast", new { message = L(messageKey) });
        }

        // A confirmation belongs to the inspected generation shown to the user, not the latest one we happen to have.
        if ((!useLibrary && review.LibraryInspection is not null) || Number(data, "libraryGeneration") != (useLibrary ? libraryGeneration : 0))
        {
            BlockConfirmation(DiagnosticReason.SelectionChanged, "download.reviewChanged");
            return;
        }
        if (useLibrary && libraryStates is null)
        {
            BlockConfirmation(DiagnosticReason.LibraryChecking, "download.waitForVerification");
            return;
        }
        var selection = new List<BatchDownloadSelection>();
        var plans = new Dictionary<int, CourseLibraryTransferPlan>();
        bool invalid = false;
        if (data.TryGetProperty("selection", out var selections) && selections.ValueKind == JsonValueKind.Array &&
            selections.GetArrayLength() <= preview.Files.Count)
        {
            var available = preview.Files.ToDictionary(file => file.Id);
            foreach (var choice in selections.EnumerateArray())
            {
                long fileId = Number(choice, "id");
                string? value = TextValue(choice, "category");
                if (fileId is <= 0 or > int.MaxValue || !available.Remove((int)fileId, out var file) || value is null ||
                    snapshot.FindCategory(file.CourseId, value) is not { } definition ||
                    snapshot.CategoryId(file.SelectionKey, file.CourseId, file.Assessment.Classification.Category) != value)
                {
                    invalid = true;
                    break;
                }
                bool builtIn = Enum.TryParse(value, ignoreCase: false, out CourseMaterialCategory category) && category.ToString() == value;
                selection.Add(new((int)fileId, builtIn ? category : CourseMaterialCategory.Others,
                    !builtIn || Boolean(choice, "manuallyClassified") || category != file.Assessment.Classification.Category)
                    { CustomCategoryName = builtIn ? null : definition.Name,
                      PrefixDownloadWeek = snapshot.GetCourse(file.CourseId).PrefixDownloadWeek });

                string? mode = TextValue(choice, "updateMode");
                string? token = TextValue(choice, "updateToken");
                string? directory = useLibrary ? snapshot.ResolveDirectory(file.CourseId, value) : null;
                var state = directory is null ? null : libraryStates?.GetValueOrDefault(file.SelectionKey);
                // Do not partially accept a batch that still needs an update decision or a temporary destination.
                if (checkingLibrary && (state is not { Status: CourseLibraryFileStatus.Missing } || mode is not null || token is not null))
                {
                    BlockConfirmation(DiagnosticReason.LibraryChecking, "download.waitForVerification");
                    return;
                }
                if (directory is not null)
                {
                    if (state is null || state.CategoryId != value ||
                        !string.Equals(state.Directory, directory, StringComparison.OrdinalIgnoreCase) ||
                        state.Plan(mode, token) is not { } plan ||
                        state.NameVariantStamp is not null && !CourseLibraryContentCheck.LocalStampIsCurrent(state))
                    {
                        invalid = true;
                        break;
                    }
                    plans.Add((int)fileId, plan);
                }
                else if (mode is not null)
                {
                    invalid = true;
                    break;
                }
            }
        }
        if (invalid)
        {
            BlockConfirmation(DiagnosticReason.SelectionChanged, "download.reviewChanged");
            _ = RefreshLibraryAsync(review, checkRemote: true);
            return;
        }
        if (selection.Count == 0)
        {
            _diagnosticLog?.Record(DiagnosticEvent.Confirmation, DiagnosticState.Blocked, review.Id, reason: DiagnosticReason.NoSelection);
            CloseCatalogPicker();
            Send("toast", new { message = L("download.checkOne") });
            return;
        }

        string? destination = plans.Values.FirstOrDefault()?.Directory;
        long catalogVersion = _catalogChangeVersion;
        if (plans.Count < selection.Count)
        {
            _nativeDialogOpen = true;
            try
            {
                bool archive = review.Semester is not null;
                destination = _pickDestination(T(archive ? "download.chooseArchiveFolder" : "download.chooseMaterialsFolder"), archive);
            }
            finally { _nativeDialogOpen = false; CloseCatalogPicker(); }
        }
        else CloseCatalogPicker();
        if (string.IsNullOrWhiteSpace(destination) || _closing || !ReferenceEquals(_review, review))
        {
            _diagnosticLog?.Record(DiagnosticEvent.Confirmation, DiagnosticState.Cancelled, review.Id, files: selection.Count,
                reason: string.IsNullOrWhiteSpace(destination) ? DiagnosticReason.DestinationCancelled : DiagnosticReason.ReviewUnavailable);
            return;
        }
        // The native dialog pumps messages. An in-flight directory check can remove a selected item
        // before the dialog returns, even though applying the new review UI was deferred.
        if (catalogVersion != _catalogChangeVersion || review.Revision != revision || review.NeedsRefresh ||
            useLibrary && libraryGeneration != review.LibraryGeneration)
        {
            _diagnosticLog?.Record(DiagnosticEvent.Confirmation, DiagnosticState.Blocked, review.Id, reason: DiagnosticReason.SelectionChanged);
            await RejectOutdatedSelectionAsync();
            return;
        }
        if (!_sessionReady || _refreshing || _downloadCancellation is not null || review.ScanCancellation is not null || review.ZipCancellation is not null)
        {
            _diagnosticLog?.Record(DiagnosticEvent.Confirmation, DiagnosticState.Blocked, review.Id, reason: DiagnosticReason.ReviewUnavailable);
            return;
        }

        if (plans.Count > 0)
            review.Job.ConfirmLibrary(selection, destination, plans, library, snapshot);
        else review.Job.Confirm(selection, destination);
        _download = review.Job;
        _downloadReviewId = review.Id;
        _diagnosticLog?.Record(DiagnosticEvent.Confirmation, DiagnosticState.Completed, review.Id, files: selection.Count);
        _downloadTitle = review.Semester is null ? review.Title : L("download.archiveTitle", review.Semester);
        CancelLibraryInspection(review);
        _review = null;
        _catalogReviewChanges.Clear();
        Send("reviewConfirmed", new { id });
        await RunDownloadAsync(review.Job, open: true);
    }

    private void CloseCatalogPicker()
    {
        _catalogPicker = false;
        Send("pickerClosed", new { requestId = _pickerRequestId });
        _pickerRequestId = 0;
    }

    private async Task RejectOutdatedSelectionAsync()
    {
        Send("toast", new { message = L("download.recentlyUpdated") });
        if (_catalogReviewChanges.Count > 0 && !CatalogBusy && !_catalogMerging &&
            _review is { NeedsRefresh: false, Error: null })
            await ApplyCatalogToReviewAsync();
    }

    private async Task RunDownloadAsync(CourseBatchDownload job, bool open)
    {
        CancellationToken token = _identity.Token;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        _downloadCancellation = cancellation;
        _downloadResult = null;
        UiMessage title = _downloadTitle ?? L("download.materials");
        var cookies = _cookies.ToArray();
        long? reviewId = _downloadReviewId;
        _diagnosticLog?.Record(DiagnosticEvent.Download, DiagnosticState.Started, reviewId);
        Send("download", new { status = "running", title, open });
        var progress = new Progress<BatchDownloadProgress>(info =>
        {
            if (Current(token) && ReferenceEquals(job, _download) && ReferenceEquals(_downloadCancellation, cancellation) &&
                !cancellation.IsCancellationRequested)
                Send("downloadProgress", new { stage = info.Stage.ToString(), info.Completed, info.Total, info.CurrentItem });
        });
        try
        {
            var result = await Task.Run(() => job.RunAsync(cookies, progress, cancellation.Token));
            _diagnosticLog?.Record(DiagnosticEvent.Download, result.NeedsLogin ? DiagnosticState.SignInRequired :
                result.Cancelled ? DiagnosticState.Cancelled : result.CanRetry || result.Failures.Count > 0 ? DiagnosticState.Incomplete : DiagnosticState.Completed,
                reviewId, saved: result.SavedCount, remaining: result.RemainingFiles, failures: result.Failures.Count, skipped: result.SkippedActivities);
            _diagnosticLog?.RecordBatchErrors(DiagnosticEvent.Download, reviewId, result.Failures.Select(failure => failure.Error));
            if (!Current(token) || !ReferenceEquals(job, _download))
                return;
            // Only actual successful saves can become local preview sources. Do not reuse the
            // version baseline for ad-hoc destinations or mark a preview cache as downloaded.
            var library = _library;
            bool located = await Task.Run(() => library.RecordTemporaryDownloads(result.TemporaryDestinationFiles), token);
            if (!Current(token) || !ReferenceEquals(job, _download))
                return;
            _downloadResult = result;
            if (result.NeedsLogin)
                RequireSession();
            Send("download", new
            {
                title,
                status = result.NeedsLogin ? "signin" : result.Cancelled ? "cancelled" : result.CanRetry || result.Failures.Count > 0 ? "incomplete" : "complete",
                result.SavedCount, result.RemainingFiles, result.SkippedActivities, result.CanRetry, result.ArchivePending,
                result.LibrarySkippedCount, result.LibraryUnchangedCount, result.LibraryUpdatedCount, result.LibraryBackups, result.LibraryDirectories,
                archiveName = result.ArchivePath is { } archive ? Path.GetFileName(archive) : null,
                destination = result.OutputDirectory,
                failures = result.Failures.Select(FailureDetails),
                scanFailures = result.ScanFailures.Select(FailureDetails),
                classificationReviews = result.ClassificationReviews.Select(file => new
                {
                    file.Item, file.FileName, reason = ClassificationReason(file.Reason)
                })
            });
            if (!located)
                Send("toast", new { message = L("download.temporaryPathNotRecorded") });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            _diagnosticLog?.Record(DiagnosticEvent.Download, DiagnosticState.Failed, reviewId, error: DiagnosticLog.Classify(ex));
            if (Current(token) && ReferenceEquals(job, _download))
            {
                _download = null;
                Send("download", new { title, status = "error" });
            }
        }
        finally
        {
            _downloadCancellation = null;
            if (_closeAfterDownload && !_closing)
                Close();
        }
    }

    private Task CancelDownloadAsync()
    {
        if (_downloadCancellation is { IsCancellationRequested: false } cancel)
        {
            cancel.Cancel();
            Send("downloadCancelling");
        }
        return Task.CompletedTask;
    }

    private Task RetryDownloadAsync() => _sessionReady && !_refreshing && _downloadCancellation is null &&
        _downloadResult is { CanRetry: true } && _download is { } job ? RunDownloadAsync(job, open: false) : Task.CompletedTask;

    private Task OpenDownloadLocationAsync()
    {
        if (_downloadResult is { SavedCount: > 0 } result)
        {
            string? directory = result.ArchivePath is { } zip ? Path.GetDirectoryName(zip) :
                Directory.Exists(result.OutputDirectory) ? result.OutputDirectory : result.LibraryDirectories.FirstOrDefault(Directory.Exists);
            if (directory is null || !Directory.Exists(directory) || !TryOpen(directory))
                Send("toast", new { message = L("download.openLocationFailed") });
        }
        return Task.CompletedTask;
    }

    private static object FailureDetails(BatchDownloadFailure failure) => new
    {
        failure.Item,
        reason = failure.Error switch
        {
            BatchDownloadError.LoginRequired => L("session.expired"),
            BatchDownloadError.PermissionDenied => L("download.permissionDenied"),
            BatchDownloadError.SaveFailed => L("download.writeFailed"),
            BatchDownloadError.ArchiveFailed => L("download.archiveFailed"),
            BatchDownloadError.ReadFailed => L("download.readFailed"),
            BatchDownloadError.LocalConflict => L("download.localConflict"),
            BatchDownloadError.RemoteChanged => L("download.remoteChanged"),
            BatchDownloadError.LibraryRecordFailed => L("download.recordFailed"),
            _ => L("download.invalidResponse")
        }
    };
}

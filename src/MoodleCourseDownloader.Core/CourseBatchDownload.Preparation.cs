using System.Security.Cryptography;
using System.Text;
using ActivityMetadata = MoodleCourseDownloader.Core.CourseReviewCache.ActivityMetadata;

namespace MoodleCourseDownloader.Core;

public sealed record BatchDownloadPreviewItem(int Id, string Course, string Section, string? SourceFolder,
    string Activity, string FileName, CourseMaterialAssessment Assessment)
{
    public string SelectionKey { get; init; } = "";
    public bool PendingMetadata { get; init; }
    public long CourseId { get; init; }
    public long ActivityId { get; init; }
    public long? ActivityRevision { get; init; }
    public MoodleFolderFile? FolderMember { get; init; }
    public CourseZipState? ZipState { get; init; }
    public bool ZipOriginalOnly { get; init; }
    public string? ZipMessage { get; init; }
    public UiMessage? ZipDisplayMessage { get; init; }
    public CourseZipMember? ZipMember { get; init; }
}

public sealed record BatchDownloadPreview(IReadOnlyList<BatchDownloadPreviewItem> Files,
    IReadOnlyList<BatchDownloadFailure> Failures, int SkippedActivities)
{
    public bool NeedsLogin => Failures.Any(failure => failure.Error == BatchDownloadError.LoginRequired);
    public IReadOnlyList<BatchDownloadPreviewItem> ProvisionalFiles { get; init; } = [];
    public bool MissingDirectory { get; init; }
}

public sealed record BatchDownloadSelection(int Id, CourseMaterialCategory Category, bool ManuallyClassified = false)
{
    // The deterministic classifier and the legacy dialog still use the built-in enum.
    public string? CustomCategoryName { get; init; }
    public bool PrefixDownloadWeek { get; init; }
    public string CategoryName => CustomCategoryName ?? Category.ToString();
}

public sealed partial class CourseBatchDownload
{
    private const int ConcurrentMetadataRequests = 4;
    private int _nextFileId;
    private FileJob[]? _confirmedFiles;
    private IReadOnlyList<BatchDownloadFailure> _confirmedScanFailures = [];

    public Task<BatchDownloadPreview> PrepareAsync(IReadOnlyList<MoodleCookie> cookies,
        IProgress<BatchDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cookies);
        return PrepareCoreAsync(cookies, null, progress, cancellationToken);
    }

    public Task<BatchDownloadPreview> PrepareWithCacheAsync(CourseReviewCache cache,
        IProgress<BatchDownloadProgress>? progress = null, CancellationToken cancellationToken = default,
        IProgress<BatchDownloadPreview>? partial = null)
    {
        ArgumentNullException.ThrowIfNull(cache);
        return PrepareCoreAsync([], cache, progress, cancellationToken, partial: partial);
    }

    public Task<BatchDownloadPreview> PrepareCachedAsync(CourseReviewCache cache, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cache);
        return PrepareCoreAsync([], cache, null, cancellationToken, cachedOnly: true);
    }

    private async Task<BatchDownloadPreview> PrepareCoreAsync(IReadOnlyList<MoodleCookie> cookies,
        CourseReviewCache? cache, IProgress<BatchDownloadProgress>? progress, CancellationToken token, bool cachedOnly = false,
        IProgress<BatchDownloadPreview>? partial = null)
    {
        BeginWork();
        // Build snapshots on the scan owner, not on a timer reading mutable activities.
        // Publish the first result promptly; coalesce bursts to the workspace's paint cadence.
        bool dirty = false;
        long nextPaint = 0;
        Task? paintDelay = null;
        void FlushPartial()
        {
            if (!dirty || partial is null) return;
            partial.Report(Preview(cache, provisional: true));
            dirty = false;
            nextPaint = Environment.TickCount64 + 125;
            paintDelay = null;
        }
        void Changed()
        {
            dirty = partial is not null;
            if (Environment.TickCount64 >= nextPaint) FlushPartial();
        }
        async Task<T> AwaitRead<T>(Task<T> read)
        {
            // A stalled next request must not hide the last completed batch.
            if (dirty && !read.IsCompleted)
            {
                paintDelay ??= Task.Delay((int)Math.Max(0, nextPaint - Environment.TickCount64));
                if (await Task.WhenAny(read, paintDelay).ConfigureAwait(false) == paintDelay) FlushPartial();
            }
            return await read.ConfigureAwait(false);
        }
        try
        {
            if (_confirmedFiles is not null)
                throw new InvalidOperationException("This batch has already been confirmed.");
            token.ThrowIfCancellationRequested();
            var pendingCourses = new List<CourseJob>();
            foreach (CourseJob course in _courses.Where(course => course.Activities is null))
            {
                token.ThrowIfCancellationRequested();
                if ((course.Request.Sections ?? cache?.FindDirectory(course.Request.Id)) is { } knownSections)
                    AddActivities(course, knownSections);
                else
                    pendingCourses.Add(course);
            }
            for (int index = 0; !cachedOnly && index < pendingCourses.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                CourseJob course = pendingCourses[index];
                progress?.Report(new(BatchDownloadStage.ReadingCourses, index, pendingCourses.Count, course.Request.Name));
                var result = await AwaitRead(cache is null ? _client.GetCourseDirectoryAsync(course.Request.Id, cookies, token)
                    : cache.GetDirectoryAsync(course.Request.Id, token)).ConfigureAwait(false);
                if (result is { Status: ProbeStatus.Success, Sections: { } sections })
                    AddActivities(course, sections);
                else
                {
                    course.Failure = new(course.Request.Name, FromProbe(result.Status));
                    if (result.Status == ProbeStatus.AuthenticationRequired)
                        return Preview();
                }
                Changed();
            }

            var pending = Activities().Where(activity => activity.Files is null).Select(activity =>
                (Activity: activity, Known: cache?.FindMetadata(activity.Course.Request.Id, activity.Item))).ToArray();
            if (cachedOnly)
            {
                foreach (var entry in pending)
                {
                    token.ThrowIfCancellationRequested();
                    if (entry.Known is { } detail)
                        ReadScanResult(entry.Activity, detail, cache);
                }
                return Preview(cache, provisional: true);
            }
            int missing = pending.Count(entry => entry.Known is null);
            int checkedCount = 0;
            foreach (var group in pending.Chunk(ConcurrentMetadataRequests))
            {
                token.ThrowIfCancellationRequested();
                int requested = group.Count(entry => entry.Known is null);
                if (requested > 0)
                    progress?.Report(new(BatchDownloadStage.ReadingFiles, checkedCount, missing,
                        group.First(entry => entry.Known is null).Activity.Item.Name));
                ActivityMetadata[] results = await AwaitRead(Task.WhenAll(group.Select(entry => entry.Known is { } known
                    ? Task.FromResult(known)
                    : cache is null ? CourseReviewCache.ReadMetadataAsync(_client, entry.Activity.Item, cookies, token)
                    : cache.GetMetadataAsync(entry.Activity.Course.Request.Id, entry.Activity.Item, token))))
                    .ConfigureAwait(false);
                for (int index = 0; index < group.Length; index++)
                    ReadScanResult(group[index].Activity, results[index], cache);
                checkedCount += requested;
                Changed();
                if (results.Any(result => result.Status == ProbeStatus.AuthenticationRequired))
                    break;
            }
            return Preview();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            FlushPartial();
            throw;
        }
        finally { Volatile.Write(ref _running, 0); }
    }

    public void Confirm(IReadOnlyList<BatchDownloadSelection> selection) =>
        Confirm(selection, Destination);

    public void Confirm(IReadOnlyList<BatchDownloadSelection> selection, string destination)
        => ConfirmCore(selection, destination, null, null, null);

    public void ConfirmLibrary(IReadOnlyList<BatchDownloadSelection> selection, string destination,
        IReadOnlyDictionary<int, CourseLibraryTransferPlan> plans, Func<CourseLibraryFileRecord, bool> recordSaved)
    {
        ArgumentNullException.ThrowIfNull(plans);
        ArgumentNullException.ThrowIfNull(recordSaved);
        if (_termFolder is not null)
            throw new InvalidOperationException("Semester archives use their own destination.");
        ConfirmCore(selection, destination, plans, recordSaved, null);
    }

    public void ConfirmLibrary(IReadOnlyList<BatchDownloadSelection> selection, string destination,
        IReadOnlyDictionary<int, CourseLibraryTransferPlan> plans, CourseLibraryState library, CourseLibrarySnapshot reviewed)
    {
        ArgumentNullException.ThrowIfNull(plans);
        ArgumentNullException.ThrowIfNull(library);
        ArgumentNullException.ThrowIfNull(reviewed);
        if (_termFolder is not null)
            throw new InvalidOperationException("Semester archives use their own destination.");
        ConfirmCore(selection, destination, plans, library.RecordFile, library.Shared ? (library, reviewed) : null);
    }

    private void ConfirmCore(IReadOnlyList<BatchDownloadSelection> selection, string destination,
        IReadOnlyDictionary<int, CourseLibraryTransferPlan>? plans, Func<CourseLibraryFileRecord, bool>? recordSaved,
        (CourseLibraryState Library, CourseLibrarySnapshot Reviewed)? shared)
    {
        ArgumentNullException.ThrowIfNull(selection);
        BeginWork();
        try
        {
            if (_confirmedFiles is not null)
                throw new InvalidOperationException("This batch has already been confirmed.");
            BatchDownloadPreview preview = Preview();
            if (preview.NeedsLogin)
                throw new InvalidOperationException("Refresh the Moodle session before confirming the list.");
            var choices = new Dictionary<int, BatchDownloadSelection>();
            var available = preview.Files.Select(file => file.Id).ToHashSet();
            foreach (BatchDownloadSelection item in selection)
            {
                if (!available.Contains(item.Id) || !Enum.IsDefined(item.Category) || !choices.TryAdd(item.Id, item) ||
                    item.CustomCategoryName is { } name && (!item.ManuallyClassified || !CourseLibraryPaths.IsValidCategoryName(name)))
                    throw new ArgumentException("Invalid or duplicate download selection.", nameof(selection));
            }
            if (choices.Count == 0)
                throw new ArgumentException("Select at least one file.", nameof(selection));

            _destination = Path.GetFullPath(destination);
            if (plans is not null && plans.Keys.Any(id => !choices.ContainsKey(id)))
                throw new ArgumentException("Invalid library selection.", nameof(plans));
            var confirmed = PreparedFiles().Where(file => choices.ContainsKey(file.Preview.Id))
                .Select(file => new FileJob(file, choices[file.Preview.Id])
                {
                    Library = plans?.GetValueOrDefault(file.Preview.Id)
                }).ToArray();
            if (confirmed.Any(file => file.Library is { } plan && !plan.IsValidFor(file.Source.Preview)))
                throw new ArgumentException("Invalid library target.", nameof(plans));
            if (shared is null && confirmed.Any(file => file.Library?.Mode is CourseLibraryTransferMode.AgentNewCopy or CourseLibraryTransferMode.AgentMissing))
                throw new ArgumentException("Agent downloads require a shared library.", nameof(plans));
            _recordLibraryFile = recordSaved;
            _sharedLibrary = shared;
            _confirmedFiles = confirmed;
            _confirmedScanFailures = preview.Failures;
        }
        finally { Volatile.Write(ref _running, 0); }
    }

    private void BeginWork()
    {
        if (Interlocked.Exchange(ref _running, 1) != 0)
            throw new InvalidOperationException("This batch is already running.");
    }

    private static void AddActivities(CourseJob course, IReadOnlyList<MoodleCourseSection> sections)
    {
        var ids = new HashSet<long>();
        var activities = new List<SourceActivity>();
        foreach (MoodleCourseSection section in sections)
        {
            foreach (MoodleCourseItem item in section.Items)
            {
                if (course.Request.SelectedIds is { } selection && !selection.Contains(item.Id) || !ids.Add(item.Id))
                    continue;
                if (item.CanBatchDownload)
                    activities.Add(new(course, section.Name, item));
                else
                    course.SkippedActivities++;
            }
        }
        course.Activities = activities;
        course.Failure = null;
    }

    private void ReadScanResult(SourceActivity activity, ActivityMetadata scan, CourseReviewCache? cache)
    {
        if (scan.Status != ProbeStatus.Success)
        {
            activity.Failure = new($"{activity.Course.Request.Name} / {activity.SectionName} / {activity.Item.Name}",
                FromProbe(scan.Status));
            return;
        }

        activity.Files = scan.FolderFiles is { } files
            ? files.Select(file => PrepareFile(activity, file.FileName, file, cache)).ToArray()
            : [PrepareFile(activity, scan.FileName ?? activity.Item.Name, null, cache)];
        activity.Failure = null;
    }

    private PreparedFile PrepareFile(SourceActivity activity, string fileName, MoodleFolderFile? folderFile, CourseReviewCache? cache)
    {
        string? folder = folderFile is null ? null : string.Join(" / ", folderFile.Subfolders.Prepend(activity.Item.Name));
        var assessment = Assess(activity, fileName, folderFile?.Subfolders, cache);
        string key = SelectionKey(activity);
        if (folderFile is not null)
            key += ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folderFile.Url.PathAndQuery)));
        bool zip = CourseZipArchive.IsZip(fileName);
        var unsupported = zip ? CourseZipArchive.UnsupportedName(fileName) : null;
        var preview = new BatchDownloadPreviewItem(++_nextFileId, activity.Course.Request.Name, activity.SectionName,
            folder, activity.Item.Name, fileName, assessment)
        {
            SelectionKey = key, CourseId = activity.Course.Request.Id, ActivityId = activity.Item.Id,
            ActivityRevision = activity.Item.ContentRevision, FolderMember = folderFile,
            ZipState = zip ? unsupported is null ? CourseZipState.Available : CourseZipState.Unavailable : null,
            ZipMessage = unsupported is null ? null : UiStrings.Render(unsupported),
            ZipDisplayMessage = unsupported, ZipOriginalOnly = unsupported is not null
        };
        var prepared = new PreparedFile(preview, activity, folderFile);
        if (preview.ZipState == CourseZipState.Available && cache?.ZipReviews.Find(preview) is { } snapshot)
            RestoreZip(prepared, snapshot);
        return prepared;
    }

    private static CourseMaterialAssessment Assess(SourceActivity activity, string? fileName, IReadOnlyList<string>? subfolders,
        CourseReviewCache? cache) => cache?.Assess(activity.Course.Request.Id, activity.Course.Request.Name, activity.SectionName,
            activity.Item, fileName, subfolders) ?? CourseMaterialClassifier.Assess(activity.Course.Request.Name, activity.Item,
            activity.SectionName, fileName, subfolders);

    private static string SelectionKey(SourceActivity activity) =>
        FormattableString.Invariant($"{activity.Course.Request.Id}:{activity.Item.Id}");

    private IEnumerable<SourceActivity> Activities() => _courses.SelectMany(course => course.Activities ?? []);

    private IEnumerable<PreparedFile> BasePreparedFiles() => Activities().SelectMany(activity => activity.Files ?? []);

    private IEnumerable<PreparedFile> PreparedFiles() => BasePreparedFiles().SelectMany(WithZipMembers);

    private BatchDownloadPreview Preview(CourseReviewCache? cache = null, bool provisional = false) =>
        new(Array.AsReadOnly(PreparedFiles().Select(file => file.Preview).ToArray()),
        Array.AsReadOnly(_courses.Select(course => course.Failure).Concat(Activities().Select(activity => activity.Failure))
            .OfType<BatchDownloadFailure>().ToArray()), _courses.Sum(course => course.SkippedActivities))
        {
            MissingDirectory = provisional && _courses.Any(course => course.Activities is null),
            ProvisionalFiles = provisional ? Activities().Where(activity => activity.Files is null).Select((activity, index) =>
                new BatchDownloadPreviewItem(-1 - index, activity.Course.Request.Name, activity.SectionName,
                    activity.Item.IsFolder ? activity.Item.Name : null, activity.Item.Name, activity.Item.Name,
                    Assess(activity, null, null, cache))
                {
                    SelectionKey = SelectionKey(activity), PendingMetadata = true, CourseId = activity.Course.Request.Id,
                    ActivityId = activity.Item.Id, ActivityRevision = activity.Item.ContentRevision
                }).ToArray() : []
        };

    private sealed record PreparedFile(BatchDownloadPreviewItem Preview, SourceActivity Activity, MoodleFolderFile? FolderFile)
    {
        internal CourseZipSnapshot? ZipSnapshot { get; init; }
    }

    private sealed class SourceActivity(CourseJob course, string sectionName, MoodleCourseItem item)
    {
        internal CourseJob Course { get; } = course;
        internal string SectionName { get; } = sectionName;
        internal MoodleCourseItem Item { get; } = item;
        internal PreparedFile[]? Files { get; set; }
        internal BatchDownloadFailure? Failure { get; set; }
    }
}

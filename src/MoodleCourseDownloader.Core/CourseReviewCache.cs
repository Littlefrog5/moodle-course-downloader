using System.Collections.Concurrent;

namespace MoodleCourseDownloader.Core;

// One workspace identity owns these successful directory, metadata, and classification reads.
public sealed class CourseReviewCache(MoodleClient client, IReadOnlyList<MoodleCookie> cookies, bool headOnly = false)
{
    private MoodleCookie[] _cookies = cookies.ToArray();
    private readonly SuccessfulReads<long, MoodleDirectoryResult> _directories = new();
    private readonly SuccessfulReads<MetadataKey, ActivityMetadata> _metadata = new();
    private readonly ConcurrentDictionary<(long Course, AssessmentKey Key), CourseMaterialAssessment> _assessments = new();
    internal CourseZipReviewCache ZipReviews { get; } = new();

    public IReadOnlyList<MoodleCourseSection>? FindDirectory(long courseId) => _directories.Find(courseId)?.Sections;

    public void UpdateCookies(IReadOnlyList<MoodleCookie> value) => Volatile.Write(ref _cookies, value.ToArray());

    public Task<MoodleDirectoryResult> GetDirectoryAsync(long courseId, CancellationToken token, bool revalidate = false) =>
        _directories.GetAsync(courseId, () => client.GetCourseDirectoryAsync(courseId, Volatile.Read(ref _cookies), token),
            (old, fresh) => fresh switch
            {
                { Status: ProbeStatus.Success, Sections: { } sections } => Reconcile(courseId, old, fresh, sections),
                { Status: ProbeStatus.PermissionDenied } => Reconcile(courseId, old, null, []),
                _ => old // Never replace useful data on a network or response failure.
            }, token, revalidate);

    private MoodleDirectoryResult? Reconcile(long courseId, MoodleDirectoryResult? old, MoodleDirectoryResult? fresh,
        IReadOnlyList<MoodleCourseSection> sections)
    {
        if (old?.Sections is not { } prior)
            return fresh;
        if (fresh is not null && prior.Count == sections.Count && prior.Zip(sections).All(pair =>
            pair.First.Name == pair.Second.Name && pair.First.Items.SequenceEqual(pair.Second.Items)))
            return old;

        var retained = sections.SelectMany(section => section.Items).Select(item => MetadataKey.For(courseId, item)).ToHashSet();
        foreach (var item in prior.SelectMany(section => section.Items))
        {
            var key = MetadataKey.For(courseId, item);
            if (!retained.Contains(key))
                _metadata.Remove(key);
        }
        foreach (var key in _assessments.Keys.Where(key => key.Course == courseId))
            _assessments.TryRemove(key, out _);
        ZipReviews.Retain(courseId, sections);
        return fresh;
    }

    public async Task<MoodleCourseFileResult> PreviewFileAsync(long courseId, long activityId, CancellationToken token, bool allowOffice = false)
    {
        var item = FindDirectory(courseId)?.SelectMany(section => section.Items).FirstOrDefault(item => item.Id == activityId && item.IsFile);
        var result = await client.PreviewCourseFileAsync(activityId, Volatile.Read(ref _cookies), token, allowOffice).ConfigureAwait(false);
        if (!token.IsCancellationRequested && item is not null && result is { Status: ProbeStatus.Success, FileName: not null })
            _metadata.Add(MetadataKey.For(courseId, item), new(ProbeStatus.Success, FileName: result.FileName));
        return result;
    }

    internal ActivityMetadata? FindMetadata(long courseId, MoodleCourseItem item) =>
        _metadata.Find(MetadataKey.For(courseId, item));

    internal Task<ActivityMetadata> GetMetadataAsync(long courseId, MoodleCourseItem item, CancellationToken token, bool revalidate = false) =>
        _metadata.GetAsync(MetadataKey.For(courseId, item),
            () => ReadMetadataAsync(client, item, Volatile.Read(ref _cookies), token, headOnly),
            (old, fresh) => fresh.Status == ProbeStatus.Success ? fresh : old, token, revalidate);

    internal CourseMaterialAssessment Assess(long courseId, string courseName, string section, MoodleCourseItem item,
        string? fileName, IReadOnlyList<string>? folders) =>
        _assessments.GetOrAdd((courseId, new(item.Id, courseName, section, item.Name, item.Module, fileName,
                folders is { Count: > 0 } ? string.Join('\u001f', folders) : "")),
            _ => CourseMaterialClassifier.Assess(courseName, item, section, fileName, folders));

    // No network access here. Expanding an activity page can have Moodle-side effects, so missing details stay provisional.
    public void WarmAssessments(long id, string courseName, CancellationToken token)
    {
        foreach (var section in FindDirectory(id) ?? [])
        foreach (var item in section.Items.Where(item => item.CanBatchDownload))
        {
            token.ThrowIfCancellationRequested();
            var detail = FindMetadata(id, item);
            if (detail?.FolderFiles is { } members)
                foreach (var file in members)
                    _ = Assess(id, courseName, section.Name, item, file.FileName, file.Subfolders);
            else
                _ = Assess(id, courseName, section.Name, item, detail?.FileName, null);
        }
    }

    public void Restore(CourseCatalogSnapshot snapshot)
    {
        foreach (var catalog in snapshot.Catalogs)
        {
            _directories.Add(catalog.CourseId, new(ProbeStatus.Success, catalog.Sections));
            var items = catalog.Sections.SelectMany(section => section.Items).ToDictionary(item => item.Id);
            foreach (var detail in catalog.Details)
                _metadata.Add(MetadataKey.For(catalog.CourseId, items[detail.ActivityId]),
                    new(ProbeStatus.Success, detail.FileName, detail.FolderFiles));
            // CST301 naming rules changed; keep offline metadata and recompute its classifications when needed.
            foreach (var entry in catalog.Assessments.Where(entry => !CourseMaterialClassifier.IsCst301Course(entry.Course)))
                _assessments.TryAdd((catalog.CourseId, new(entry.ActivityId, entry.Course, entry.Section, entry.Activity,
                    entry.Module, entry.FileName, entry.FolderPath)), entry.Assessment);
        }
    }

    public CourseCatalogSnapshot Capture(IReadOnlyList<CourseSample> courses,
        IReadOnlyDictionary<string, CourseMaterialCategory> overrides)
    {
        var catalogs = new List<CachedCourseCatalog>();
        var assessments = _assessments.ToArray().ToLookup(pair => pair.Key.Course);
        foreach (var course in courses)
        {
            if (FindDirectory(course.Id) is not { } sections)
                continue;
            var cleanSections = sections.Select(section => new MoodleCourseSection(section.Name, section.Items
                .Where(item => item.Module.Length is > 0 and <= 64 && item.Module.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
                .Select(CourseCatalogStore.ForStorage).ToArray())).ToArray();
            var items = cleanSections.SelectMany(section => section.Items).ToDictionary(item => item.Id);
            var details = items.Values.Where(item => item.CanBatchDownload).Select(item =>
                (item.Id, Value: FindMetadata(course.Id, item))).Where(pair => pair.Value is not null)
                .Select(pair => new CachedActivityDetails(pair.Id, pair.Value!.FileName, pair.Value.FolderFiles)).ToArray();
            var savedAssessments = assessments[course.Id].Where(pair => items.ContainsKey(pair.Key.Key.ActivityId)).Select(pair =>
            {
                var key = pair.Key.Key;
                return new CachedMaterialAssessment(key.ActivityId, key.Course, key.Section, key.Activity, key.Module,
                    key.FileName, key.FolderPath, pair.Value);
            }).ToArray();
            catalogs.Add(new(course.Id, cleanSections, details, savedAssessments));
        }
        return new(courses, catalogs, overrides);
    }

    public void Forget(long courseId)
    {
        var items = FindDirectory(courseId)?.SelectMany(section => section.Items).ToArray() ?? [];
        _directories.Remove(courseId);
        ZipReviews.Retain(courseId, []);
        foreach (var item in items)
            _metadata.Remove(MetadataKey.For(courseId, item));
        foreach (var key in _assessments.Keys.Where(key => key.Course == courseId))
            _assessments.TryRemove(key, out _);
    }

    public void InvalidateDetails(long courseId, IReadOnlySet<long>? selectedIds)
    {
        foreach (var section in FindDirectory(courseId) ?? [])
            foreach (var item in section.Items.Where(item => item.CanBatchDownload && (selectedIds?.Contains(item.Id) ?? true)))
                _metadata.Remove(MetadataKey.For(courseId, item));
    }

    internal static async Task<ActivityMetadata> ReadMetadataAsync(MoodleClient client, MoodleCourseItem item,
        IReadOnlyList<MoodleCookie> cookies, CancellationToken token, bool headOnly = false)
    {
        if (item.IsFolder)
        {
            var result = await client.GetCourseFolderAsync(item.Id, cookies, token).ConfigureAwait(false);
            return new(result.Status, FolderFiles: result.Files);
        }

        var resource = await client.GetCourseFileMetadataAsync(item.Id, cookies, token, headOnly).ConfigureAwait(false);
        return new(resource.Status, FileName: resource.FileName);
    }

    internal sealed record ActivityMetadata(ProbeStatus Status, string? FileName = null, IReadOnlyList<MoodleFolderFile>? FolderFiles = null);

    private readonly record struct MetadataKey(long CourseId, long ActivityId, string Name, string Module, long? Revision)
    {
        internal static MetadataKey For(long course, MoodleCourseItem item) => new(course, item.Id, item.Name, item.Module, item.ContentRevision);
    }

    private readonly record struct AssessmentKey(long ActivityId, string Course, string Section, string Activity,
        string Module, string? FileName, string FolderPath);

    private sealed class SuccessfulReads<TKey, TValue> where TKey : notnull where TValue : class
    {
        private readonly ConcurrentDictionary<TKey, Entry> _entries = new();

        internal TValue? Find(TKey key) => _entries.TryGetValue(key, out var entry) ? entry.Get() : null;

        internal void Add(TKey key, TValue value)
        {
            var entry = _entries.GetOrAdd(key, static _ => new());
            lock (entry) entry.Value ??= value;
        }

        internal void Remove(TKey key) => _entries.TryRemove(key, out _);

        internal async Task<TValue> GetAsync(TKey key, Func<Task<TValue>> read, Func<TValue?, TValue, TValue?> cache,
            CancellationToken token, bool revalidate)
        {
            for (;;)
            {
                token.ThrowIfCancellationRequested();
                var entry = _entries.GetOrAdd(key, static _ => new());
                TaskCompletionSource<TValue>? owner = null;
                Task<TValue> pending;
                lock (entry)
                {
                    if (!revalidate && entry.Value is { } loaded)
                        return loaded;
                    if (entry.Pending is null)
                        entry.Pending = owner = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    pending = entry.Pending.Task;
                }
                if (owner is not null)
                    _ = CompleteAsync(entry, owner, read, cache, token);
                try { return await pending.WaitAsync(token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (owner is null && !token.IsCancellationRequested) { }
            }
        }

        private static async Task CompleteAsync(Entry entry, TaskCompletionSource<TValue> completion, Func<Task<TValue>> read,
            Func<TValue?, TValue, TValue?> cache, CancellationToken token)
        {
            try
            {
                var result = await read().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                lock (entry)
                {
                    entry.Value = cache(entry.Value, result);
                    entry.Pending = null;
                    completion.TrySetResult(result);
                }
            }
            catch (Exception ex)
            {
                lock (entry)
                {
                    entry.Pending = null;
                    if (ex is OperationCanceledException)
                        completion.TrySetCanceled(token);
                    else
                        completion.TrySetException(ex);
                }
            }
        }

        private sealed class Entry
        {
            internal TValue? Value;
            internal TaskCompletionSource<TValue>? Pending;
            internal TValue? Get() { lock (this) return Value; }
        }
    }
}

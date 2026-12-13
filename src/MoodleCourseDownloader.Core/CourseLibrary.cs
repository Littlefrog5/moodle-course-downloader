using System.Collections.ObjectModel;
using System.Globalization;
using System.Security;

namespace MoodleCourseDownloader.Core;

public sealed record CourseLibraryCategory(string Id, string Name, string? Directory = null);

public sealed record CourseLibraryCourse(
    long CourseId,
    string? RootDirectory,
    IReadOnlyList<CourseLibraryCategory> Categories)
{
    public bool PrefixDownloadWeek { get; init; }
}

public sealed record CourseLibraryFileRecord(
    string Key,
    string Directory,
    string Path,
    MoodleFileVersion? Version,
    string? Sha256);

public sealed partial record CourseLibrarySnapshot(
    IReadOnlyList<CourseLibraryCourse> Courses,
    IReadOnlyDictionary<string, string> Overrides,
    IReadOnlyList<CourseLibraryFileRecord> Files)
{
    internal const int MaxCourses = 5_000;
    internal const int MaxCategoriesPerCourse = 128;
    internal const int MaxOverrides = 100_000;
    internal const int MaxFiles = 150_000;
    internal const int MaxKeyLength = 2_048;
    internal const int MaxPathLength = 32_767;
    internal const int MaxVersionTextLength = 4_096;

    // Optional since format 1. Never used as a version or as a download destination.
    public IReadOnlyList<CourseDownloadedPath> TemporaryDownloads { get; init; } = [];
    // Optional for old account-scoped encrypted snapshots. Each dismissal is tied to an exact activity list.
    public IReadOnlyDictionary<long, string> ActivityNoticeDismissals { get; init; } =
        new ReadOnlyDictionary<long, string>(new Dictionary<long, string>());

    private static readonly IReadOnlyList<CourseLibraryCategory> BuiltinCategories =
        Array.AsReadOnly(Enum.GetValues<CourseMaterialCategory>()
            .Select(category => new CourseLibraryCategory(category.ToString(), category.ToString()))
            .ToArray());

    public static CourseLibrarySnapshot Empty { get; } = new(
        Array.AsReadOnly(Array.Empty<CourseLibraryCourse>()),
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal)),
        Array.AsReadOnly(Array.Empty<CourseLibraryFileRecord>()));

    public CourseLibraryCourse GetCourse(long courseId) =>
        Courses?.FirstOrDefault(course => course is not null && course.CourseId == courseId)
        ?? new CourseLibraryCourse(courseId, null, BuiltinCategories);

    public CourseLibraryCategory? FindCategory(long courseId, string id)
    {
        if (id is null)
            return null;

        return GetCourse(courseId).Categories?.FirstOrDefault(category =>
            category is not null && string.Equals(category.Id, id, StringComparison.Ordinal));
    }

    public string CategoryId(string key, long courseId, CourseMaterialCategory automatic)
    {
        string fallback = Enum.IsDefined(automatic) ? automatic.ToString() : CourseMaterialCategory.Others.ToString();
        if (string.IsNullOrEmpty(key) || courseId <= 0 || Overrides is null)
            return fallback;

        string compositeKey = CourseLibraryState.MakeOverrideKey(key, courseId);
        return Overrides.TryGetValue(compositeKey, out string? id) && FindCategory(courseId, id) is not null
            ? id
            : fallback;
    }

    public string? ResolveDirectory(long courseId, string id)
    {
        var course = GetCourse(courseId);
        var category = course.Categories?.FirstOrDefault(category => category is not null && category.Id == id);
        return category is null ? null : ResolveDirectory(course, category);
    }

    internal static string? ResolveDirectory(CourseLibraryCourse course, CourseLibraryCategory category)
    {
        if (category.Directory is not null)
        {
            try { return CourseLibraryPaths.NormalizeDirectory(category.Directory); }
            catch (Exception ex) when (CourseLibraryPaths.IsPathError(ex)) { return null; }
        }

        if (course.RootDirectory is null || !CourseLibraryPaths.IsValidCategoryName(category.Name))
            return null;

        try
        {
            string root = CourseLibraryPaths.NormalizeDirectory(course.RootDirectory);
            string resolved = CourseLibraryPaths.NormalizeDirectory(Path.Combine(root, category.Name));
            return CourseLibraryPaths.IsDirectChildDirectory(resolved, root) ? resolved : null;
        }
        catch (Exception ex) when (CourseLibraryPaths.IsPathError(ex)) { return null; }
    }

    public CourseLibraryFileRecord? FindFile(string key, string directory)
    {
        if (key is null || directory is null || Files is null)
            return null;

        string normalizedDirectory;
        try { normalizedDirectory = CourseLibraryPaths.NormalizeDirectory(directory); }
        catch (Exception ex) when (CourseLibraryPaths.IsPathError(ex)) { return null; }

        if (Files is FrozenFiles frozen && frozen.Count >= 64)
            return frozen.ByIdentity.Value.GetValueOrDefault(new(key, normalizedDirectory));
        return Files.FirstOrDefault(file => file is not null &&
            string.Equals(file.Key, key, StringComparison.Ordinal) &&
            string.Equals(file.Directory, normalizedDirectory, StringComparison.OrdinalIgnoreCase));
    }

    // Bind the lazy index to a private immutable copy, never to a record that can be
    // cloned with a different Files collection or constructed over a mutable list.
    private sealed class FrozenFiles(CourseLibraryFileRecord[] entries) : ReadOnlyCollection<CourseLibraryFileRecord>(entries)
    {
        internal readonly Lazy<Dictionary<FileIdentity, CourseLibraryFileRecord>> ByIdentity =
            new(() => entries.ToDictionary(f => new FileIdentity(f.Key, f.Directory), FileIdentityComparer.Instance));
    }

    internal IReadOnlyDictionary<FileIdentity, CourseLibraryFileRecord> InspectionIndex() =>
        Files is FrozenFiles frozen ? frozen.ByIdentity.Value :
            Files.ToDictionary(f => new FileIdentity(f.Key, f.Directory), FileIdentityComparer.Instance);

    internal static IReadOnlyList<CourseLibraryCategory> CreateBuiltinCategories() => BuiltinCategories;

    internal static CourseLibrarySnapshot Freeze(CourseLibrarySnapshot snapshot)
    {
        CourseLibraryCourse[] courses = snapshot.Courses
            .Select(course => course with
            {
                Categories = Array.AsReadOnly(course.Categories.ToArray())
            })
            .ToArray();
        var overrides = snapshot.Overrides.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        return new CourseLibrarySnapshot(
            Array.AsReadOnly(courses),
            new ReadOnlyDictionary<string, string>(overrides),
            snapshot.Files as FrozenFiles ?? new FrozenFiles(snapshot.Files.ToArray()))
        {
            TemporaryDownloads = Array.AsReadOnly(snapshot.TemporaryDownloads.ToArray()),
            ActivityNoticeDismissals = new ReadOnlyDictionary<long, string>(snapshot.ActivityNoticeDismissals.ToDictionary()),
            ClassificationEditEpoch = snapshot.ClassificationEditEpoch,
            ClassificationEditMarks = FreezeClassificationMarks(snapshot.ClassificationEditMarks)
        };
    }

    internal static bool IsValid(CourseLibrarySnapshot? snapshot)
    {
        if (snapshot is not
            {
                Courses: { Count: <= MaxCourses } courses,
                Overrides: { Count: <= MaxOverrides } overrides,
                Files: { Count: <= MaxFiles } files,
                TemporaryDownloads: { Count: <= MaxFiles } temporaryDownloads,
                ActivityNoticeDismissals: { Count: <= MaxCourses } dismissals
            })
            return false;
        if (!HasValidClassificationMarks(snapshot) ||
            dismissals.Any(pair => pair.Key <= 0 || pair.Value is not { Length: 64 } signature || !signature.All(char.IsAsciiHexDigit)))
            return false;

        var courseIds = new HashSet<long>();
        var categoriesByCourse = new Dictionary<long, HashSet<string>>();
        string[] builtins = Enum.GetNames<CourseMaterialCategory>();

        foreach (CourseLibraryCourse? course in courses)
        {
            if (course is not { CourseId: > 0, Categories: { Count: >= 5 and <= MaxCategoriesPerCourse } categories } ||
                !courseIds.Add(course.CourseId) ||
                (course.RootDirectory is not null && !IsCanonicalDirectory(course.RootDirectory)))
                return false;

            var ids = new HashSet<string>(StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (CourseLibraryCategory? category in categories)
            {
                if (category is not { Id: { Length: > 0 and <= 64 }, Name: { Length: > 0 and <= 76 } } ||
                    !IsValidCategoryId(category.Id) ||
                    !CourseLibraryPaths.IsValidCategoryName(category.Name) ||
                    !ids.Add(category.Id) ||
                    !names.Add(category.Name) ||
                    (category.Directory is not null && !IsCanonicalDirectory(category.Directory)))
                    return false;

                if (Enum.TryParse(category.Id, ignoreCase: false, out CourseMaterialCategory builtin) &&
                    Enum.IsDefined(builtin) && category.Name != category.Id)
                    return false;
            }

            if (builtins.Any(id => !ids.Contains(id)))
                return false;
            categoriesByCourse.Add(course.CourseId, ids);
        }

        foreach ((string? key, string? id) in overrides)
        {
            if (key is null || id is null || !TryParseOverrideKey(key, out long courseId) ||
                !IsValidCategoryId(id))
                return false;

            bool exists = categoriesByCourse.TryGetValue(courseId, out HashSet<string>? ids)
                ? ids.Contains(id)
                : Enum.GetNames<CourseMaterialCategory>().Contains(id, StringComparer.Ordinal);
            if (!exists)
                return false;
        }

        var fileIdentities = new HashSet<FileIdentity>(FileIdentityComparer.Instance);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (CourseLibraryFileRecord? file in files)
        {
            if (!IsValidFileRecord(file) ||
                !fileIdentities.Add(new FileIdentity(file!.Key, file.Directory)) ||
                !paths.Add(file.Path))
                return false;
        }

        var temporaryKeys = new HashSet<string>(StringComparer.Ordinal);
        paths.Clear();
        foreach (var file in temporaryDownloads)
            if (!IsValidDownloadedPath(file) || !temporaryKeys.Add(file.Key) || !paths.Add(file.Path))
                return false;

        return true;
    }

    internal static bool IsValidDownloadedPath(CourseDownloadedPath? file) =>
        file is { Key: { Length: > 0 and <= MaxKeyLength } key, Path: { Length: > 0 and <= MaxPathLength } path } &&
        !string.IsNullOrWhiteSpace(key) && !key.Any(char.IsControl) && IsCanonicalFilePath(path);

    internal static bool IsValidCategoryId(string? id)
    {
        if (id is null)
            return false;
        if (Enum.GetNames<CourseMaterialCategory>().Contains(id, StringComparer.Ordinal))
            return true;
        if (id.Length != 39 || !id.StartsWith("custom-", StringComparison.Ordinal))
            return false;
        for (int i = 7; i < id.Length; i++)
            if (!IsLowerHex(id[i]))
                return false;
        return true;
    }

    internal static bool TryParseOverrideKey(string key, out long courseId)
    {
        courseId = 0;
        if (string.IsNullOrEmpty(key) || key.Length > MaxKeyLength)
            return false;

        int separator = key.IndexOf(':');
        if (separator <= 0 || separator == key.Length - 1 ||
            !long.TryParse(key.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out courseId) ||
            courseId <= 0 ||
            !key.AsSpan(0, separator).SequenceEqual(courseId.ToString(CultureInfo.InvariantCulture)))
            return false;

        ReadOnlySpan<char> itemKey = key.AsSpan(separator + 1);
        if (itemKey.Length > MaxKeyLength || itemKey.IsEmpty)
            return false;
        foreach (char character in itemKey)
            if (char.IsControl(character))
                return false;
        return true;
    }

    internal static bool IsValidFileRecord(CourseLibraryFileRecord? file)
    {
        if (file is not
            {
                Key: { Length: > 0 and <= MaxKeyLength } key,
                Directory: { Length: > 0 and <= MaxPathLength } directory,
                Path: { Length: > 0 and <= MaxPathLength } path
            })
            return false;
        if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl) ||
            !IsCanonicalDirectory(directory) || !IsCanonicalFilePath(path) ||
            !CourseLibraryPaths.IsInDirectory(path, directory) ||
            (file.Sha256 is not null && !IsSha256(file.Sha256)) ||
            (file.Version is not null && !IsValidVersion(file.Version)))
            return false;
        return true;
    }

    internal static bool IsValidVersion(MoodleFileVersion version) =>
        (version.StrongETag is null ||
            (version.StrongETag.Length <= MaxVersionTextLength && !version.StrongETag.Any(char.IsControl))) &&
        (version.ContentLength is null or >= 0) &&
        (version.ResourceRevision is null or >= 0) &&
        (version.ActivityRevision is null or >= 0);

    internal static bool IsSha256(string value)
    {
        if (value.Length != 64)
            return false;
        foreach (char character in value)
            if (!IsHex(character))
                return false;
        return true;
    }

    internal static bool IsCanonicalDirectory(string value)
    {
        try { return string.Equals(CourseLibraryPaths.NormalizeDirectory(value), value, StringComparison.Ordinal); }
        catch (Exception ex) when (CourseLibraryPaths.IsPathError(ex)) { return false; }
    }

    private static bool IsCanonicalFilePath(string value)
    {
        try { return string.Equals(CourseLibraryPaths.NormalizeFilePath(value), value, StringComparison.Ordinal); }
        catch (Exception ex) when (CourseLibraryPaths.IsPathError(ex)) { return false; }
    }

    private static bool IsLowerHex(char value) => value is >= '0' and <= '9' or >= 'a' and <= 'f';
    private static bool IsHex(char value) => IsLowerHex(value) || value is >= 'A' and <= 'F';

    internal readonly record struct FileIdentity(string Key, string Directory);

    internal sealed class FileIdentityComparer : IEqualityComparer<FileIdentity>
    {
        public static FileIdentityComparer Instance { get; } = new();
        public bool Equals(FileIdentity x, FileIdentity y) =>
            string.Equals(x.Key, y.Key, StringComparison.Ordinal) &&
            string.Equals(x.Directory, y.Directory, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode(FileIdentity value) =>
            HashCode.Combine(StringComparer.Ordinal.GetHashCode(value.Key),
                StringComparer.OrdinalIgnoreCase.GetHashCode(value.Directory));
    }
}

public sealed partial class CourseLibraryState
{
    private readonly object _gate = new();
    private readonly Func<CourseLibrarySnapshot, bool>? _persist;
    private readonly Func<CancellationToken, IDisposable?>? _acquireWriter;
    private readonly Func<(bool Valid, CourseLibrarySnapshot Snapshot)>? _readShared;
    private readonly Func<CourseLibraryPendingRegistration, bool>? _writePendingRegistration;
    private readonly Func<Guid, bool>? _clearPendingRegistration;
    private readonly Func<List<CourseLibraryPendingRegistration>?>? _readPendingRegistrations;
    private volatile CourseLibrarySnapshot _snapshot;
    private volatile bool _persistent;

    public CourseLibraryState(
        CourseLibrarySnapshot? snapshot = null,
        Func<CourseLibrarySnapshot, bool>? persist = null)
    {
        _persist = persist;
        _snapshot = snapshot is null ? CourseLibrarySnapshot.Empty : CopyAndValidate(snapshot);
        _persistent = persist is not null;
    }

    internal CourseLibraryState(CourseLibrarySnapshot? snapshot, Func<CourseLibrarySnapshot, bool> persist,
        Func<CancellationToken, IDisposable?> acquireWriter, Func<(bool, CourseLibrarySnapshot)> readShared,
        Func<CourseLibraryPendingRegistration, bool> writePendingRegistration,
        Func<Guid, bool> clearPendingRegistration, Func<List<CourseLibraryPendingRegistration>?> readPendingRegistrations)
        : this(snapshot, persist)
    {
        _acquireWriter = acquireWriter;
        _readShared = readShared;
        _writePendingRegistration = writePendingRegistration;
        _clearPendingRegistration = clearPendingRegistration;
        _readPendingRegistrations = readPendingRegistrations;
    }

    internal bool Shared => _acquireWriter is not null;

    public bool RefreshShared()
    {
        if (!Shared) return true;
        lock (_gate)
        {
            var (valid, fresh) = _readShared!();
            if (valid && !_snapshot.HasSameDeepBaseline(fresh)) _snapshot = fresh;
            return valid;
        }
    }

    internal bool TryCommitSharedTransfer(CancellationToken token,
        Action<CourseLibrarySnapshot, Func<CourseLibraryFileRecord, bool>,
            Func<CourseLibraryPendingRegistration, bool>, Func<Guid, bool>> commit)
    {
        lock (_gate)
        {
            using var lease = BeginWrite(token);
            if (lease is null) return false;
            commit(_snapshot, record => TryNormalizeFileRecord(record, requireSha256: true, out var normalized) &&
                    RecordNormalizedFile(normalized),
                registration => _writePendingRegistration?.Invoke(registration) == true,
                id => _clearPendingRegistration?.Invoke(id) == true);
            return true;
        }
    }

    private IDisposable? BeginWrite(CancellationToken token = default)
    {
        if (_acquireWriter is null) return UnsharedWrite.Instance;
        var lease = _acquireWriter(token);
        if (lease is null) return null;
        try
        {
            var (valid, fresh) = _readShared!();
            if (valid)
            {
                if (!_snapshot.HasSameDeepBaseline(fresh)) _snapshot = fresh;
                return lease;
            }
        }
        catch
        {
            lease.Dispose();
            throw;
        }
        lease.Dispose();
        return null;
    }

    private sealed class UnsharedWrite : IDisposable
    {
        internal static readonly UnsharedWrite Instance = new();
        public void Dispose() { }
    }

    // Writers serialize under _gate and publish only immutable snapshots. Readers
    // need not block the message loop on DPAPI, file contention or a transfer.
    public bool Persistent => _persistent;
    public CourseLibrarySnapshot Capture() => _snapshot;

    public bool DismissActivityNotice(long courseId, string signature)
    {
        if (courseId <= 0 || signature is not { Length: 64 } || !signature.All(char.IsAsciiHexDigit)) return false;
        lock (_gate)
        {
            using var lease = BeginWrite();
            if (lease is null) return false;
            var dismissals = _snapshot.ActivityNoticeDismissals.ToDictionary();
            if (dismissals.GetValueOrDefault(courseId) == signature) return CurrentPersistenceStatus();
            if (dismissals.Count >= CourseLibrarySnapshot.MaxCourses && !dismissals.ContainsKey(courseId)) return false;
            dismissals[courseId] = signature;
            return Commit(_snapshot with { ActivityNoticeDismissals = dismissals });
        }
    }

    public bool SetDownloadWeekPrefix(long courseId, bool enabled)
    {
        if (courseId <= 0) return false;
        lock (_gate)
        {
            using var lease = BeginWrite();
            if (lease is null) return false;
            var course = _snapshot.GetCourse(courseId);
            if (course.PrefixDownloadWeek == enabled) return CurrentPersistenceStatus();
            return Commit(ReplaceCourse(_snapshot, course with { PrefixDownloadWeek = enabled }));
        }
    }

    public bool SetRoot(long courseId, string? directory)
    {
        if (courseId <= 0 || !TryNormalizeOptionalDirectory(directory, out string? normalized))
            return false;

        lock (_gate)
        {
            using var lease = BeginWrite();
            if (lease is null) return false;
            CourseLibraryCourse course = _snapshot.GetCourse(courseId);
            if (string.Equals(course.RootDirectory, normalized, StringComparison.Ordinal))
                return CurrentPersistenceStatus();
            CourseLibraryCourse updated = course with { RootDirectory = normalized };
            return Commit(ReplaceCourse(_snapshot, updated));
        }
    }

    public bool SetCategoryDirectory(long courseId, string id, string? directory)
    {
        if (courseId <= 0 || string.IsNullOrEmpty(id) ||
            !TryNormalizeOptionalDirectory(directory, out string? normalized))
            return false;

        lock (_gate)
        {
            using var lease = BeginWrite();
            if (lease is null) return false;
            CourseLibraryCourse course = _snapshot.GetCourse(courseId);
            int index = IndexOfCategory(course.Categories, id);
            if (index < 0)
                return false;

            CourseLibraryCategory category = course.Categories[index];
            if (string.Equals(category.Directory, normalized, StringComparison.Ordinal))
                return CurrentPersistenceStatus();
            CourseLibraryCategory[] categories = course.Categories.ToArray();
            categories[index] = category with { Directory = normalized };
            return Commit(ReplaceCourse(_snapshot, course with { Categories = Array.AsReadOnly(categories) }));
        }
    }

    public bool AddCategory(long courseId, string name, out CourseLibraryCategory category)
    {
        category = default!;
        if (courseId <= 0 || !CourseLibraryPaths.IsValidCategoryName(name))
            return false;

        lock (_gate)
        {
            using var lease = BeginWrite();
            if (lease is null) return false;
            CourseLibraryCourse course = _snapshot.GetCourse(courseId);
            if (course.Categories.Count >= CourseLibrarySnapshot.MaxCategoriesPerCourse ||
                course.Categories.Any(existing =>
                    string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase)))
                return false;

            string id;
            do { id = $"custom-{Guid.NewGuid():N}"; }
            while (course.Categories.Any(existing => existing.Id == id));
            category = new CourseLibraryCategory(id, name);
            CourseLibraryCategory[] categories = [.. course.Categories, category];
            return Commit(ReplaceCourse(_snapshot, course with { Categories = Array.AsReadOnly(categories) }));
        }
    }

    public bool SetOverrides(IReadOnlyDictionary<string, string?> changes)
    {
        if (changes is null || changes.Count > CourseLibrarySnapshot.MaxOverrides)
            return false;

        lock (_gate)
        {
            using var lease = BeginWrite();
            if (lease is null) return false;
            var overrides = _snapshot.Overrides.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            var changed = new List<string>();
            foreach ((string key, string? id) in changes)
            {
                if (!CourseLibrarySnapshot.TryParseOverrideKey(key, out long courseId))
                    return false;
                if (id is null)
                {
                    if (overrides.Remove(key)) changed.Add(key);
                    continue;
                }

                if (!CourseLibrarySnapshot.IsValidCategoryId(id) ||
                    _snapshot.FindCategory(courseId, id) is null)
                    return false;

                if (!overrides.TryGetValue(key, out string? current) ||
                    !string.Equals(current, id, StringComparison.Ordinal))
                {
                    overrides[key] = id;
                    changed.Add(key);
                }
            }

            if (changed.Count == 0)
                return CurrentPersistenceStatus();
            return Commit(_snapshot.WithClassificationChanges(overrides, changed));
        }
    }

    public bool RecordFile(CourseLibraryFileRecord record)
    {
        if (!TryNormalizeFileRecord(record, requireSha256: true, out CourseLibraryFileRecord normalized))
            return false;

        lock (_gate)
        {
            using var lease = BeginWrite();
            return lease is not null && RecordNormalizedFile(normalized);
        }
    }

    private bool RecordNormalizedFile(CourseLibraryFileRecord normalized)
    {
        var files = _snapshot.Files.ToList();
        var identity = new CourseLibrarySnapshot.FileIdentity(normalized.Key, normalized.Directory);
        int index = files.FindIndex(file => CourseLibrarySnapshot.FileIdentityComparer.Instance.Equals(
            new CourseLibrarySnapshot.FileIdentity(file.Key, file.Directory), identity));
        for (int i = 0; i < files.Count; i++)
            if (i != index && string.Equals(files[i].Path, normalized.Path, StringComparison.OrdinalIgnoreCase))
                return false;
        if (index >= 0 && files[index] == normalized) return CurrentPersistenceStatus();
        if (index < 0)
        {
            if (files.Count >= CourseLibrarySnapshot.MaxFiles) return false;
            files.Add(normalized);
        }
        else files[index] = normalized;
        return Commit(_snapshot with { Files = Array.AsReadOnly(files.ToArray()) });
    }

    public bool RecordTemporaryDownloads(IReadOnlyList<CourseDownloadedPath> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0)
            return true;

        lock (_gate)
        {
            using var lease = BeginWrite();
            if (lease is null) return false;
            var byKey = _snapshot.TemporaryDownloads.ToDictionary(file => file.Key, StringComparer.Ordinal);
            var byPath = _snapshot.TemporaryDownloads.ToDictionary(file => file.Path, file => file.Key, StringComparer.OrdinalIgnoreCase);
            bool changed = false;
            bool accepted = true;
            foreach (var file in records)
            {
                if (!CourseLibrarySnapshot.IsValidDownloadedPath(file))
                {
                    accepted = false;
                    continue;
                }
                bool known = byKey.TryGetValue(file.Key, out var previous);
                if (known && previous == file)
                    continue;
                if (byPath.TryGetValue(file.Path, out string? formerKey) && formerKey != file.Key)
                    byKey.Remove(formerKey);
                if (!known && byKey.Count >= CourseLibrarySnapshot.MaxFiles)
                {
                    accepted = false;
                    continue;
                }
                if (previous is not null)
                    byPath.Remove(previous.Path);
                byPath[file.Path] = file.Key;
                byKey[file.Key] = file;
                changed = true;
            }

            bool saved = changed || !_persistent
                ? Commit(_snapshot with { TemporaryDownloads = Array.AsReadOnly(byKey.Values.ToArray()) })
                : CurrentPersistenceStatus();
            return saved && accepted;
        }
    }

    public bool RecordObservations(IEnumerable<CourseLibraryFileRecord> records) =>
        RecordInspection(records, [], null, CancellationToken.None);

    public bool RecordInspection(IEnumerable<CourseLibraryFileRecord> records,
        IEnumerable<CourseLibraryFileRecord> verifiedZipMatches, CourseLibrarySnapshot? baseline, CancellationToken token)
    {
        if (records is null || verifiedZipMatches is null)
            return false;

        var observations = new List<CourseLibraryFileRecord>();
        try
        {
            foreach (var match in verifiedZipMatches)
            {
                if (baseline is null || observations.Count >= CourseLibrarySnapshot.MaxFiles ||
                    !TryNormalizeFileRecord(match, requireSha256: true, out var normalized)) return false;
                observations.Add(normalized);
            }
            foreach (CourseLibraryFileRecord? record in records)
            {
                if (observations.Count >= CourseLibrarySnapshot.MaxFiles ||
                    !TryNormalizeFileRecord(record, requireSha256: false, out CourseLibraryFileRecord normalized) ||
                    normalized.Sha256 is not null)
                    return false;
                observations.Add(normalized);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return false;
        }

        if (observations.Count == 0) return CurrentPersistenceStatus();
        var incomingPaths = new Dictionary<string, CourseLibrarySnapshot.FileIdentity>(StringComparer.OrdinalIgnoreCase);
        var incoming = new Dictionary<CourseLibrarySnapshot.FileIdentity, CourseLibraryFileRecord>(CourseLibrarySnapshot.FileIdentityComparer.Instance);
        foreach (CourseLibraryFileRecord observation in observations)
        {
            token.ThrowIfCancellationRequested();
            var identity = new CourseLibrarySnapshot.FileIdentity(observation.Key, observation.Directory);
            if (!incoming.TryAdd(identity, observation) && incoming[identity] != observation) return false;
            if (incomingPaths.TryGetValue(observation.Path, out var prior) &&
                !CourseLibrarySnapshot.FileIdentityComparer.Instance.Equals(prior, identity))
                return false;
            incomingPaths[observation.Path] = identity;
        }

        lock (_gate)
        {
            using var lease = BeginWrite(token);
            if (lease is null) return false;
            token.ThrowIfCancellationRequested();
            if (baseline is not null && !ReferenceEquals(baseline, _snapshot) && !_snapshot.HasSameDeepBaseline(baseline)) return false;
            // A name-only scan must not claim a downloaded path or change the baseline
            // while a verified registration is waiting for the next shared open.
            if (observations.Count != 0 && _readPendingRegistrations is not null)
            {
                var pending = _readPendingRegistrations();
                if (pending is null) return false;
                if (pending.Count != 0)
                {
                    var keys = pending.Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
                    var paths = pending.Select(item => item.TargetPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    observations.RemoveAll(file => keys.Contains(file.Key) || paths.Contains(file.Path));
                }
            }
            if (observations.Count == 0) return CurrentPersistenceStatus();
            var files = _snapshot.Files.ToList();
            var indices = new Dictionary<CourseLibrarySnapshot.FileIdentity, int>(files.Count,
                CourseLibrarySnapshot.FileIdentityComparer.Instance);
            var owners = new Dictionary<string, int>(files.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < files.Count; i++)
            {
                indices.Add(new(files[i].Key, files[i].Directory), i);
                owners.Add(files[i].Path, i);
            }
            bool changed = false;
            foreach (CourseLibraryFileRecord observation in observations)
            {
                token.ThrowIfCancellationRequested();
                var identity = new CourseLibrarySnapshot.FileIdentity(observation.Key, observation.Directory);
                int index = indices.GetValueOrDefault(identity, -1);
                if (owners.TryGetValue(observation.Path, out int owner) && owner != index) return false;

                if (index < 0)
                {
                    if (files.Count >= CourseLibrarySnapshot.MaxFiles) return false;
                    indices.Add(identity, files.Count);
                    owners.Add(observation.Path, files.Count);
                    files.Add(observation);
                    changed = true;
                    continue;
                }

                CourseLibraryFileRecord existing = files[index];
                if (observation.Sha256 is not null)
                {
                    if (existing == observation) continue;
                    if (!string.Equals(existing.Path, observation.Path, StringComparison.OrdinalIgnoreCase)) return false;
                    files[index] = observation;
                    changed = true;
                }
                else if (existing.Version is null && observation.Version is not null)
                {
                    files[index] = existing with { Version = observation.Version };
                    changed = true;
                }
            }

            if (!changed)
                return CurrentPersistenceStatus();
            token.ThrowIfCancellationRequested();
            return Commit(_snapshot with { Files = Array.AsReadOnly(files.ToArray()) });
        }
    }

    internal static string MakeOverrideKey(string key, long courseId)
    {
        string prefix = courseId.ToString(CultureInfo.InvariantCulture) + ":";
        return key.StartsWith(prefix, StringComparison.Ordinal) ? key : prefix + key;
    }

    private bool Commit(CourseLibrarySnapshot candidate)
    {
        if (!CourseLibrarySnapshot.IsValid(candidate))
            return false;

        CourseLibrarySnapshot frozen = CourseLibrarySnapshot.Freeze(candidate);
        if (!Shared) _snapshot = frozen;
        if (_persist is null)
            return true;

        try
        {
            _persistent = _persist(frozen);
            if (_persistent) _snapshot = frozen;
            return _persistent;
        }
        catch (Exception)
        {
            _persistent = false;
            return false;
        }
    }

    private bool CurrentPersistenceStatus() => _persist is null || _persistent;

    private static CourseLibrarySnapshot CopyAndValidate(CourseLibrarySnapshot snapshot)
    {
        if (!CourseLibrarySnapshot.IsValid(snapshot))
            throw new ArgumentException("The course library snapshot is invalid.", nameof(snapshot));
        return CourseLibrarySnapshot.Freeze(snapshot);
    }

    private static CourseLibrarySnapshot ReplaceCourse(CourseLibrarySnapshot snapshot, CourseLibraryCourse course)
    {
        CourseLibraryCourse[] courses = snapshot.Courses.ToArray();
        int index = Array.FindIndex(courses, item => item.CourseId == course.CourseId);
        if (index < 0)
            courses = [.. courses, course];
        else
            courses[index] = course;
        return snapshot with { Courses = Array.AsReadOnly(courses) };
    }

    private static int IndexOfCategory(IReadOnlyList<CourseLibraryCategory> categories, string id)
    {
        for (int i = 0; i < categories.Count; i++)
            if (string.Equals(categories[i].Id, id, StringComparison.Ordinal))
                return i;
        return -1;
    }

    private static bool TryNormalizeOptionalDirectory(string? directory, out string? normalized)
    {
        normalized = null;
        if (directory is null)
            return true;
        try
        {
            normalized = CourseLibraryPaths.NormalizeDirectory(directory);
            return true;
        }
        catch (Exception ex) when (CourseLibraryPaths.IsPathError(ex))
        {
            return false;
        }
    }

    private static bool TryNormalizeFileRecord(
        CourseLibraryFileRecord? record,
        bool requireSha256,
        out CourseLibraryFileRecord normalized)
    {
        normalized = default!;
        if (record is not
            {
                Key: { Length: > 0 and <= CourseLibrarySnapshot.MaxKeyLength } key,
                Directory: { Length: > 0 and <= CourseLibrarySnapshot.MaxPathLength } directory,
                Path: { Length: > 0 and <= CourseLibrarySnapshot.MaxPathLength } path
            } ||
            string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl) ||
            (record.Sha256 is not null && !CourseLibrarySnapshot.IsSha256(record.Sha256)) ||
            (requireSha256 && record.Sha256 is null) ||
            (record.Version is not null && !CourseLibrarySnapshot.IsValidVersion(record.Version)))
            return false;

        try
        {
            string normalizedDirectory = CourseLibraryPaths.NormalizeDirectory(directory);
            string normalizedPath = CourseLibraryPaths.NormalizeFilePath(path);
            if (!CourseLibraryPaths.IsInDirectory(normalizedPath, normalizedDirectory))
                return false;
            normalized = record with
            {
                Directory = normalizedDirectory,
                Path = normalizedPath,
                Sha256 = record.Sha256?.ToLowerInvariant()
            };
            return CourseLibrarySnapshot.IsValidFileRecord(normalized);
        }
        catch (Exception ex) when (CourseLibraryPaths.IsPathError(ex))
        {
            return false;
        }
    }
}

public static class CourseLibraryPaths
{
    private static readonly char[] InvalidWindowsNameCharacters = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    public static string NormalizeDirectory(string path) => NormalizeAbsolutePath(path, directory: true);

    public static bool IsInDirectory(string path, string directory)
    {
        try
        {
            string normalizedDirectory = NormalizeDirectory(directory);
            string normalizedPath = NormalizeAbsolutePath(path, directory: false);
            string? parent = Path.GetDirectoryName(normalizedPath);
            return parent is not null &&
                string.Equals(parent, normalizedDirectory, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (IsPathError(ex))
        {
            return false;
        }
    }

    public static bool IsValidCategoryName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 76 ||
            name is "." or ".." ||
            name[^1] is ' ' or '.' ||
            name.Any(character => char.IsControl(character) || Array.IndexOf(InvalidWindowsNameCharacters, character) >= 0))
            return false;

        string deviceBase = name.Split('.', 2)[0].TrimEnd(' ', '.');
        if (deviceBase.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            deviceBase.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            deviceBase.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            deviceBase.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            deviceBase.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            deviceBase.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
            deviceBase.Equals("CLOCK$", StringComparison.OrdinalIgnoreCase))
            return false;

        if (deviceBase.Length == 4 &&
            (deviceBase.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
             deviceBase.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            (deviceBase[3] is >= '1' and <= '9' or '\u00b9' or '\u00b2' or '\u00b3'))
            return false;

        return true;
    }

    internal static string NormalizeFilePath(string path) => NormalizeAbsolutePath(path, directory: false);

    internal static bool IsDirectChildDirectory(string candidate, string parent)
    {
        try
        {
            string normalizedCandidate = NormalizeDirectory(candidate);
            string normalizedParent = NormalizeDirectory(parent);
            string? actualParent = Path.GetDirectoryName(normalizedCandidate);
            return actualParent is not null &&
                string.Equals(actualParent, normalizedParent, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (IsPathError(ex))
        {
            return false;
        }
    }

    internal static bool IsPathError(Exception exception) =>
        exception is ArgumentException or IOException or NotSupportedException or SecurityException;

    private static string NormalizeAbsolutePath(string path, bool directory)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("An absolute path is required.", nameof(path));

        string normalizedSeparators = path.Replace('/', '\\');
        if (IsDeviceNamespace(normalizedSeparators) || !Path.IsPathFullyQualified(normalizedSeparators))
            throw new ArgumentException("A fully qualified filesystem path is required.", nameof(path));

        if (!directory && normalizedSeparators[^1] == '\\')
            throw new ArgumentException("A file path must name a file.", nameof(path));

        string fullPath = Path.GetFullPath(normalizedSeparators).Replace('/', '\\');
        string? root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
            throw new ArgumentException("The path has no filesystem root.", nameof(path));

        foreach (string component in fullPath[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (component.Any(character =>
                    char.IsControl(character) ||
                    Array.IndexOf(InvalidWindowsNameCharacters, character) >= 0) ||
                component[^1] is ' ' or '.')
                throw new ArgumentException("The path contains an invalid Windows path component.", nameof(path));

            string deviceBase = component.Split('.', 2)[0].TrimEnd(' ', '.');
            if (IsReservedDeviceBase(deviceBase))
                throw new ArgumentException("Device names are not valid filesystem path components.", nameof(path));
        }

        return directory ? Path.TrimEndingDirectorySeparator(fullPath) : fullPath;
    }

    private static bool IsDeviceNamespace(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
        path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
        path.StartsWith(@"\??\", StringComparison.Ordinal);

    private static bool IsReservedDeviceBase(string value)
    {
        if (value.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("CLOCK$", StringComparison.OrdinalIgnoreCase))
            return true;

        return value.Length == 4 &&
            (value.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
             value.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            (value[3] is >= '1' and <= '9' or '\u00b9' or '\u00b2' or '\u00b3');
    }
}

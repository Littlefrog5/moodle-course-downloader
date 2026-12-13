using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace MoodleCourseDownloader.Core;

public sealed record CourseCatalogSnapshot(IReadOnlyList<CourseSample> Courses,
    IReadOnlyList<CachedCourseCatalog> Catalogs, IReadOnlyDictionary<string, CourseMaterialCategory> Overrides);

public sealed record CachedCourseCatalog(long CourseId, IReadOnlyList<MoodleCourseSection> Sections,
    IReadOnlyList<CachedActivityDetails> Details, IReadOnlyList<CachedMaterialAssessment> Assessments);

public sealed record CachedActivityDetails(long ActivityId, string? FileName, IReadOnlyList<MoodleFolderFile>? FolderFiles);

public sealed record CachedMaterialAssessment(long ActivityId, string Course, string Section, string Activity,
    string Module, string? FileName, string FolderPath, CourseMaterialAssessment Assessment);

// This is disposable display data, never a source of credentials. Only an identified local account may open it.
public sealed class CourseCatalogStore
{
    private const int Version = 1; // Bump when the stored shapes or the classification rules change.
    private const int MaxSnapshotBytes = 8 * 1024 * 1024;
    private readonly string _directory;

    public CourseCatalogStore() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MoodleCourseDownloader", "CourseCatalog")) { }

    public CourseCatalogStore(string directory) => _directory = Path.GetFullPath(directory);

    public CourseCatalogSnapshot? Load(SavedMoodleAccount account) => Load(account, out _, out _);

    // Supplemental Agent snapshots do not replace the desktop's single directory cache.
    public CourseCatalogStore ForAgentSnapshot(long? courseId = null) => new(Path.Combine(_directory, "agent",
        courseId?.ToString(CultureInfo.InvariantCulture) ?? "courses"));

    public CourseCatalogSnapshot? Load(SavedMoodleAccount account, out DateTimeOffset? checkedAt, out DateTimeOffset? savedAt)
    {
        checkedAt = null;
        savedAt = null;
        try
        {
            using var stream = new FileStream(FilePath(account), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is <= 0 or > MaxSnapshotBytes + 4096)
                return null;
            var encrypted = new byte[(int)stream.Length];
            stream.ReadExactly(encrypted);
            byte[] bytes = Dpapi.Unprotect(encrypted);
            try
            {
                if (bytes.Length > MaxSnapshotBytes)
                    return null;
                var stored = JsonSerializer.Deserialize<Envelope>(bytes);
                if (stored is not { Format: Version, Snapshot: { } snapshot } || stored.Origin != MoodleClient.Origin.AbsoluteUri ||
                    stored.Account != account.Id || stored.Revision != account.Revision || !IsValid(snapshot)) return null;
                checkedAt = stored.CheckedAt;
                savedAt = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
                return snapshot;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception ex) when (IsCacheError(ex)) { return null; }
    }

    public bool Save(SavedMoodleAccount account, CourseCatalogSnapshot snapshot, CancellationToken token = default,
        DateTimeOffset? checkedAt = null)
    {
        string? temporary = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!IsValid(snapshot))
                return false;
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new Envelope(Version, MoodleClient.Origin.AbsoluteUri,
                account.Id, account.Revision, snapshot) { CheckedAt = checkedAt });
            byte[] encrypted;
            try
            {
                if (bytes.Length > MaxSnapshotBytes)
                    return false;
                encrypted = Dpapi.Protect(bytes);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }

            Directory.CreateDirectory(_directory);
            string path = Path.Combine(_directory, $"catalog-{Guid.NewGuid():N}.tmp");
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temporary = path;
                stream.Write(encrypted);
                stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, FilePath(account), overwrite: true);
            temporary = null;
            return true;
        }
        catch (Exception ex) when (IsCacheError(ex)) { return false; }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (IsCacheError(ex)) { }
            }
        }
    }

    // Do not retain arbitrary Moodle query parameters (e.g. a session token) in the cache.
    internal static MoodleCourseItem ForStorage(MoodleCourseItem item) => item with
    {
        Url = new(MoodleClient.Origin, $"/mod/{item.Module}/view.php?id={item.Id.ToString(CultureInfo.InvariantCulture)}")
    };

    private string FilePath(SavedMoodleAccount account) => Path.Combine(_directory, $"{account.Id:N}-{account.Revision:N}.dpapi");

    private static bool IsValid(CourseCatalogSnapshot snapshot)
    {
        if (snapshot is not { Courses.Count: <= 3000, Catalogs.Count: <= 3000, Overrides.Count: <= 60_000 })
            return false;
        var courses = new HashSet<long>();
        var catalogIds = new HashSet<long>();
        foreach (var course in snapshot.Courses)
            if (course is not { Id: > 0, Name.Length: > 0 and <= 4096 } || !courses.Add(course.Id))
                return false;
        foreach (var catalog in snapshot.Catalogs)
        {
            if (catalog is not { Sections.Count: <= 3000, Details.Count: <= 10_000, Assessments.Count: <= 35_000 } ||
                !courses.Contains(catalog.CourseId) || !catalogIds.Add(catalog.CourseId))
                return false;
            var items = new Dictionary<long, MoodleCourseItem>();
            foreach (var section in catalog.Sections)
            {
                if (section is not { Name.Length: <= 4096, Items.Count: <= 10_000 })
                    return false;
                foreach (var item in section.Items)
                    if (item is not { Id: > 0, Name.Length: > 0 and <= 4096, Module.Length: > 0 and <= 64, Url.IsAbsoluteUri: true } ||
                        !item.Module.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') || item.Url.AbsoluteUri != ForStorage(item).Url.AbsoluteUri ||
                        !items.TryAdd(item.Id, item) || items.Count > 10_000)
                        return false;
            }

            var seen = new HashSet<long>();
            foreach (var detail in catalog.Details)
            {
                if (detail is null || !seen.Add(detail.ActivityId) || !items.TryGetValue(detail.ActivityId, out var item))
                    return false;
                if (item.IsFolder)
                {
                    if (detail.FileName is not null || detail.FolderFiles is not { Count: <= 10_000 } files ||
                        files.Any(file => file is null || !MoodleClient.IsValidCachedFolderFile(file)) ||
                        files.Select(file => file.Url).Distinct().Count() != files.Count)
                        return false;
                }
                else if (!item.IsFile || detail.FolderFiles is not null || !ValidName(detail.FileName))
                    return false;
            }

            foreach (var entry in catalog.Assessments)
                if (entry is not { Course.Length: <= 4096, Section.Length: <= 4096, Activity.Length: <= 4096,
                        Module.Length: <= 64, FolderPath.Length: <= 4096 } ||
                    !items.ContainsKey(entry.ActivityId) || entry.FileName is { Length: > 4096 } ||
                    !Enum.IsDefined(entry.Assessment.Classification.Category) ||
                    (entry.Assessment.Classification.ReviewReason is { } reason && !Enum.IsDefined(reason)))
                    return false;
        }
        return snapshot.Overrides.All(pair => pair.Key.Length is > 0 and <= 112 && Enum.IsDefined(pair.Value));
    }

    private static bool ValidName(string? name) => name is { Length: > 0 and <= 4096 } &&
        name is not ("." or "..") && !name.Any(c => char.IsControl(c) || c is '/' or '\\');

    private static bool IsCacheError(Exception ex) => ex is IOException or UnauthorizedAccessException or
        CryptographicException or JsonException or ArgumentException or NotSupportedException;

    private sealed record Envelope(int Format, string Origin, Guid Account, Guid Revision, CourseCatalogSnapshot Snapshot)
    {
        public DateTimeOffset? CheckedAt { get; init; }
    }
}

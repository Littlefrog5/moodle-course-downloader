using System.Globalization;
using System.IO.Compression;

namespace MoodleCourseDownloader.Core;

public sealed record BatchDownloadCourse(
    long Id, string Name, IReadOnlyList<MoodleCourseSection>? Sections = null,
    IReadOnlySet<long>? SelectedIds = null);

public enum BatchDownloadStage { ReadingCourses, ReadingFiles, DownloadingFiles, CreatingArchive }

public sealed record BatchDownloadProgress(BatchDownloadStage Stage, int Completed, int Total, string CurrentItem);

public enum BatchDownloadError { LoginRequired, PermissionDenied, ReadFailed, UnexpectedResponse, SaveFailed, ArchiveFailed, LocalConflict, RemoteChanged, LibraryRecordFailed }

public sealed record BatchDownloadFailure(string Item, BatchDownloadError Error);

public sealed record BatchDownloadClassificationReview(string Item, string FileName, CourseMaterialReviewReason Reason);

public sealed record CourseDownloadedPath(string Key, string Path);
public sealed record BatchDownloadItemResult(string Key, string? Path, BatchDownloadError? Error, bool Deferred, bool Unchanged);

public sealed record BatchDownloadSummary(
    string OutputDirectory, string? ArchivePath, int SavedCount, int RemainingFiles,
    int SkippedActivities, IReadOnlyList<BatchDownloadFailure> Failures, bool Cancelled, bool NeedsLogin,
    bool ArchivePending)
{
    public IReadOnlyList<BatchDownloadClassificationReview> ClassificationReviews { get; init; } = [];
    public IReadOnlyList<BatchDownloadFailure> ScanFailures { get; init; } = [];
    public int LibrarySkippedCount { get; init; }
    public int LibraryUnchangedCount { get; init; }
    public int LibraryUpdatedCount { get; init; }
    public IReadOnlyList<string> LibraryBackups { get; init; } = [];
    public IReadOnlyList<string> LibraryDirectories { get; init; } = [];
    public IReadOnlyList<CourseDownloadedPath> TemporaryDestinationFiles { get; init; } = [];
    public IReadOnlyList<BatchDownloadItemResult> Items { get; init; } = [];
    public bool CanRetry => RemainingFiles > 0 || ArchivePending;
}

public sealed partial class CourseBatchDownload
{
    private readonly MoodleClient _client;
    private string? _destination;
    private readonly string? _termFolder;
    private readonly CourseJob[] _courses;
    private string? _outputDirectory;
    private string? _archivePath;
    private int _running;
    private string Destination => _destination ?? throw new InvalidOperationException("Choose a download destination first.");

    public CourseBatchDownload(MoodleClient client, IReadOnlyList<BatchDownloadCourse> courses,
        string destination, string? semester = null)
        : this(client, courses, semester)
    {
        _destination = Path.GetFullPath(destination);
    }

    public static CourseBatchDownload ForReview(MoodleClient client, IReadOnlyList<BatchDownloadCourse> courses,
        string? semester = null) => new(client, courses, semester);

    private CourseBatchDownload(MoodleClient client, IReadOnlyList<BatchDownloadCourse> courses, string? semester)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(courses);
        if (semester is not null && !CoursePreferences.IsValidSemester(semester))
            throw new ArgumentException("Expected a Moodle semester in YYYY/MM format.", nameof(semester));

        _client = client;
        _termFolder = semester?.Replace('/', '-');
        var courseFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _courses = courses.DistinctBy(course => course.Id).Select(course =>
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(course.Id);
            BatchDownloadCourse request = course with { SelectedIds = course.SelectedIds?.ToHashSet() };
            string fallback = FormattableString.Invariant($"Course-{course.Id}");
            return new CourseJob(request, UniqueName(SafeName(course.Name, fallback, 76), courseFolders));
        }).ToArray();
    }

    public async Task<BatchDownloadSummary> RunAsync(IReadOnlyList<MoodleCookie> cookies,
        IProgress<BatchDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cookies);
        BeginWork();

        var token = cancellationToken;
        try
        {
            FileJob[] files = _confirmedFiles ?? throw new InvalidOperationException("Confirm the download list first.");
            token.ThrowIfCancellationRequested();
            if (_archivePath is not null)
                return Summarize();

            // A file removed between attempts can be fetched again before creating the archive.
            foreach (FileJob file in files)
                if (_termFolder is not null && file.SavedPath is { } path && !File.Exists(path))
                    file.SavedPath = null;

            int completed = files.Count(file => file.SavedPath is not null || file.Deferred);
            foreach (FileJob file in files.Where(file => file.SavedPath is null && !file.Deferred))
            {
                token.ThrowIfCancellationRequested();
                progress?.Report(new(BatchDownloadStage.DownloadingFiles, completed, files.Length, file.Name));
                if (file.Library is not null)
                    await SaveLibraryFileAsync(file, cookies, token).ConfigureAwait(false);
                else
                    await SaveFileAsync(file, cookies, token).ConfigureAwait(false);
                if (file.Failure?.Error == BatchDownloadError.LoginRequired)
                    return Summarize(needsLogin: true);
                completed++;
            }

            token.ThrowIfCancellationRequested();
            if (_termFolder is null || files.Any(file => file.SavedPath is null))
                return Summarize();

            try
            {
                _archivePath = await CreateArchiveAsync(files, progress, token).ConfigureAwait(false);
                return Summarize();
            }
            catch (Exception error) when (IsFileError(error))
            {
                return Summarize(archiveFailure: new(_termFolder + ".zip", BatchDownloadError.ArchiveFailed));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return Summarize(cancelled: true);
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    private async Task SaveFileAsync(FileJob job, IReadOnlyList<MoodleCookie> cookies, CancellationToken token)
    {
        string? ownedPartial = null;
        try
        {
            string output = EnsureOutputDirectory();
            string course = OpenChildDirectory(output, job.Course.Folder);
            string partial = Path.Combine(course, $".moodle-{Guid.NewGuid():N}.part");
            MoodleCourseFileResult file;
            await using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                ownedPartial = partial;
                file = await ReadPreparedSourceAsync(job.Source, cookies, stream, token).ConfigureAwait(false);
                if (file.Status == ProbeStatus.Success)
                    await stream.FlushAsync(token).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            if (file.Status != ProbeStatus.Success)
            {
                job.Failure = new(job.DisplayPath, FromProbe(file.Status));
                return;
            }

            string fallback = FormattableString.Invariant($"Moodle-{job.Source.Activity.Item.Id}");
            string filename = SafeName(job.Name, fallback, 160, keepExtension: true);
            EnsureRegularDirectory(course);
            string category = OpenChildDirectory(course, job.CategoryName);
            job.SavedPath = MoveToUnusedName(partial, category, filename, token);
            job.Failure = null;
        }
        catch (Exception error) when (IsFileError(error))
        {
            job.Failure = new(job.DisplayPath, BatchDownloadError.SaveFailed);
        }
        finally
        {
            DeletePartial(ownedPartial);
        }
    }

    private async Task<string> CreateArchiveAsync(FileJob[] files, IProgress<BatchDownloadProgress>? progress,
        CancellationToken token)
    {
        string directory = _outputDirectory!;
        string archiveName = Path.GetFileName(directory) + ".zip";
        string partial = Path.Combine(Destination, $".moodle-{Guid.NewGuid():N}.part");
        string? ownedPartial = null;
        try
        {
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                ownedPartial = partial;
                using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                {
                    for (int index = 0; index < files.Length; index++)
                    {
                        token.ThrowIfCancellationRequested();
                        FileJob file = files[index];
                        progress?.Report(new(BatchDownloadStage.CreatingArchive, index, files.Length, file.Name));
                        string path = file.SavedPath!;
                        EnsureRegularDirectory(directory);
                        EnsureRegularDirectory(Path.Combine(directory, file.Course.Folder));
                        EnsureRegularDirectory(Path.GetDirectoryName(path)!);
                        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                            throw new IOException("A downloaded file is a symbolic link.");
                        string entryName = Path.GetRelativePath(directory, path).Replace(Path.DirectorySeparatorChar, '/');
                        var entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
                        await using var target = entry.Open();
                        await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
                        await source.CopyToAsync(target, token).ConfigureAwait(false);
                    }
                }
                await output.FlushAsync(token).ConfigureAwait(false);
            }

            return MoveToUnusedName(partial, Destination, archiveName, token);
        }
        finally
        {
            DeletePartial(ownedPartial);
        }
    }

    private string EnsureOutputDirectory()
    {
        string destination = Destination;
        if (_termFolder is null)
            return Directory.CreateDirectory(destination).FullName;
        if (_outputDirectory is not null)
            return OpenChildDirectory(destination, Path.GetFileName(_outputDirectory));

        Directory.CreateDirectory(destination);
        string staging = OpenChildDirectory(destination, $".moodle-{Guid.NewGuid():N}.dir");
        try
        {
            for (int number = 1; ; number++)
            {
                string path = Path.Combine(destination, NumberedName(_termFolder, number, keepExtension: false));
                if (Path.Exists(path) || Path.Exists(path + ".zip"))
                    continue;
                try
                {
                    Directory.Move(staging, path);
                    return _outputDirectory = path;
                }
                catch (IOException) when (Path.Exists(path))
                {
                    // Another app window used this name first.
                }
            }
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging);
        }
    }

    private static string OpenChildDirectory(string parent, string name)
    {
        DirectoryInfo directory = Directory.CreateDirectory(Path.Combine(parent, name));
        EnsureRegularDirectory(directory.FullName);
        return directory.FullName;
    }

    private static void EnsureRegularDirectory(string directory)
    {
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("A download subdirectory is a junction or symbolic link.");
    }

    private static string MoveToUnusedName(string partial, string directory, string filename, CancellationToken token)
    {
        for (int number = 1; ; number++)
        {
            token.ThrowIfCancellationRequested();
            string target = Path.Combine(directory, NumberedName(filename, number, keepExtension: true));
            if (Path.Exists(target))
                continue;
            try
            {
                File.Move(partial, target, overwrite: false);
                return target;
            }
            catch (IOException) when (Path.Exists(target))
            {
                // A concurrent save used this filename after the existence check.
            }
        }
    }

    private static string UniqueName(string original, HashSet<string> existing)
    {
        for (int number = 1; ; number++)
        {
            string name = NumberedName(original, number, keepExtension: false);
            if (existing.Add(name))
                return name;
        }
    }

    internal static string NumberedName(string name, int number, bool keepExtension)
    {
        if (number == 1)
            return name;
        string extension = keepExtension ? Path.GetExtension(name) : string.Empty;
        return string.Concat(name.AsSpan(0, name.Length - extension.Length), " (",
            number.ToString(CultureInfo.InvariantCulture), ")" + extension);
    }

    internal static string SafeName(string name, string fallback, int limit, bool keepExtension = false)
    {
        char[] invalid = Path.GetInvalidFileNameChars();
        string safe = new string(name.Select(ch => Array.IndexOf(invalid, ch) >= 0 ? '_' : ch).ToArray()).Trim(' ', '.');
        if (safe.Length == 0)
            return fallback;

        string device = safe.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (device is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (device is { Length: 4 } && (device.StartsWith("COM", StringComparison.Ordinal) || device.StartsWith("LPT", StringComparison.Ordinal)) &&
                device[3] is >= '0' and <= '9' or '¹' or '²' or '³'))
            safe = "_" + safe;

        if (safe.Length <= limit)
            return safe;
        string extension = keepExtension ? Path.GetExtension(safe) : string.Empty;
        if (extension.Length > 12)
            extension = string.Empty;
        int end = limit - extension.Length;
        if (char.IsHighSurrogate(safe[end - 1]))
            end--;
        return safe[..end].TrimEnd(' ', '.') + extension;
    }

    private static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException;

    private static void DeletePartial(string? partial)
    {
        if (partial is null)
            return;
        try { File.Delete(partial); }
        catch (Exception error) when (IsFileError(error)) { }
    }

    private static BatchDownloadError FromProbe(ProbeStatus status) => status switch
    {
        ProbeStatus.AuthenticationRequired => BatchDownloadError.LoginRequired,
        ProbeStatus.PermissionDenied => BatchDownloadError.PermissionDenied,
        ProbeStatus.NetworkError => BatchDownloadError.ReadFailed,
        _ => BatchDownloadError.UnexpectedResponse
    };

    private BatchDownloadSummary Summarize(bool cancelled = false, bool needsLogin = false,
        BatchDownloadFailure? archiveFailure = null)
    {
        FileJob[] files = _confirmedFiles!;
        var failures = files.Select(file => file.Failure).OfType<BatchDownloadFailure>().ToList();
        if (archiveFailure is not null)
            failures.Add(archiveFailure);
        int remaining = files.Count(file => file.SavedPath is null && !file.Deferred);
        bool archivePending = _termFolder is not null && _archivePath is null;
        var reviews = new List<BatchDownloadClassificationReview>();
        foreach (FileJob file in files)
            if (file.SavedPath is { } path && file.ReviewReason is { } reason)
                reviews.Add(new(file.DisplayPath, Path.GetFileName(path), reason));
        return new(_outputDirectory ?? Destination, _archivePath, files.Count(file => file.SavedPath is not null && !file.Deferred), remaining,
            _courses.Sum(course => course.SkippedActivities), failures.AsReadOnly(), cancelled, needsLogin, archivePending)
            {
                ClassificationReviews = reviews.AsReadOnly(), ScanFailures = _confirmedScanFailures,
                LibrarySkippedCount = files.Count(file => file.Deferred && !file.LibraryUnchanged),
                LibraryUnchangedCount = files.Count(file => file.LibraryUnchanged),
                LibraryUpdatedCount = files.Count(file => file.BackupPath is not null && file.SavedPath is not null && !file.Deferred),
                LibraryBackups = files.Select(file => file.BackupPath).OfType<string>().ToArray(),
                LibraryDirectories = files.Where(file => file.SavedPath is not null && !file.Deferred || file.BackupPath is not null)
                    .Select(file => file.Library?.Directory).OfType<string>()
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                TemporaryDestinationFiles = files.Where(file => file.Library is null && file.SavedPath is not null && !file.Deferred)
                    .Select(file => new CourseDownloadedPath(file.Source.Preview.SelectionKey, file.SavedPath!)).ToArray(),
                Items = files.Select(file => new BatchDownloadItemResult(file.Source.Preview.SelectionKey,
                    file.SavedPath, file.Failure?.Error, file.Deferred, file.LibraryUnchanged)).ToArray()
            };
    }

    private sealed class CourseJob(BatchDownloadCourse request, string folder)
    {
        internal BatchDownloadCourse Request { get; } = request;
        internal string Folder { get; } = folder;
        internal IReadOnlyList<SourceActivity>? Activities { get; set; }
        internal int SkippedActivities { get; set; }
        internal BatchDownloadFailure? Failure { get; set; }
    }

    private sealed class FileJob(PreparedFile source, BatchDownloadSelection selection)
    {
        internal PreparedFile Source { get; } = source;
        internal CourseJob Course => Source.Activity.Course;
        internal string CategoryName { get; } = selection.CategoryName;
        internal CourseLibraryTransferPlan? Library { get; init; }
        internal bool Deferred { get; set; }
        internal bool LibraryUnchanged { get; set; }
        internal string? BackupPath { get; set; }
        internal string Name { get; } = (selection.PrefixDownloadWeek ? CourseDownloadName.WeekName(source.Preview) : null)
            ?? source.Preview.FileName;
        internal string DisplayPath => Source.Preview.SourceFolder is { } folder
            ? $"{Course.Folder} / {Source.Activity.SectionName} / {folder} / {Name}"
            : $"{Course.Folder} / {Source.Activity.SectionName} / {Source.Activity.Item.Name}";
        internal string? SavedPath { get; set; }
        internal CourseMaterialReviewReason? ReviewReason { get; } =
            selection.ManuallyClassified || selection.Category != source.Preview.Assessment.Classification.Category
                ? null : source.Preview.Assessment.Classification.ReviewReason;
        internal BatchDownloadFailure? Failure { get; set; }
    }
}

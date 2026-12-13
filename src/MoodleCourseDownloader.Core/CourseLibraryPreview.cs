namespace MoodleCourseDownloader.Core;

// Resolution shares the configured-directory rules with inspection; preview never creates a download decision.
public static class CourseLibraryPreview
{
    public static Task<MoodleCourseFileResult?> ReadLocalAsync(CourseLibrarySnapshot library,
        BatchDownloadPreviewItem file, BatchDownloadPreview? completeCourseScope, CancellationToken token = default) =>
        ReadLocalInScopeAsync(library, file, completeCourseScope is { } preview
            ? new(preview.Files, CourseLibraryMatchScope.IsComplete(preview) ? new HashSet<long> { file.CourseId } : new HashSet<long>(),
                new Dictionary<long, string>()) : null, token);

    public static async Task<MoodleCourseFileResult?> ReadLocalInScopeAsync(CourseLibrarySnapshot library,
        BatchDownloadPreviewItem file, CourseLibraryMatchScope? scope, CancellationToken token = default, bool allowOffice = false)
    {
        if (file.PendingMetadata || string.IsNullOrEmpty(file.SelectionKey))
            return null;

        token.ThrowIfCancellationRequested();
        string category = ResolveCategory(library, file);
        string? directory = library.ResolveDirectory(file.CourseId, category);
        var current = directory is null ? null : library.FindFile(file.SelectionKey, directory);
        var temporary = library.TemporaryDownloads.FirstOrDefault(record => record.Key == file.SelectionKey);
        var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        async Task<MoodleCourseFileResult?> ReadCandidateAsync(string path, bool checkObservations)
        {
            token.ThrowIfCancellationRequested();
            if (!attempted.Add(path) || library.Files.Any(record => record.Key != file.SelectionKey &&
                    (checkObservations || record.Sha256 is not null) && SamePath(record.Path, path)) ||
                library.TemporaryDownloads.Any(record => record.Key != file.SelectionKey && SamePath(record.Path, path)))
                return null;

            try
            {
                string? parent = Path.GetDirectoryName(path);
                if (parent is null || !CourseLibraryPaths.IsInDirectory(path, parent))
                    return null;
                CourseLibraryFileSystem.CheckDirectory(parent, create: false);
                CourseLibraryFileSystem.EnsureRegularFile(path);
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                return await MoodleClient.ReadPreviewBytesAsync(stream, Path.GetFileName(path), stream.Length, token, allowOffice)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (CourseLibraryPaths.IsPathError(error)) { return null; }
        }

        if (current is { Sha256: not null } && await ReadCandidateAsync(current.Path, false).ConfigureAwait(false) is { } saved)
            return saved;
        if (temporary is not null && await ReadCandidateAsync(temporary.Path, false).ConfigureAwait(false) is { } earlier)
            return earlier;
        foreach (var record in library.Files.Where(record => record.Key == file.SelectionKey && record.Sha256 is not null))
            if (await ReadCandidateAsync(record.Path, false).ConfigureAwait(false) is { } located)
                return located;

        if (directory is null)
            return null;
        var match = CourseLibraryMatching.Resolve(library, [file], scope, null, token)[file.SelectionKey];
        return match is { Path: { } path, Status: CourseLibraryFileStatus.ExistingUnknown or
            CourseLibraryFileStatus.NameVariant or CourseLibraryFileStatus.ExistingElsewhere }
            ? await ReadCandidateAsync(path, true).ConfigureAwait(false) : null;
    }

    private static string ResolveCategory(CourseLibrarySnapshot library, BatchDownloadPreviewItem file) =>
        library.CategoryId(file.SelectionKey, file.CourseId, file.Assessment.Classification.Category);

    private static bool SamePath(string? first, string? second) =>
        string.Equals(first, second, StringComparison.OrdinalIgnoreCase);
}

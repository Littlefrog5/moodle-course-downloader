using System.Text.RegularExpressions;

using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader.Core;

// Files include known rows outside the visible selection. A partial scan cannot establish ownership by filename.
public sealed record CourseLibraryMatchScope(IReadOnlyList<BatchDownloadPreviewItem> Files,
    IReadOnlySet<long> CompleteCourses, IReadOnlyDictionary<long, string> ConfirmedSemesters)
{
    public static bool IsComplete(BatchDownloadPreview preview) => !preview.MissingDirectory &&
        preview.ProvisionalFiles.Count == 0 && preview.Failures.Count == 0;
}

internal static class CourseLibraryMatching
{
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly Regex RepeatedSpaces = new(" {2,}");

    internal sealed record Match(string Category, string? Directory = null, string? Path = null,
        CourseLibraryFileRecord? Record = null, CourseLibraryFileStatus Status = CourseLibraryFileStatus.Unconfigured,
        UiMessage? Detail = null, CourseLibraryLocalStamp? VariantStamp = null, bool CanKeepBoth = false,
        bool CanObserve = false);

    private sealed record Entry(BatchDownloadPreviewItem File, string Category, string? Directory = null,
        string? Exact = null, string? Target = null, CourseLibraryFileRecord? Record = null,
        bool ExactExists = false, bool Recorded = false, bool Unavailable = false,
        string[]? CanonicalPaths = null, bool CanonicalConflict = false);

    internal static IReadOnlyDictionary<string, Match> Resolve(CourseLibrarySnapshot library,
        IReadOnlyList<BatchDownloadPreviewItem> files, CourseLibraryMatchScope? scope,
        IReadOnlyDictionary<string, string>? selectedCategories, CancellationToken token)
    {
        var records = library.InspectionIndex();
        var temporary = library.TemporaryDownloads.ToDictionary(record => record.Key, StringComparer.Ordinal);
        var owners = library.Files.Select(record => (record.Path, record.Key))
            .Concat(library.TemporaryDownloads.Select(record => (record.Path, record.Key)))
            .ToLookup(pair => pair.Path, pair => pair.Key, Paths);
        bool OwnedByOther(string path, string key) => owners[path].Any(owner => owner != key);

        var checks = new Dictionary<string, bool>(Paths);
        var directories = library.Courses.SelectMany(course => course.Categories.Select(category =>
                (Directory: CourseLibrarySnapshot.ResolveDirectory(course, category), course.CourseId)))
            .Where(item => item.Directory is not null).ToLookup(item => item.Directory!, item => item.CourseId, Paths);
        var listed = (scope?.Files ?? []).ToLookup(file => file.SelectionKey, StringComparer.Ordinal);
        bool KnownScope(BatchDownloadPreviewItem file, string directory) => scope is not null &&
            scope.CompleteCourses.Contains(file.CourseId) &&
            listed[file.SelectionKey].Any(other => other.CourseId == file.CourseId && other.FileName == file.FileName &&
                other.ActivityRevision == file.ActivityRevision) &&
            directories[directory].All(other => other == file.CourseId || scope.CompleteCourses.Contains(other));

        Entry Locate(BatchDownloadPreviewItem file)
        {
            token.ThrowIfCancellationRequested();
            string key = file.SelectionKey;
            string category = selectedCategories?.GetValueOrDefault(key) ??
                library.CategoryId(key, file.CourseId, file.Assessment.Classification.Category);
            string? directory = library.ResolveDirectory(file.CourseId, category);
            if (directory is null)
                return new(file, category);

            var saved = records.GetValueOrDefault(new(key, directory));
            string original = CourseLibraryInspector.ConfiguredFilePath(directory, file, allowExistingOriginal: false);
            string? prefixed = CourseDownloadName.WeekName(file) is { } weekName ? Path.Combine(directory, weekName) : null;
            string exact = library.GetCourse(file.CourseId).PrefixDownloadWeek ? prefixed ?? original : original;
            try
            {
                if (!checks.TryGetValue(directory, out bool available))
                {
                    try { CourseLibraryFileSystem.CheckDirectory(directory, create: false); available = true; }
                    catch (Exception error) when (CourseLibraryFileSystem.IsPathError(error)) { available = false; }
                    checks.Add(directory, available);
                }
                if (!available)
                    return new(file, category, directory, exact, saved?.Path ?? exact, Unavailable: true);

                string existingOriginal = CourseLibraryInspector.ConfiguredFilePath(directory, file, allowExistingOriginal: true);
                if (saved is { Sha256: not null } && CourseLibraryPaths.IsInDirectory(saved.Path, directory) &&
                    !OwnedByOther(saved.Path, key) && CourseLibraryFileSystem.Exists(saved.Path))
                    return new(file, category, directory, exact, saved.Path, saved, Recorded: true);
                if (temporary.GetValueOrDefault(key) is { } earlier && CourseLibraryPaths.IsInDirectory(earlier.Path, directory) &&
                    !OwnedByOther(earlier.Path, key) && CourseLibraryFileSystem.Exists(earlier.Path))
                    return new(file, category, directory, exact, earlier.Path, Recorded: true);

                string[] canonical = new[] { existingOriginal, prefixed }.OfType<string>().Distinct(Paths).ToArray();
                string[] existing = canonical.Where(CourseLibraryFileSystem.Exists).ToArray();
                string path = existing.FirstOrDefault() ?? (prefixed is null ? saved?.Path ?? exact : exact);
                return new(file, category, directory, exact, path,
                    saved is { Sha256: null } && existing.Length == 1 && Paths.Equals(saved.Path, path) ? saved : null,
                    existing.Length == 1, CanonicalPaths: canonical, CanonicalConflict: existing.Length > 1);
            }
            catch (Exception error) when (CourseLibraryFileSystem.IsPathError(error))
            {
                return new(file, category, directory, exact, saved?.Path ?? exact, Unavailable: true);
            }
        }

        var entries = files.Concat(scope?.Files ?? []).Where(file => !file.PendingMetadata)
            .DistinctBy(file => file.SelectionKey, StringComparer.Ordinal).Select(Locate).ToArray();
        var exactClaims = entries.Where(entry => entry.CanonicalPaths is not null)
            .SelectMany(entry => entry.CanonicalPaths!.Select(path => (path, entry.File.SelectionKey)))
            .ToLookup(entry => entry.path, entry => entry.SelectionKey, Paths);
        var looseNames = entries.Where(entry => entry.Directory is not null && !entry.Unavailable && !entry.Recorded)
            .ToDictionary(entry => entry.File.SelectionKey, entry => AliasNames(entry.File,
                scope?.ConfirmedSemesters.GetValueOrDefault(entry.File.CourseId)), StringComparer.Ordinal);
        var looseClaims = entries.Where(entry => looseNames.ContainsKey(entry.File.SelectionKey))
            .SelectMany(entry => looseNames[entry.File.SelectionKey].Select(name =>
                (Path: Path.Combine(entry.Directory!, name), entry.File.SelectionKey)))
            .ToLookup(entry => entry.Path, entry => entry.SelectionKey, Paths);

        var courseRoots = library.Courses.Where(course => course.RootDirectory is not null)
            .ToLookup(course => course.RootDirectory!, course => course.CourseId, Paths);
        var distinctRoots = new HashSet<string>(courseRoots.Select(group => group.Key), Paths);
        var rootIndexes = new Dictionary<string, CourseLibraryRootIndex>(Paths);
        var savedPaths = library.Files.Where(record => record.Sha256 is not null).Select(record => (record.Key, record.Path))
            .Concat(library.TemporaryDownloads.Select(record => (record.Key, record.Path)))
            .ToLookup(pair => pair.Key, pair => pair.Path, StringComparer.Ordinal);
        var namesByKey = new Lazy<Dictionary<string, string[]>>(() => entries.ToDictionary(entry => entry.File.SelectionKey,
            entry => ExactNames(entry.File), StringComparer.Ordinal));
        var nameClaims = new Lazy<ILookup<string, BatchDownloadPreviewItem>>(() => entries
            .SelectMany(entry => namesByKey.Value[entry.File.SelectionKey].Select(name => (name, entry.File)))
            .ToLookup(pair => pair.name, pair => pair.File, Paths));
        var indexedNames = new Lazy<HashSet<string>>(() => new(nameClaims.Value.Select(group => group.Key), Paths));

        var directoryFiles = new Dictionary<string, ILookup<string, string>>(Paths);
        ILookup<string, string> FilesIn(string directory)
        {
            if (!directoryFiles.TryGetValue(directory, out var names))
            {
                IEnumerable<string> ExistingNames()
                {
                    if (!CourseLibraryFileSystem.Exists(directory)) yield break;
                    foreach (string path in Directory.EnumerateFiles(directory))
                    {
                        token.ThrowIfCancellationRequested();
                        yield return path;
                    }
                }
                directoryFiles.Add(directory, names = ExistingNames().ToLookup(path => FoldFileName(Path.GetFileName(path)), Paths));
            }
            return names;
        }

        var reserved = new HashSet<string>(owners.Select(group => group.Key), Paths);
        reserved.UnionWith(entries.SelectMany(entry => new[] { entry.Exact, entry.Target }).OfType<string>());
        reserved.UnionWith(exactClaims.Select(claim => claim.Key));
        var planned = new HashSet<string>(Paths);
        var matches = new Dictionary<string, Match>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            matches.Add(entry.File.SelectionKey, ResolveEntry(entry));
        }
        return matches;

        Match? FindElsewhere(BatchDownloadPreviewItem file, string category, string destination)
        {
            if (library.GetCourse(file.CourseId).RootDirectory is not { } root) return null;
            string key = file.SelectionKey;
            Match Ambiguous(UiMessage message) => new(category, destination, Status: CourseLibraryFileStatus.Ambiguous, Detail: message);
            Match Unavailable() => new(category, destination, Status: CourseLibraryFileStatus.Unavailable,
                Detail: L("match.rootIncomplete"));
            Match Found(string path) => new(category, destination, path, Status: CourseLibraryFileStatus.ExistingElsewhere,
                Detail: L("match.elsewhere"));

            IEnumerable<string> Parents(string path)
            {
                for (string? parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent))
                    yield return parent;
            }

            bool Readable(string path)
            {
                try
                {
                    CourseLibraryFileSystem.CheckDirectory(Path.GetDirectoryName(path)!, create: false);
                    CourseLibraryFileSystem.EnsureRegularFile(path);
                    return true;
                }
                catch (Exception error) when (CourseLibraryFileSystem.IsPathError(error)) { return false; }
            }

            // A real download record can identify a numbered name; a mere name observation cannot.
            string[] recorded = savedPaths[key].Distinct(Paths).Where(path =>
            {
                token.ThrowIfCancellationRequested();
                if (CourseLibraryPaths.IsInDirectory(path, destination) || OwnedByOther(path, key)) return false;
                foreach (string parent in Parents(path))
                {
                    if (Paths.Equals(parent, root)) return Readable(path);
                    if (distinctRoots.Contains(parent)) return false;
                }
                return false;
            }).Take(2).ToArray();
            if (recorded.Length == 1) return Found(recorded[0]);
            if (recorded.Length > 1) return Ambiguous(L("match.multipleRecords"));

            if (!rootIndexes.TryGetValue(root, out var index))
                rootIndexes.Add(root, index = CourseLibraryRootIndex.Read(root, distinctRoots, indexedNames.Value, token));
            var candidates = namesByKey.Value[key].SelectMany(index.Paths)
                .Where(path => !CourseLibraryPaths.IsInDirectory(path, destination))
                .Distinct(StringComparer.Ordinal).Take(2).ToArray();
            if (candidates.Length > 1) return Ambiguous(L("match.multipleEquivalent"));
            if (!index.Complete) return Unavailable();
            if (candidates.Length == 0) return null;

            string candidate = candidates[0];
            string parentDirectory = Path.GetDirectoryName(candidate)!;
            var related = Parents(candidate).SelectMany(parent => courseRoots[parent].Concat(directories[parent]))
                .Append(file.CourseId).ToHashSet();
            if (!KnownScope(file, parentDirectory) || related.Any(course => !scope!.CompleteCourses.Contains(course)))
                return Ambiguous(L("match.rootSameIncomplete"));
            string name = Path.GetFileName(candidate);
            if (OwnedByOther(candidate, key) || exactClaims[candidate].Any(other => other != key) ||
                looseClaims[Path.Combine(parentDirectory, FoldFileName(name))].Any(other => other != key) ||
                nameClaims.Value[name].Any(other => other.SelectionKey != key && related.Contains(other.CourseId)))
                return Ambiguous(L("match.rootSameOtherOwner"));
            return Readable(candidate) ? Found(candidate) : Unavailable();
        }

        Match ResolveEntry(Entry entry)
        {
            var (file, category, directory, exact, path, record, exactExists, recorded, unavailable, canonical, conflict) = entry;
            string key = file.SelectionKey;
            Match Result(CourseLibraryFileStatus status, UiMessage? detail = null, bool keepBoth = false,
                CourseLibraryLocalStamp? stamp = null, bool observe = false) =>
                new(category, directory, path, record, status, detail, stamp, keepBoth, observe);
            if (directory is null || exact is null || path is null)
                return Result(CourseLibraryFileStatus.Unconfigured, L("match.temporary"));
            if (unavailable || !CourseLibraryPaths.IsInDirectory(path, directory))
                return FindElsewhere(file, category, directory) ?? Result(CourseLibraryFileStatus.Unavailable, L("match.offlineDirectory"));
            try
            {
                if (conflict)
                    return Result(CourseLibraryFileStatus.Ambiguous, L("match.weekConflict"), keepBoth: true);
                if (recorded || exactExists && !OwnedByOther(path, key))
                {
                    CourseLibraryFileSystem.EnsureRegularFile(path);
                    if (!recorded && !KnownScope(file, directory))
                        return Result(CourseLibraryFileStatus.Ambiguous, L("match.incompleteList"));
                    if (!recorded && exactClaims[path].Any(other => other != key))
                        return Result(CourseLibraryFileStatus.Ambiguous, L("match.sameNames"), keepBoth: true);
                    // A previous temporary download can prove ownership, but is not a version baseline.
                    return Result(CourseLibraryFileStatus.ExistingUnknown, keepBoth: true, observe: !recorded);
                }

                var elsewhere = FindElsewhere(file, category, directory);
                if (elsewhere is { Status: not CourseLibraryFileStatus.Unavailable }) return elsewhere;

                if (looseNames[key] is { Length: > 0 } aliases)
                {
                    var names = FilesIn(directory);
                    string[] possible = aliases.SelectMany(name => names[name]).Where(other =>
                            !Paths.Equals(other, exact) && canonical?.Contains(other, Paths) != true)
                        .Distinct(StringComparer.Ordinal).Take(2).ToArray();
                    if (possible.Length > 0)
                    {
                        if (!KnownScope(file, directory))
                        {
                            path = null;
                            return Result(CourseLibraryFileStatus.Ambiguous, L("match.incompleteSimilar"));
                        }
                        if (possible.Length != 1 || OwnedByOther(possible[0], key) || exactClaims[possible[0]].Any(other => other != key) ||
                            looseClaims[Path.Combine(directory, FoldFileName(Path.GetFileName(possible[0])))].Any(other => other != key))
                        {
                            path = null;
                            return Result(CourseLibraryFileStatus.Ambiguous, L("match.ambiguousSimilar"));
                        }
                        var stamp = CourseLibraryLocalStamp.Read(directory, possible[0]);
                        path = possible[0];
                        record = null;
                        return Result(CourseLibraryFileStatus.NameVariant, L("match.nameVariant"), stamp: stamp);
                    }
                }

                if (elsewhere is not null) return elsewhere;
                if (OwnedByOther(path, key) || planned.Contains(path))
                {
                    string name = Path.GetFileName(exact);
                    for (int i = 2; ; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        string alternate = Path.Combine(directory, CourseBatchDownload.NumberedName(name, i, true));
                        if (reserved.Contains(alternate) || CourseLibraryFileSystem.Exists(alternate)) continue;
                        path = alternate;
                        reserved.Add(path);
                        break;
                    }
                }
                planned.Add(path);
                return Result(CourseLibraryFileStatus.Missing, L("match.missing"));
            }
            catch (Exception error) when (CourseLibraryFileSystem.IsPathError(error))
            {
                return Result(CourseLibraryFileStatus.Unavailable, L("match.unsafeLocation"));
            }
        }
    }

    private static string[] ExactNames(BatchDownloadPreviewItem file)
    {
        string safe = CourseBatchDownload.SafeName(file.FileName, $"Moodle-{file.ActivityId}", 160, keepExtension: true);
        string? original = file.FileName == CourseBatchDownload.SafeName(file.FileName, "", 255, keepExtension: true)
            ? file.FileName : null;
        return new[] { safe, original, CourseDownloadName.WeekName(file) }.OfType<string>().Distinct(Paths).ToArray();
    }

    private static string Fold(string name) => RepeatedSpaces.Replace(name, " ");
    private static string FoldFileName(string name) => Fold(Path.GetFileNameWithoutExtension(name)) + Path.GetExtension(name);

    private static string[] AliasNames(BatchDownloadPreviewItem file, string? semester)
    {
        string name = file.FileName;
        if (name != CourseBatchDownload.SafeName(name, "", 255, keepExtension: true) || Path.GetExtension(name) is not { Length: > 1 } ext)
            return [];
        string folded = FoldFileName(name);
        if (file.FolderMember is null && CoursePreferences.IsValidSemester(semester))
        {
            string suffix = " " + semester!.Remove(4, 1);
            string stem = folded[..^ext.Length];
            if (stem.EndsWith(suffix, StringComparison.Ordinal) &&
                Paths.Equals(stem[..^suffix.Length], Fold(file.Activity)))
                return [folded, stem[..^suffix.Length] + ext];
        }
        return [folded];
    }
}

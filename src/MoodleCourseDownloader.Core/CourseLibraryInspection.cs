using System.Security.Cryptography;
using System.Text.Json;

using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader.Core;

public enum CourseLibraryFileStatus
{
    Unconfigured, Missing, Current, LocalModified, ExistingUnknown, VersionUnknown,
    UpdateAvailable, Conflict, Unavailable, Ambiguous, NameVariant, ExistingElsewhere
}

public enum CourseLibraryTransferMode { Missing, Replace, KeepBoth, AgentMissing, AgentNewCopy }
public enum MoodleVersionComparison { Unknown, Same, PossibleChange, Changed }

public sealed record CourseLibraryFileState(string Key, string CategoryId, string? Directory, string? Path,
    CourseLibraryFileStatus Status, string Detail, MoodleFileVersion? RemoteVersion = null,
    string? LocalSha256 = null, CourseLibraryFileRecord? Record = null)
{
    public UiMessage? DisplayDetail { get; init; }
    public CourseLibraryLocalStamp? NameVariantStamp { get; init; }
    public CourseLibraryContentCheckResult? ContentCheck { get; init; }
    internal bool AllowAmbiguousCopy { get; init; }
    internal bool AllowObservation { get; init; }
    internal bool VerifiedZipMatch { get; init; }

    public bool CanKeepBoth => Status is CourseLibraryFileStatus.Conflict or CourseLibraryFileStatus.ExistingUnknown ||
        Status == CourseLibraryFileStatus.Ambiguous && AllowAmbiguousCopy ||
        Status == CourseLibraryFileStatus.NameVariant && ContentCheck?.Status == CourseLibraryContentStatus.Different;

    // Bind explicit decisions to the actual remote observation, local hash and destination, not a row number.
    public string DecisionToken => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        Key, CategoryId, Directory, Path, Status, RemoteVersion, LocalSha256, Record, AllowAmbiguousCopy,
        NameVariantStamp, ContentCheck
    })));

    public CourseLibraryTransferPlan? Plan(string? mode = null, string? decisionToken = null)
    {
        if (Directory is null || Path is null)
            return null;
        if (Status == CourseLibraryFileStatus.Missing && mode is null)
            return new(Key, Directory, Path, CourseLibraryTransferMode.Missing);
        if (!string.Equals(decisionToken, DecisionToken, StringComparison.Ordinal))
            return null;
        if (mode == "Replace" && Status == CourseLibraryFileStatus.UpdateAvailable && Record?.Sha256 is { } saved &&
            string.Equals(saved, LocalSha256, StringComparison.OrdinalIgnoreCase))
            return new(Key, Directory, Path, CourseLibraryTransferMode.Replace, saved, RemoteVersion);
        if (mode == "KeepBoth" && CanKeepBoth)
            return new(Key, Directory, Path, CourseLibraryTransferMode.KeepBoth,
                ExpectedVersion: ContentCheck?.Version ?? RemoteVersion);
        return null;
    }

    // Agent policy deliberately does not change the desktop's Replace/KeepBoth decisions.
    public CourseLibraryTransferPlan? PlanAgentDownload(bool newCopy) => newCopy
        ? Status == CourseLibraryFileStatus.UpdateAvailable && Directory is not null && Path is not null &&
          Record?.Sha256 is { } saved && string.Equals(saved, LocalSha256, StringComparison.OrdinalIgnoreCase) &&
          CourseLibraryInspector.Compare(Record.Version, RemoteVersion) == MoodleVersionComparison.Changed
            ? new(Key, Directory, Path, CourseLibraryTransferMode.AgentNewCopy, saved, RemoteVersion)
            : null
        : Plan() is { } missing ? missing with { Mode = CourseLibraryTransferMode.AgentMissing, ExpectedVersion = RemoteVersion } : null;
}

public sealed record CourseLibraryTransferPlan(string Key, string Directory, string Path, CourseLibraryTransferMode Mode,
    string? BaselineSha256 = null, MoodleFileVersion? ExpectedVersion = null)
{
    internal bool IsValidFor(BatchDownloadPreviewItem item) => Key == item.SelectionKey &&
        Enum.IsDefined(Mode) && CourseLibraryPaths.IsInDirectory(Path, Directory) &&
        (Mode is not (CourseLibraryTransferMode.Replace or CourseLibraryTransferMode.AgentNewCopy) ||
         BaselineSha256 is { Length: 64 } hash && hash.All(char.IsAsciiHexDigit)) &&
        (Mode != CourseLibraryTransferMode.AgentNewCopy || ExpectedVersion is not null);
}

public static class CourseLibraryInspector
{
    public static MoodleFileVersion? WithActivity(MoodleFileVersion? version, long? activityRevision) =>
        version is null ? activityRevision is null ? null : new(ActivityRevision: activityRevision)
            : version with { ActivityRevision = activityRevision ?? version.ActivityRevision };

    public static MoodleVersionComparison Compare(MoodleFileVersion? saved, MoodleFileVersion? current)
    {
        if (saved is null || current is null)
            return MoodleVersionComparison.Unknown;
        if (saved.StrongETag is { } oldTag && current.StrongETag is { } newTag)
        {
            if (!string.Equals(oldTag, newTag, StringComparison.Ordinal))
                return MoodleVersionComparison.Changed;
            return Different(saved.ContentLength, current.ContentLength) ? MoodleVersionComparison.PossibleChange : MoodleVersionComparison.Same;
        }
        if (Different(saved.ContentLength, current.ContentLength))
            return MoodleVersionComparison.Changed;
        if (Different(saved.ResourceRevision, current.ResourceRevision) || Different(saved.LastModified, current.LastModified) ||
            Different(saved.ActivityRevision, current.ActivityRevision))
            return MoodleVersionComparison.PossibleChange;
        // A timestamp/size that did not change is not proof that a file is byte-identical.
        return MoodleVersionComparison.Unknown;
    }

    private static bool Different<T>(T? oldValue, T? newValue) where T : struct =>
        oldValue is { } left && newValue is { } right && !EqualityComparer<T>.Default.Equals(left, right);

    public static IReadOnlyList<CourseLibraryFileState> Inspect(CourseLibrarySnapshot snapshot,
        IReadOnlyList<BatchDownloadPreviewItem> files, IReadOnlyDictionary<string, MoodleFileVersion> versions,
        CancellationToken token = default, IReadOnlyDictionary<string, string>? selectedCategories = null,
        CourseLibraryMatchScope? scope = null)
    {
        var matches = CourseLibraryMatching.Resolve(snapshot, files, scope, selectedCategories, token);
        var result = new List<CourseLibraryFileState>(files.Count);
        foreach (var file in files.Where(file => !file.PendingMetadata))
        {
            token.ThrowIfCancellationRequested();
            var (category, directory, path, record, matched, detail, stamp, keepBoth, observe) = matches[file.SelectionKey];
            var remote = WithActivity(file.ZipMember?.Version ?? versions.GetValueOrDefault(file.SelectionKey), file.ActivityRevision);
            CourseLibraryFileState State(CourseLibraryFileStatus status, UiMessage message, string? sha = null) =>
                new(file.SelectionKey, category, directory, path, status, UiStrings.Render(message), remote, sha, record)
            {
                DisplayDetail = message,
                NameVariantStamp = stamp, AllowAmbiguousCopy = keepBoth, AllowObservation = observe && file.ZipMember is null
            };
            if (file.ZipMember is { } zip && matched == CourseLibraryFileStatus.NameVariant && path is not null && stamp is not null)
            {
                try
                {
                    string? hash = stamp.Length == zip.Length ? CourseLibraryFileSystem.HashFile(path, token) : null;
                    var status = CourseLibraryLocalStamp.Read(directory!, path) != stamp ? CourseLibraryContentStatus.Changed :
                        string.Equals(hash, zip.Sha256, StringComparison.OrdinalIgnoreCase) ? CourseLibraryContentStatus.Same : CourseLibraryContentStatus.Different;
                    result.Add(State(matched, L("match.zipCompared"), hash) with { ContentCheck = new(status, remote) });
                }
                catch (Exception error) when (CourseLibraryFileSystem.IsPathError(error))
                {
                    result.Add(State(CourseLibraryFileStatus.Unavailable, L("match.unsafeFile")));
                }
                continue;
            }
            if (matched != CourseLibraryFileStatus.ExistingUnknown || path is null)
            {
                result.Add(State(matched, detail ?? L("match.undetermined")));
                continue;
            }
            try
            {
                var comparison = Compare(record?.Version, remote);
                bool remoteChanged = comparison is MoodleVersionComparison.Changed or MoodleVersionComparison.PossibleChange;
                if (record?.Sha256 is not { } savedHash)
                {
                    if (file.ZipMember is { } member)
                    {
                        // An explicit ZIP expansion already supplies the exact bytes. No extra Moodle request.
                        var before = CourseLibraryLocalStamp.Read(directory!, path);
                        string? hash = before.Length == member.Length ? CourseLibraryFileSystem.HashFile(path, token) : null;
                        if (CourseLibraryLocalStamp.Read(directory!, path) != before)
                            result.Add(State(CourseLibraryFileStatus.Unavailable, L("match.changing")));
                        else if (string.Equals(hash, member.Sha256, StringComparison.OrdinalIgnoreCase))
                            result.Add(State(CourseLibraryFileStatus.Current, L("match.zipShaSame"), hash)
                                with { VerifiedZipMatch = observe });
                        else
                            result.Add(State(CourseLibraryFileStatus.ExistingUnknown, L("match.zipNoBaseline"), hash));
                        continue;
                    }
                    result.Add(State(remoteChanged ? CourseLibraryFileStatus.Conflict : CourseLibraryFileStatus.ExistingUnknown,
                        remoteChanged ? L("match.changedNoBaseline") : L("match.existingNoBaseline")));
                    continue;
                }

                string local = CourseLibraryFileSystem.HashFile(path, token);
                if (file.ZipMember is { } currentMember && string.Equals(local, currentMember.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    // Current bytes suffice to skip an unnecessary copy, without changing an existing download baseline.
                    result.Add(State(CourseLibraryFileStatus.Current, L("match.zipShaSame"), local));
                    continue;
                }
                bool edited = !string.Equals(local, savedHash, StringComparison.OrdinalIgnoreCase);
                if (remoteChanged && edited)
                    result.Add(State(CourseLibraryFileStatus.Conflict, file.ZipMember is not null ?
                        L("match.localAndZipChanged") : L("match.localAndMoodleChanged"), local));
                else if (remoteChanged)
                    result.Add(State(CourseLibraryFileStatus.UpdateAvailable, file.ZipMember is not null ?
                        L("match.zipReplacement") : comparison == MoodleVersionComparison.Changed ?
                        L("match.moodleReplacement") : L("match.moodlePossibleReplacement"), local));
                else if (edited)
                    result.Add(State(CourseLibraryFileStatus.LocalModified, file.ZipMember is not null ?
                        L("match.keepZipLocal") : comparison == MoodleVersionComparison.Same ?
                        L("match.keepSameRemote") : L("match.keepUnconfirmedRemote"), local));
                else if (comparison == MoodleVersionComparison.Same)
                    result.Add(State(CourseLibraryFileStatus.Current, L("match.matchesBaseline"), local));
                else
                    result.Add(State(CourseLibraryFileStatus.VersionUnknown, L("match.noReliableVersion"), local));
            }
            catch (Exception error) when (CourseLibraryFileSystem.IsPathError(error))
            {
                result.Add(State(CourseLibraryFileStatus.Unavailable, L("match.unsafeLocation")));
            }
        }
        return result;
    }

    internal static string ConfiguredFilePath(string directory, BatchDownloadPreviewItem file, bool allowExistingOriginal)
    {
        string filename = CourseBatchDownload.SafeName(file.FileName, $"Moodle-{file.ActivityId}", 160, keepExtension: true);
        // Independently downloaded files can use the full basename rather than the app's save-name limit.
        if (allowExistingOriginal && filename != file.FileName &&
            file.FileName == CourseBatchDownload.SafeName(file.FileName, "", 255, keepExtension: true))
        {
            string original = System.IO.Path.Combine(directory, file.FileName);
            if (CourseLibraryPaths.IsInDirectory(original, directory) && CourseLibraryFileSystem.Exists(original))
                return original;
        }
        return System.IO.Path.Combine(directory, filename);
    }

    public static IEnumerable<CourseLibraryFileRecord> Observations(IEnumerable<CourseLibraryFileState> states) =>
        states.Where(state => state.AllowObservation && state.Status == CourseLibraryFileStatus.ExistingUnknown && state.Directory is not null &&
            state.Path is not null && (state.Record is null || state.Record is { Sha256: null, Version: null }) && state.RemoteVersion is not null)
        .Select(state => new CourseLibraryFileRecord(state.Key, state.Directory!, state.Path!, state.RemoteVersion, null));

    // Only exact, unambiguous matches whose actual bytes were checked may become a ZIP member baseline.
    public static IEnumerable<CourseLibraryFileRecord> VerifiedZipMatches(IEnumerable<CourseLibraryFileState> states) =>
        states.Where(state => state.VerifiedZipMatch && state.Status == CourseLibraryFileStatus.Current &&
            state.Directory is not null && state.Path is not null && state.LocalSha256 is not null && state.RemoteVersion is not null)
        .Select(state => new CourseLibraryFileRecord(state.Key, state.Directory!, state.Path!, state.RemoteVersion, state.LocalSha256));
}

internal static class CourseLibraryFileSystem
{
    internal static bool IsPathError(Exception error) => error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    internal static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return false; }
    }

    internal static void CheckDirectory(string directory, bool create)
    {
        directory = CourseLibraryPaths.NormalizeDirectory(directory);
        string root = Path.GetPathRoot(directory) ?? throw new IOException("Missing volume root.");
        if (!Directory.Exists(root))
            throw new IOException("Drive is not available.");
        var stack = new Stack<string>();
        for (string? current = directory; current is not null; current = Path.GetDirectoryName(current))
            stack.Push(current);
        while (stack.TryPop(out var current))
        {
            if (!Exists(current))
            {
                if (!create)
                    return; // A missing subdirectory on a real volume may be created only after approval.
                Directory.CreateDirectory(current);
            }
            var attributes = File.GetAttributes(current);
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Download folder is a file or link.");
        }
    }

    internal static void EnsureRegularFile(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("Download path is not a regular file.");
    }

    internal static string HashFile(string path, CancellationToken token)
    {
        EnsureRegularFile(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return HashStream(stream, token);
    }

    internal static string HashStream(Stream stream, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
        }
        token.ThrowIfCancellationRequested();
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}

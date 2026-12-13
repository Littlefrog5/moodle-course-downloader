using System.Security.Cryptography;
using System.Text;

using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader.Core;

public enum CourseZipExpansionStatus { Expanded, NeedsSource, Unavailable }
public sealed record CourseZipExpansionResult(BatchDownloadPreview Preview, CourseZipExpansionStatus Status,
    string Message, ProbeStatus? NetworkStatus = null)
{
    public UiMessage? DisplayMessage { get; init; }
}

internal readonly record struct CourseZipIdentity(long CourseId, long ActivityId, string Activity, long? Revision,
    string Key, string Name)
{
    internal static CourseZipIdentity For(BatchDownloadPreviewItem file) =>
        new(file.CourseId, file.ActivityId, file.Activity, file.ActivityRevision, file.SelectionKey, file.FileName);
}

internal sealed class CourseZipReviewCache
{
    private readonly object _gate = new();
    private readonly Dictionary<CourseZipIdentity, CourseZipSnapshot> _snapshots = [];

    internal CourseZipSnapshot? Find(BatchDownloadPreviewItem file)
    {
        lock (_gate) return _snapshots.GetValueOrDefault(CourseZipIdentity.For(file));
    }

    internal bool Remember(BatchDownloadPreviewItem file, CourseZipSnapshot snapshot)
    {
        var identity = CourseZipIdentity.For(file);
        lock (_gate)
        {
            var others = _snapshots.Where(pair => pair.Key.Key != identity.Key).Select(pair => pair.Value).ToArray();
            if (others.Sum(item => (long)item.ByteCount) + snapshot.ByteCount > CourseZipArchive.MaxCachedBytes ||
                others.Sum(item => item.Members.Count) + snapshot.Members.Count > CourseZipArchive.MaxCachedMembers)
                return false;
            RemoveKey(identity.Key);
            _snapshots[identity] = snapshot;
            return true;
        }
    }

    private void RemoveKey(string key)
    {
        foreach (var identity in _snapshots.Keys.Where(item => item.Key == key).ToArray()) _snapshots.Remove(identity);
    }

    internal void Forget(BatchDownloadPreviewItem file)
    {
        lock (_gate) _snapshots.Remove(CourseZipIdentity.For(file));
    }

    internal void Retain(long course, IReadOnlyList<MoodleCourseSection> sections)
    {
        var retained = sections.SelectMany(section => section.Items)
            .Select(item => (item.Id, item.Name, item.ContentRevision)).ToHashSet();
        lock (_gate)
            foreach (var key in _snapshots.Keys.Where(key => key.CourseId == course &&
                !retained.Contains((key.ActivityId, key.Activity, key.Revision))).ToArray()) _snapshots.Remove(key);
    }
}

public sealed partial class CourseBatchDownload
{
    private sealed record ZipExpansion(CourseZipState State, UiMessage Message, CourseZipSnapshot? Snapshot, PreparedFile[] Members);
    private readonly Dictionary<string, ZipExpansion> _zipExpansions = new(StringComparer.Ordinal);

    private sealed record ZipPayload(byte[]? Bytes, UiMessage Message, MoodleFileVersion? Version = null,
        bool FromMoodle = false, bool NeedsSource = false, ProbeStatus? NetworkStatus = null);

    public Task<CourseZipExpansionResult> ExpandZipFromLibraryAsync(int id, CourseLibrarySnapshot library,
        MoodleFileVersion? knownVersion = null, CourseReviewCache? cache = null, CancellationToken token = default) =>
        ExpandZipCoreAsync(id, (file, ct) => ReadKnownZipAsync(file.Preview, library, knownVersion, ct), cache, token);

    // Selecting a local file is an explicit user decision; it is a snapshot, never a claim of a current Moodle version.
    public Task<CourseZipExpansionResult> ExpandZipFromLocalAsync(int id, string path,
        CourseReviewCache? cache = null, CancellationToken token = default) => ExpandZipCoreAsync(id, async (_, ct) =>
        {
            var bytes = await ReadLocalZipAsync(path, ct).ConfigureAwait(false);
            return bytes is null ? new(null, L("zip.tooLarge")) :
                new(bytes, L("zip.manualSnapshot"));
        }, cache, token);

    // The caller must obtain consent before calling this; preparation/metadata inspection never calls it.
    public Task<CourseZipExpansionResult> ExpandZipFromMoodleAsync(int id, IReadOnlyList<MoodleCookie> cookies,
        CourseReviewCache? cache = null, CancellationToken token = default) => ExpandZipCoreAsync(id, async (file, ct) =>
        {
            var source = file.Preview;
            var result = await _client.ReadZipForReviewAsync(source, cookies, ct).ConfigureAwait(false);
            if (result.ContentTooLarge) return new(null, L("zip.tooLarge"));
            if (result is not { Status: ProbeStatus.Success, PreviewBytes: { } bytes })
                return new(null, L("zip.moodleReadFailed"), NetworkStatus: result.Status);
            if (!string.Equals(result.FileName, source.FileName, StringComparison.OrdinalIgnoreCase))
                return new(null, L("zip.nameChanged"));
            return new(bytes, L("zip.moodleSnapshot"), result.Version, true);
        }, cache, token);

    private async Task<CourseZipExpansionResult> ExpandZipCoreAsync(int id,
        Func<PreparedFile, CancellationToken, Task<ZipPayload>> read, CourseReviewCache? cache, CancellationToken token)
    {
        BeginWork();
        try
        {
            token.ThrowIfCancellationRequested();
            if (_confirmedFiles is not null) throw new InvalidOperationException("This batch has already been confirmed.");
            var file = BasePreparedFiles().SingleOrDefault(item => item.Preview.Id == id && item.Preview.ZipState is not null)
                ?? throw new ArgumentException("ZIP is not part of the prepared list.", nameof(id));
            var parent = file.Preview;
            CourseZipExpansionResult Finish(CourseZipExpansionStatus status, UiMessage message, ProbeStatus? networkStatus = null) =>
                new(Preview(cache, provisional: true), status, UiStrings.Render(message), networkStatus) { DisplayMessage = message };
            CourseZipExpansionResult Reject(UiMessage message, ProbeStatus? networkStatus = null)
            {
                token.ThrowIfCancellationRequested();
                // A failed refresh must not discard the previous verified snapshot or the user's selections.
                if (_zipExpansions.GetValueOrDefault(parent.SelectionKey) is { Snapshot: not null } previous)
                {
                    var warning = L("zip.keptPrevious", message, previous.Members.Length);
                    _zipExpansions[parent.SelectionKey] = previous with { Message = warning };
                    return Finish(CourseZipExpansionStatus.Unavailable, warning, networkStatus);
                }
                cache?.ZipReviews.Forget(parent);
                _zipExpansions[parent.SelectionKey] = new(CourseZipState.Unavailable, message, null, []);
                return Finish(CourseZipExpansionStatus.Unavailable, message, networkStatus);
            }
            if (CourseZipArchive.UnsupportedName(parent.FileName) is { } unsupported) return Reject(unsupported);
            try
            {
                ZipPayload payload = await read(file, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (payload.NeedsSource) return Finish(CourseZipExpansionStatus.NeedsSource, payload.Message);
                if (payload.Bytes is not { } bytes) return Reject(payload.Message, payload.NetworkStatus);
                var snapshot = await CourseZipArchive.ReadAsync(parent.FileName, bytes, payload.Message,
                    payload.Version, payload.FromMoodle, token).ConfigureAwait(false);
                var others = _zipExpansions.Where(pair => pair.Key != parent.SelectionKey).Select(pair => pair.Value.Snapshot).OfType<CourseZipSnapshot>();
                if (others.Sum(item => (long)item.ByteCount) + snapshot.ByteCount > CourseZipArchive.MaxCachedBytes ||
                    others.Sum(item => item.Members.Count) + snapshot.Members.Count > CourseZipArchive.MaxCachedMembers)
                    return Reject(L("zip.batchLimit"));
                token.ThrowIfCancellationRequested();
                if (cache is not null && !cache.ZipReviews.Remember(parent, snapshot))
                    return Reject(L("zip.cacheLimit"));
                RestoreZip(file, snapshot);
                return Finish(CourseZipExpansionStatus.Expanded, _zipExpansions[parent.SelectionKey].Message);
            }
            catch (CourseZipException error) { return Reject(error.DisplayMessage); }
            catch (Exception error) when (error is IOException or InvalidDataException or NotSupportedException or
                ArgumentException or UnauthorizedAccessException)
            {
                return Reject(L("zip.unreadable"));
            }
        }
        finally { Volatile.Write(ref _running, 0); }
    }

    private static async Task<ZipPayload> ReadKnownZipAsync(BatchDownloadPreviewItem file, CourseLibrarySnapshot library,
        MoodleFileVersion? knownVersion, CancellationToken token)
    {
        string key = file.SelectionKey;
        bool oversized = false;
        bool OtherOwner(string path) => library.Files.Any(record => record.Key != key && string.Equals(record.Path, path, StringComparison.OrdinalIgnoreCase)) ||
            library.TemporaryDownloads.Any(record => record.Key != key && string.Equals(record.Path, path, StringComparison.OrdinalIgnoreCase));
        var current = CourseLibraryInspector.WithActivity(knownVersion, file.ActivityRevision);
        foreach (var record in library.Files.Where(record => record.Key == key && record.Sha256 is not null))
        {
            token.ThrowIfCancellationRequested();
            if (OtherOwner(record.Path) || CourseLibraryInspector.Compare(record.Version, current) is
                MoodleVersionComparison.Changed or MoodleVersionComparison.PossibleChange) continue;
            try
            {
                byte[]? bytes = await ReadLocalZipAsync(record.Path, token).ConfigureAwait(false);
                if (bytes is null) { oversized = true; continue; }
                if (string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), record.Sha256, StringComparison.OrdinalIgnoreCase))
                    return new(bytes, L("zip.verifiedLocalSnapshot"));
            }
            catch (Exception error) when (CourseLibraryFileSystem.IsPathError(error)) { }
        }
        foreach (var earlier in library.TemporaryDownloads.Where(record => record.Key == key))
        {
            if (OtherOwner(earlier.Path) || library.Files.Any(record => record.Sha256 is not null &&
                string.Equals(record.Path, earlier.Path, StringComparison.OrdinalIgnoreCase))) continue;
            try
            {
                byte[]? bytes = await ReadLocalZipAsync(earlier.Path, token).ConfigureAwait(false);
                if (bytes is not null) return new(bytes, L("zip.priorLocalSnapshot"));
                oversized = true;
            }
            catch (Exception error) when (CourseLibraryFileSystem.IsPathError(error)) { }
        }
        return oversized ? new(null, L("zip.localTooLarge")) :
            new(null, L("zip.noVerifiedSource"), NeedsSource: true);
    }

    private static async Task<byte[]?> ReadLocalZipAsync(string path, CancellationToken token)
    {
        string full = Path.GetFullPath(path);
        if (!CourseZipArchive.IsZip(full)) throw new CourseZipException(L("zip.chooseFileOnly"));
        CourseLibraryFileSystem.CheckDirectory(Path.GetDirectoryName(full)!, create: false);
        CourseLibraryFileSystem.EnsureRegularFile(full);
        await using var source = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await CourseZipArchive.ReadBoundedAsync(source, source.Length, token).ConfigureAwait(false);
    }

    private void RestoreZip(PreparedFile parent, CourseZipSnapshot snapshot)
    {
        var file = parent.Preview;
        var prior = _zipExpansions.GetValueOrDefault(file.SelectionKey)?.Members.ToDictionary(item => item.Preview.SelectionKey) ?? [];
        var children = snapshot.Members.Select(member =>
        {
            // Hash the parent key and complete entry path. Identically named files in different folders/ZIPs remain independent.
            string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(file.SelectionKey + "\n" + member.Path.ToUpperInvariant())));
            string key = FormattableString.Invariant($"{file.CourseId}:{file.ActivityId}:zip:{digest}");
            string[] subfolders = member.Path.Split('/')[..^1];
            string archiveStem = Path.GetFileNameWithoutExtension(file.FileName);
            var folder = parent.Activity.Item with { Module = "folder" };
            var context = (parent.FolderFile?.Subfolders ?? []).Append(archiveStem).Concat(subfolders).ToArray();
            var assessment = CourseMaterialClassifier.Assess(file.Course, folder, file.Section, member.FileName, context);
            var child = new BatchDownloadPreviewItem(prior.TryGetValue(key, out var existing) ? existing.Preview.Id : ++_nextFileId,
                file.Course, file.Section, string.Join(" / ", new[] { file.SourceFolder, file.FileName }.OfType<string>().Concat(subfolders)),
                file.Activity, member.FileName, assessment)
            {
                SelectionKey = key, CourseId = file.CourseId, ActivityId = file.ActivityId,
                ActivityRevision = file.ActivityRevision, ZipMember = member
            };
            return new PreparedFile(child, parent.Activity, null) { ZipSnapshot = snapshot };
        }).ToArray();
        _zipExpansions[file.SelectionKey] = new(CourseZipState.Expanded,
            L("zip.expandedSnapshot", snapshot.Description, children.Length), snapshot, children);
    }

    private IEnumerable<PreparedFile> WithZipMembers(PreparedFile file)
    {
        if (_zipExpansions.TryGetValue(file.Preview.SelectionKey, out var expansion))
        {
            yield return file with
            {
                Preview = file.Preview with { ZipState = expansion.State, ZipMessage = UiStrings.Render(expansion.Message), ZipDisplayMessage = expansion.Message },
                ZipSnapshot = expansion.Snapshot is { FromMoodle: true } remote ? remote : null
            };
            foreach (var member in expansion.Members) yield return member;
        }
        else yield return file;
    }

    public async Task<MoodleCourseFileResult?> PreviewZipMemberAsync(BatchDownloadPreviewItem item, CancellationToken token = default,
        bool allowOffice = false)
    {
        var source = PreparedFiles().FirstOrDefault(source => source.Preview.Id == item.Id &&
            source.Preview.SelectionKey == item.SelectionKey && source.Preview.ZipMember == item.ZipMember);
        return source is { Preview.ZipMember: { } member, ZipSnapshot: { } snapshot }
            ? await snapshot.PreviewMemberAsync(member, token, allowOffice).ConfigureAwait(false) : null;
    }

    private Task<MoodleCourseFileResult> ReadPreparedSourceAsync(PreparedFile source, IReadOnlyList<MoodleCookie> cookies,
        Stream target, CancellationToken token) => source switch
        {
            { ZipSnapshot: { } snapshot, Preview.ZipMember: { } zip } => snapshot.CopyMemberAsync(zip, target, token),
            { ZipSnapshot: { FromMoodle: true } original } => original.CopyOriginalAsync(source.Preview.FileName, target, token),
            { FolderFile: { } folder } => _client.DownloadFolderFileAsync(folder, cookies, target, token),
            _ => _client.DownloadCourseFileAsync(source.Activity.Item.Id, cookies, target, token)
        };
}

public sealed partial class MoodleClient
{
    internal Task<MoodleCourseFileResult> ReadZipForReviewAsync(BatchDownloadPreviewItem item,
        IReadOnlyList<MoodleCookie> cookies, CancellationToken token) => item.FolderMember is { } folder
        ? ReadFolderFileAsync(folder, cookies, ReadZipResponseAsync, TimeSpan.FromMinutes(2), token)
        : ReadCourseFileAsync(item.ActivityId, cookies, ReadZipResponseAsync, TimeSpan.FromMinutes(2), token);

    private static async Task<MoodleCourseFileResult> ReadZipResponseAsync(HttpResponseMessage response, string name, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > CourseZipArchive.MaxArchiveBytes)
            return new(ProbeStatus.Success, name) { ContentTooLarge = true };
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        byte[]? bytes = await CourseZipArchive.ReadBoundedAsync(stream, response.Content.Headers.ContentLength, token).ConfigureAwait(false);
        return new(ProbeStatus.Success, name, bytes) { ContentTooLarge = bytes is null };
    }
}

using System.Security.Cryptography;
using System.Text;

namespace MoodleCourseDownloader.Core;

public sealed record DeepOrganizeAttachmentResult(string? RelativePath = null, DeepOrganizeAttachmentStamp? Stamp = null, string? Issue = null);

public static class DeepOrganizeSources
{
    public const int MaxAttachmentBytes = 32 * 1024 * 1024;
    public const int MaxTaskAttachmentBytes = 64 * 1024 * 1024;

    public static bool IsEligible(BatchDownloadPreviewItem file) => !file.PendingMetadata && file.CourseId > 0 && file.ActivityId > 0 &&
        !string.IsNullOrWhiteSpace(file.SelectionKey) && !string.IsNullOrWhiteSpace(file.FileName) &&
        file.ZipState is null && !string.Equals(Path.GetExtension(file.FileName), ".zip", StringComparison.OrdinalIgnoreCase);

    public static string? AutomaticReason(BatchDownloadPreviewItem file) => file.Assessment.Classification.ReviewReason switch
    {
        CourseMaterialReviewReason.InsufficientEvidence => "insufficient_evidence",
        CourseMaterialReviewReason.ConflictingEvidence => "conflicting_evidence",
        _ => null
    };

    public static bool IsAutomatic(BatchDownloadPreviewItem file, CourseLibrarySnapshot library) => IsEligible(file) &&
        !library.Overrides.ContainsKey(file.SelectionKey) && AutomaticReason(file) is not null;

    public static DeepOrganizeSourceStamp Capture(BatchDownloadPreviewItem file, MoodleFileVersion? knownVersion,
        string? originalOverride, CourseCategoryEditStamp editStamp) => new(file.CourseId, file.SelectionKey, file.ActivityId,
            file.ActivityRevision, file.FileName, file.Activity, file.Section, file.SourceFolder, file.ZipMember?.Path,
            file.ZipMember?.Sha256, knownVersion, originalOverride, editStamp, FolderMemberIdentity: MemberIdentity(file));

    public static bool Matches(DeepOrganizeSourceStamp stamp, BatchDownloadPreviewItem file, MoodleFileVersion? knownVersion) =>
        IsEligible(file) && Capture(file, knownVersion, stamp.OriginalOverride, stamp.EditStamp) == stamp with { Attachment = null };

    // Use the source identity available in a cached preview, not a transient local-file probe or classification.
    public static string MarkSignature(BatchDownloadPreviewItem file) => Convert.ToHexString(SHA256.HashData(
        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(Capture(file, null, null, default), DeepOrganizeProtocol.Json)));

    private static string? MemberIdentity(BatchDownloadPreviewItem file) => file.FolderMember is { } member
        ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(member.Url.AbsoluteUri + "\n" + string.Join('\n', member.Subfolders))))
        : null;

    public static string DataText(string text, int limit = 512)
    {
        // Metadata is descriptive data, never a filename to open or syntax in the prompt.
        var builder = new StringBuilder(Math.Min(text.Length, limit));
        foreach (var rune in text.EnumerateRunes())
        {
            if (builder.Length + rune.Utf16SequenceLength > limit) { builder.Append('…'); break; }
            if (Rune.IsControl(rune)) builder.Append(' ');
            else builder.Append(rune.ToString());
        }
        return builder.ToString().Trim();
    }

    public static async Task<DeepOrganizeAttachmentResult> CopyVerifiedAsync(BatchDownloadPreviewItem file, CourseLibrarySnapshot library,
        MoodleFileVersion? knownVersion, CourseBatchDownload job, string jobDirectory, string itemId, long remainingBudget,
        CancellationToken token = default)
    {
        if (!IsEligible(file) || CoursePreviewApplication.ExtensionFor(file.FileName) is not { } extension || itemId is not { Length: > 0 and <= 64 } ||
            itemId.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-')) return Skipped("unsupported");
        long limit = Math.Min(MaxAttachmentBytes, remainingBudget);
        if (limit <= 0) return Skipped("size");
        try
        {
            token.ThrowIfCancellationRequested();
            string? localPath = null;
            string hash;
            MoodleCourseFileResult? checkedFile;
            if (file.ZipMember is { } zip)
            {
                if (zip.Length <= 0 || zip.Length > limit) return Skipped("size");
                hash = zip.Sha256;
                checkedFile = await job.PreviewZipMemberAsync(file, token, allowOffice: true).ConfigureAwait(false);
            }
            else
            {
                // Do not use the normal preview's alias, temporary download or remote fallbacks.
                var matches = library.Files.Where(record => record.Key == file.SelectionKey && record.Sha256 is not null &&
                    SameKnownVersion(record.Version, knownVersion)).Take(2).ToArray();
                if (matches.Length != 1) return Skipped("unverified");
                var record = matches[0];
                localPath = record.Path;
                hash = record.Sha256!;
                using var stream = OpenOriginal(localPath);
                if (stream.Length <= 0 || stream.Length > limit) return Skipped("size");
                checkedFile = await MoodleClient.ReadPreviewBytesAsync(stream, file.FileName, stream.Length, token, allowOffice: true)
                    .ConfigureAwait(false);
            }

            if (checkedFile is not { PreviewBytes: { } bytes, PreviewExtension: { } actual } || extension != actual)
                return Skipped("unverified");
            if (bytes.Length <= 0 || bytes.Length > limit) return Skipped("size");
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), hash, StringComparison.OrdinalIgnoreCase))
                return Skipped("unverified");
            token.ThrowIfCancellationRequested();
            return Stage(jobDirectory, itemId, extension, bytes, new(localPath, hash, bytes.Length));
        }
        catch (Exception error) when (DeepOrganizeExchange.IsFileError(error) || error is InvalidDataException)
        {
            return Skipped("unverified");
        }
    }

    private static DeepOrganizeAttachmentResult Stage(string root, string itemId, string extension, byte[] bytes,
        DeepOrganizeAttachmentStamp stamp)
    {
        string directory = Path.Combine(root, "attachments");
        CourseLibraryFileSystem.CheckDirectory(directory, create: true);
        string leaf = itemId + extension;
        DeepOrganizeRegistry.WriteAtomic(Path.Combine(directory, leaf), bytes, replace: false);
        return new("attachments/" + leaf, stamp);
    }

    // Only called after the desktop host has confirmed this exact missing subset with the user.
    public static async Task<DeepOrganizeAttachmentResult> FetchCopyAsync(MoodleClient client, IReadOnlyList<MoodleCookie> cookies,
        BatchDownloadPreviewItem file, MoodleFileVersion? knownVersion, string jobDirectory, string itemId,
        long remainingBudget, CancellationToken token)
    {
        if (file.ZipMember is not null || !IsEligible(file) || CoursePreviewApplication.ExtensionFor(file.FileName) is not { } ext ||
            itemId is not { Length: > 0 and <= 64 } || itemId.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')) return Skipped("unsupported");
        if (remainingBudget <= 0 || knownVersion?.ContentLength > Math.Min(MaxAttachmentBytes, remainingBudget)) return Skipped("size");
        try
        {
            token.ThrowIfCancellationRequested();
            var result = file.FolderMember is { } member
                ? await client.PreviewFolderFileAsync(member, cookies, token, allowOffice: true).ConfigureAwait(false)
                : await client.PreviewCourseFileAsync(file.ActivityId, cookies, token, allowOffice: true).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (result.Status == ProbeStatus.AuthenticationRequired) return Skipped("login");
            if (result.Status != ProbeStatus.Success) return Skipped("network");
            if (result.PreviewTooLarge || result.PreviewBytes?.LongLength > remainingBudget) return Skipped("size");
            if (result.FileName != file.FileName || result.Version is not { } version ||
                CourseLibraryInspector.Compare(knownVersion, version) is MoodleVersionComparison.Changed or MoodleVersionComparison.PossibleChange ||
                knownVersion?.ResourceRevision is { } revision && version.ResourceRevision is { } remote && revision != remote ||
                knownVersion?.LastModified is { } modified && version.LastModified is { } date && modified != date) return Skipped("changed");
            if (result.PreviewExtension != ext || result.PreviewBytes is not { Length: > 0 and <= MaxAttachmentBytes } bytes ||
                version.ContentLength is { } length && bytes.LongLength != length) return Skipped("invalid");
            return Stage(jobDirectory, itemId, ext, bytes, new(null, Convert.ToHexString(SHA256.HashData(bytes)), bytes.Length, version));
        }
        catch (Exception error) when (DeepOrganizeExchange.IsFileError(error) || error is InvalidDataException)
        { return Skipped("write"); }
    }

    // A Moodle copy has no durable original on disk. Verify its registered, immutable task bytes instead.
    // Local and ZIP originals still undergo their own check before applying any recommendation.
    public static bool CheckContent(DeepOrganizeJob job, string directory)
    {
        long remaining = MaxTaskAttachmentBytes;
        try
        {
            foreach (var item in job.Manifest.Items)
            {
                if (!job.Sources.TryGetValue(item.ItemId, out var source) || source.Attachment is not { } stamp ||
                    stamp.Length is <= 0 or > MaxAttachmentBytes || (remaining -= stamp.Length) < 0 ||
                    CoursePreviewApplication.ExtensionFor(source.FileName) is not { } extension ||
                    item.ItemId is not { Length: > 0 and <= 64 } || item.ItemId.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-') ||
                    item.Attachment != "attachments/" + item.ItemId + extension) return false;
                using var stream = OpenOriginal(Path.Combine(directory, item.Attachment));
                if (stream.Length != stamp.Length || !string.Equals(Convert.ToHexString(SHA256.HashData(stream)), stamp.Sha256,
                    StringComparison.OrdinalIgnoreCase)) return false;
            }
            return job.Manifest.Items.Length > 0 && job.AttachmentIssues.Count == 0;
        }
        catch (Exception error) when (DeepOrganizeExchange.IsFileError(error) || error is InvalidDataException) { return false; }
    }

    public static async Task<bool> VerifyAttachmentSourceAsync(BatchDownloadPreviewItem file, DeepOrganizeAttachmentStamp stamp,
        CourseBatchDownload job, CancellationToken token = default)
    {
        if (stamp.Length is <= 0 or > MaxAttachmentBytes) return false;
        try
        {
            string hash;
            if (stamp.LocalPath is { } path)
            {
                using var source = OpenOriginal(path);
                if (source.Length != stamp.Length) return false;
                hash = Convert.ToHexString(await SHA256.HashDataAsync(source, token).ConfigureAwait(false));
            }
            else
            {
                if (file.ZipMember is not { } member || member.Length != stamp.Length || member.Sha256 != stamp.Sha256) return false;
                var result = await job.PreviewZipMemberAsync(file, token, allowOffice: true).ConfigureAwait(false);
                if (result?.PreviewBytes is not { } bytes || bytes.Length != stamp.Length) return false;
                hash = Convert.ToHexString(SHA256.HashData(bytes));
            }
            return string.Equals(hash, stamp.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (DeepOrganizeExchange.IsFileError(error) || error is InvalidDataException) { return false; }
    }

    private static bool SameKnownVersion(MoodleFileVersion? saved, MoodleFileVersion? current) =>
        CourseLibraryInspector.Compare(saved, current) == MoodleVersionComparison.Same &&
        (saved!.ActivityRevision is null || current!.ActivityRevision is null || saved.ActivityRevision == current.ActivityRevision) &&
        (saved.ResourceRevision is null || current!.ResourceRevision is null || saved.ResourceRevision == current.ResourceRevision) &&
        (saved.LastModified is null || current!.LastModified is null || saved.LastModified == current.LastModified);

    private static FileStream OpenOriginal(string path)
    {
        string directory = Path.GetDirectoryName(path) ?? throw new IOException();
        if (!CourseLibraryPaths.IsInDirectory(path, directory)) throw new IOException();
        CourseLibraryFileSystem.CheckDirectory(directory, create: false);
        CourseLibraryFileSystem.EnsureRegularFile(path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private static DeepOrganizeAttachmentResult Skipped(string code) => new(Issue: "deep.attachment." + code);
}

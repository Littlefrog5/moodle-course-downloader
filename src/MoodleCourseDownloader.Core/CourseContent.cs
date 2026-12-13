namespace MoodleCourseDownloader.Core;

public sealed record MoodleCourseItem(long Id, string Name, string Module, Uri Url)
{
    public long? ContentRevision { get; init; }
    public bool IsFile => Module == "resource";
    public bool IsFolder => Module == "folder";
    public bool CanBatchDownload => IsFile || IsFolder;
}

public sealed record MoodleCourseSection(string Name, IReadOnlyList<MoodleCourseItem> Items);

public sealed record MoodleDirectoryResult(ProbeStatus Status, IReadOnlyList<MoodleCourseSection>? Sections = null);

public sealed record MoodleFolderFile(Uri Url, string FileName, IReadOnlyList<string> Subfolders);

public sealed record MoodleFolderResult(ProbeStatus Status, IReadOnlyList<MoodleFolderFile>? Files = null);

public sealed record MoodleCourseFileResult(
    ProbeStatus Status,
    string? FileName = null,
    byte[]? PreviewBytes = null,
    string? PreviewExtension = null,
    bool PreviewTooLarge = false)
{
    public MoodleFileVersion? Version { get; init; }
    internal string? ContentSha256 { get; init; }
    internal bool ContentTooLarge { get; init; }
}

public sealed record MoodleFileVersion(
    string? StrongETag = null,
    DateTimeOffset? LastModified = null,
    long? ContentLength = null,
    long? ResourceRevision = null,
    long? ActivityRevision = null);

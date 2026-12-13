using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader.Core;

public enum CourseZipState { Available, Expanded, Unavailable }

// A member is identified by the source ZIP and its full entry name, not by the basename or a Moodle resource ID.
public sealed record CourseZipMember(string ArchiveName, string Path, string FileName, long Length, string Sha256)
{
    public MoodleFileVersion Version => new(StrongETag: $"\"zip-sha256:{Sha256}\"", ContentLength: Length);
}

internal sealed class CourseZipSnapshot(byte[] bytes, IReadOnlyList<CourseZipMember> members,
    UiMessage description, MoodleFileVersion? downloadedVersion, bool fromMoodle)
{
    private readonly byte[] _bytes = bytes;
    internal IReadOnlyList<CourseZipMember> Members { get; } = Array.AsReadOnly(members.ToArray());
    internal UiMessage Description { get; } = description;
    internal MoodleFileVersion? DownloadedVersion { get; } = downloadedVersion;
    internal bool FromMoodle { get; } = fromMoodle;
    internal int ByteCount => _bytes.Length;

    internal async Task<MoodleCourseFileResult> CopyMemberAsync(CourseZipMember member, Stream destination, CancellationToken token)
    {
        using var input = new MemoryStream(_bytes, writable: false);
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        var entry = archive.Entries.Single(entry => CourseZipArchive.NormalizedPath(entry.FullName) == member.Path);
        // Never extract using an entry's filesystem path. Only stream the approved member into the existing save pipeline.
        string hash = await CourseZipArchive.ReadEntryAsync(entry, destination, token).ConfigureAwait(false);
        if (hash != member.Sha256 || entry.Length != member.Length)
            throw new IOException("ZIP member did not match its review snapshot.");
        return new(ProbeStatus.Success, member.FileName) { Version = member.Version };
    }

    internal async Task<MoodleCourseFileResult> PreviewMemberAsync(CourseZipMember member, CancellationToken token, bool allowOffice)
    {
        using var input = new MemoryStream(_bytes, writable: false);
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        var entry = archive.Entries.Single(entry => CourseZipArchive.NormalizedPath(entry.FullName) == member.Path);
        await using var stream = entry.Open();
        return await MoodleClient.ReadPreviewBytesAsync(stream, member.FileName, member.Length, token, allowOffice).ConfigureAwait(false);
    }

    internal async Task<MoodleCourseFileResult> CopyOriginalAsync(string name, Stream destination, CancellationToken token)
    {
        await destination.WriteAsync(_bytes, token).ConfigureAwait(false);
        return new(ProbeStatus.Success, name) { Version = DownloadedVersion };
    }
}

// Compressed payloads live only in the current identity's in-memory review cache. No archive bodies or extracted
// files are persisted in the catalog cache and no tools from these archives are run.
public static class CourseZipArchive
{
    public const int MaxArchiveBytes = 64 * 1024 * 1024;
    public const int MaxMemberBytes = 64 * 1024 * 1024;
    public const int MaxExpandedBytes = 128 * 1024 * 1024;
    public const int MaxEntries = 512;
    internal const int MaxCachedBytes = 192 * 1024 * 1024;
    internal const int MaxCachedMembers = 5_000;

    private static readonly HashSet<string> Courseware = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".ppt", ".pptx", ".doc", ".docx", ".xls", ".xlsx", ".odt", ".odp", ".ods", ".rtf",
        ".txt", ".md", ".csv", ".tsv", ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".svg",
        ".c", ".cpp", ".h", ".hpp", ".cs", ".java", ".py", ".asm", ".sql", ".ipynb", ".drawio"
    };

    private static readonly HashSet<string> Archives = new(StringComparer.OrdinalIgnoreCase)
        { ".zip", ".rar", ".7z", ".tar", ".gz", ".bz2", ".xz", ".iso", ".img", ".vhd", ".vmdk" };

    internal static bool IsZip(string name) => string.Equals(System.IO.Path.GetExtension(name), ".zip", StringComparison.OrdinalIgnoreCase);

    internal static UiMessage? UnsupportedName(string name) => name.Contains("MASM", StringComparison.OrdinalIgnoreCase) &&
        (name.Contains("WIN7", StringComparison.OrdinalIgnoreCase) || name.Contains("tool", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("setup", StringComparison.OrdinalIgnoreCase)) ? L("zip.toolsUnsupported") : null;

    internal static string NormalizedPath(string path) => path.Replace('\\', '/');

    internal static async Task<byte[]?> ReadBoundedAsync(Stream stream, long? length, CancellationToken token)
    {
        if (length > MaxArchiveBytes) return null;
        using var buffer = new MemoryStream(length is >= 0 and <= MaxArchiveBytes ? (int)length.Value : 0);
        byte[] chunk = new byte[81920];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int size = await stream.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, MaxArchiveBytes - buffer.Length + 1)), token)
                .ConfigureAwait(false);
            if (size == 0) break;
            if (buffer.Length + size > MaxArchiveBytes) return null;
            buffer.Write(chunk, 0, size);
        }
        if (length is not null && buffer.Length != length) throw new IOException("Incomplete ZIP payload.");
        return buffer.ToArray();
    }

    private static void CheckDirectoryBounds(byte[] payload)
    {
        // Preflight the standard ZIP directory trailer before materializing entry objects. ZIP64 and split ZIPs are
        // unnecessary within the small courseware limits; hand them back to the user without expanding.
        ReadOnlySpan<byte> bytes = payload;
        for (int offset = bytes.Length - 22; offset >= Math.Max(0, bytes.Length - 22 - ushort.MaxValue); --offset)
        {
            var footer = bytes[offset..];
            if (BinaryPrimitives.ReadUInt32LittleEndian(footer) != 0x06054b50 ||
                BinaryPrimitives.ReadUInt16LittleEndian(footer[20..]) != footer.Length - 22) continue;
            int count = BinaryPrimitives.ReadUInt16LittleEndian(footer[10..]);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(footer[12..]);
            uint start = BinaryPrimitives.ReadUInt32LittleEndian(footer[16..]);
            if (BinaryPrimitives.ReadUInt32LittleEndian(footer[4..]) != 0 ||
                BinaryPrimitives.ReadUInt16LittleEndian(footer[8..]) != count || count > MaxEntries ||
                size > 4 * 1024 * 1024 || (long)start + size > offset)
                throw new CourseZipException(L("zip.directoryLimit"));
            return;
        }
        throw new CourseZipException(L("zip.directoryUnreadable"));
    }

    internal static async Task<CourseZipSnapshot> ReadAsync(string name, byte[] payload, UiMessage description,
        MoodleFileVersion? version, bool fromMoodle, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (payload.Length > MaxArchiveBytes) throw new CourseZipException(L("zip.tooLarge"));
        CheckDirectoryBounds(payload);
        using var input = new MemoryStream(payload, writable: false);
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        if (archive.Entries.Count > MaxEntries) throw new CourseZipException(L("zip.tooManyEntries"));
        var candidates = new List<(ZipArchiveEntry Entry, string Path, string Name)>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            string path = NormalizedPath(entry.FullName);
            bool directory = path.EndsWith('/');
            string[] segments = path.TrimEnd('/').Split('/');
            // Validate even directory entries, including Windows special names and non-regular entry types.
            if (path.Length is 0 or > 2048 || segments.Length > 32 || segments.Any(segment => !ValidSegment(segment)) ||
                !paths.Add(path.TrimEnd('/')) || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new CourseZipException(L("zip.unsafePaths"));
            int unixType = (entry.ExternalAttributes >> 16) & 0xf000;
            if (unixType != 0 && unixType != (directory ? 0x4000 : 0x8000))
                throw new CourseZipException(L("zip.nonRegularFiles"));
            if (entry.IsEncrypted) throw new CourseZipException(L("zip.encrypted"));
            if (directory)
            {
                if (entry.Length != 0) throw new CourseZipException(L("zip.directoryEntryInvalid"));
                continue;
            }
            string filename = segments[^1];
            string extension = System.IO.Path.GetExtension(filename);
            if (Archives.Contains(extension)) throw new CourseZipException(L("zip.nestedArchives"));
            if (!Courseware.Contains(extension)) throw new CourseZipException(L("zip.nonCourseware"));
            if (entry.Length < 0 || entry.Length > MaxMemberBytes || entry.Length > MaxExpandedBytes - total)
                throw new CourseZipException(L("zip.expansionLimit"));
            total += entry.Length;
            candidates.Add((entry, path, filename));
        }
        if (candidates.Count == 0) throw new CourseZipException(L("zip.noMaterials"));

        var members = new List<CourseZipMember>(candidates.Count);
        foreach (var (entry, path, filename) in candidates)
            members.Add(new(name, path, filename, entry.Length, await ReadEntryAsync(entry, null, token).ConfigureAwait(false)));
        token.ThrowIfCancellationRequested();
        return new(payload, members, description, version, fromMoodle);
    }

    private static bool ValidSegment(string segment) => segment is { Length: > 0 and <= 255 } &&
        segment is not ("." or "..") && !segment.EndsWith(' ') && !segment.EndsWith('.') &&
        !segment.Any(c => char.IsControl(c) || c is '<' or '>' or ':' or '"' or '|' or '?' or '*') &&
        CourseLibraryPaths.IsValidCategoryName(segment.Length <= 76 ? segment : segment[..76].TrimEnd(' ', '.'));

    // .NET exposes the central-directory CRC; verify it and the actual streamed size, rather than trusting metadata alone.
    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(value =>
    {
        uint crc = (uint)value;
        for (int i = 0; i < 8; ++i) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        return crc;
    }).ToArray();

    internal static async Task<string> ReadEntryAsync(ZipArchiveEntry entry, Stream? destination, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var source = entry.Open();
        byte[] buffer = new byte[81920];
        long total = 0;
        uint crc = uint.MaxValue;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int count = await source.ReadAsync(buffer, token).ConfigureAwait(false);
            if (count == 0) break;
            total += count;
            if (total > entry.Length || total > MaxMemberBytes) throw new CourseZipException(L("zip.invalidExpandedSize"));
            hash.AppendData(buffer.AsSpan(0, count));
            for (int i = 0; i < count; ++i) crc = (crc >> 8) ^ CrcTable[(crc ^ buffer[i]) & 0xff];
            if (destination is not null) await destination.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
        }
        if (total != entry.Length || ~crc != entry.Crc32) throw new CourseZipException(L("zip.integrityFailed"));
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}

internal sealed class CourseZipException(UiMessage displayMessage) : IOException(UiStrings.Render(displayMessage))
{
    public UiMessage DisplayMessage { get; } = displayMessage;
}

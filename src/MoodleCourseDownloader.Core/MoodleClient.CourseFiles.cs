using System.Globalization;
using System.Net;
using System.Net.Http;

namespace MoodleCourseDownloader.Core;

public sealed partial class MoodleClient
{
    private const int MaxPreviewBytes = 32 * 1024 * 1024;

    public Task<MoodleCourseFileResult> PreviewCourseFileAsync(
        long moduleId, IReadOnlyList<MoodleCookie> cookies, CancellationToken cancellationToken = default, bool allowOffice = false) =>
        ReadCourseFileAsync(moduleId, cookies, ReadPreview(allowOffice), ProbeTimeout, cancellationToken);

    public Task<MoodleCourseFileResult> GetCourseFileMetadataAsync(long moduleId,
        IReadOnlyList<MoodleCookie> cookies, CancellationToken cancellationToken = default, bool headOnly = false) =>
        ReadCourseFileAsync(moduleId, cookies, (_, name, _) => Task.FromResult(new MoodleCourseFileResult(ProbeStatus.Success, name)),
            ProbeTimeout, cancellationToken, metadataOnly: true, headOnly: headOnly);

    public Task<MoodleCourseFileResult> GetCourseFileVersionAsync(long moduleId,
        IReadOnlyList<MoodleCookie> cookies, CancellationToken cancellationToken = default) =>
        ReadCourseFileAsync(moduleId, cookies, (_, name, _) => Task.FromResult(new MoodleCourseFileResult(ProbeStatus.Success, name)),
            ProbeTimeout, cancellationToken, versionOnly: true);

    public Task<MoodleCourseFileResult> DownloadCourseFileAsync(
        long moduleId, IReadOnlyList<MoodleCookie> cookies, Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        return ReadCourseFileAsync(moduleId, cookies, WriteFileTo(destination), TimeSpan.FromMinutes(5), cancellationToken);
    }

    internal Task<MoodleCourseFileResult> DownloadFolderFileAsync(MoodleFolderFile file,
        IReadOnlyList<MoodleCookie> cookies, Stream destination, CancellationToken cancellationToken) =>
        ReadFolderFileAsync(file, cookies, WriteFileTo(destination), TimeSpan.FromMinutes(5), cancellationToken);

    public Task<MoodleCourseFileResult> PreviewFolderFileAsync(MoodleFolderFile file,
        IReadOnlyList<MoodleCookie> cookies, CancellationToken cancellationToken = default, bool allowOffice = false) =>
        ReadFolderFileAsync(file, cookies, ReadPreview(allowOffice), ProbeTimeout, cancellationToken);

    public Task<MoodleCourseFileResult> GetFolderFileVersionAsync(MoodleFolderFile file,
        IReadOnlyList<MoodleCookie> cookies, CancellationToken cancellationToken = default) =>
        ReadFolderFileAsync(file, cookies, (_, name, _) => Task.FromResult(new MoodleCourseFileResult(ProbeStatus.Success, name)),
            ProbeTimeout, cancellationToken, versionOnly: true);

    internal Task<MoodleCourseFileResult> FingerprintCourseFileAsync(BatchDownloadPreviewItem item,
        IReadOnlyList<MoodleCookie> cookies, CancellationToken token) => item.ZipMember is { } zip
        ? Task.FromResult(new MoodleCourseFileResult(ProbeStatus.Success, item.FileName)
            { Version = zip.Version, ContentSha256 = zip.Sha256 })
        : item.FolderMember is { } member
        ? ReadFolderFileAsync(member, cookies, ReadFingerprintAsync, CourseLibraryContentCheck.Deadline, token)
        : ReadCourseFileAsync(item.ActivityId, cookies, ReadFingerprintAsync, CourseLibraryContentCheck.Deadline, token);

    private static async Task<MoodleCourseFileResult> ReadFingerprintAsync(HttpResponseMessage response, string name, CancellationToken token)
    {
        long? length = response.Content.Headers.ContentLength;
        if (length > CourseLibraryContentCheck.MaxBytes)
            return new(ProbeStatus.Success, name) { ContentTooLarge = true };
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        string? hash = await CourseLibraryContentCheck.ReadHashAsync(stream, length, token).ConfigureAwait(false);
        return new(ProbeStatus.Success, name) { ContentSha256 = hash, ContentTooLarge = hash is null };
    }

    private Task<MoodleCourseFileResult> ReadFolderFileAsync(MoodleFolderFile file, IReadOnlyList<MoodleCookie> cookies,
        Func<HttpResponseMessage, string, CancellationToken, Task<MoodleCourseFileResult>> read,
        TimeSpan limit, CancellationToken cancellationToken, bool versionOnly = false)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (!TryGetFolderFilePath(file.Url, out _) || file.Url.Query != "?forcedownload=1" || file.Url.Fragment.Length != 0)
            return Task.FromResult(new MoodleCourseFileResult(ProbeStatus.UnexpectedResponse));
        return ReadMoodleFileAsync(file.Url, file.FileName,
            target => target.PathAndQuery == file.Url.PathAndQuery, cookies, read, limit,
            cancellationToken, metadataOnly: false, versionOnly: versionOnly);
    }

    private static Func<HttpResponseMessage, string, CancellationToken, Task<MoodleCourseFileResult>> WriteFileTo(Stream destination) =>
        async (response, name, token) =>
        {
            await response.Content.CopyToAsync(destination, token).ConfigureAwait(false);
            return new(ProbeStatus.Success, name);
        };

    private Task<MoodleCourseFileResult> ReadCourseFileAsync(long moduleId, IReadOnlyList<MoodleCookie> cookies,
        Func<HttpResponseMessage, string, CancellationToken, Task<MoodleCourseFileResult>> read,
        TimeSpan timeLimit, CancellationToken cancellationToken, bool metadataOnly = false, bool versionOnly = false, bool headOnly = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(moduleId);
        string module = moduleId.ToString(CultureInfo.InvariantCulture);
        Uri uri = new(MoodleOrigin, $"/mod/resource/view.php?id={module}&redirect=1");
        return ReadMoodleFileAsync(uri, $"Moodle-{module}", IsResourceFileUri, cookies, read, timeLimit,
            cancellationToken, metadataOnly, versionOnly, headOnly);
    }

    private Task<MoodleCourseFileResult> ReadMoodleFileAsync(Uri start, string fallbackName, Func<Uri, bool> isRedirectTarget,
        IReadOnlyList<MoodleCookie> cookies, Func<HttpResponseMessage, string, CancellationToken, Task<MoodleCourseFileResult>> read,
        TimeSpan timeLimit, CancellationToken cancellationToken, bool metadataOnly, bool versionOnly = false, bool headOnly = false) =>
        WithContentSessionAsync(cookies, timeLimit,
            status => new MoodleCourseFileResult(status), async (client, token) =>
            {
                Uri uri = start;
                HttpMethod method = metadataOnly || versionOnly ? HttpMethod.Head : HttpMethod.Get;
                int redirects = 0;
                while (true)
                {
                    using var request = new HttpRequestMessage(method, uri);
                    using HttpResponseMessage response = await client.SendAsync(request,
                        HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                    if (!IsRedirectStatus(response.StatusCode))
                    {
                        if (versionOnly || headOnly)
                            return ReadFileVersionResponse(response, uri, fallbackName);

                        // A GET with ResponseHeadersRead supplies missing headers or an HTML login error.
                        if (method == HttpMethod.Head && (response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented ||
                            (response.StatusCode == HttpStatusCode.OK && (IsHtml(response) || response.Content.Headers.ContentDisposition is null))))
                        {
                            method = HttpMethod.Get;
                            continue;
                        }
                        return await ReadResourceResponseAsync(response, uri, fallbackName, read, token).ConfigureAwait(false);
                    }

                    if (response.Headers.Location is not { } location || !Uri.TryCreate(uri, location, out Uri? target))
                        return new MoodleCourseFileResult(ProbeStatus.UnexpectedResponse);
                    if (IsLoginUri(target))
                        return new MoodleCourseFileResult(ProbeStatus.AuthenticationRequired);
                    if (redirects++ >= MaxRedirects || !IsSameOrigin(target) || !isRedirectTarget(target))
                        return new MoodleCourseFileResult(ProbeStatus.UnexpectedResponse);
                    if (metadataOnly && ResourceNameFromPath(target) is { } fileName)
                        return new MoodleCourseFileResult(ProbeStatus.Success, fileName)
                        {
                            Version = CreateFileVersion(target, null)
                        };
                    uri = target;
                }
            }, cancellationToken);

    private static bool IsResourceFileUri(Uri uri) =>
        uri.AbsolutePath.StartsWith("/pluginfile.php/", StringComparison.Ordinal) || uri.AbsolutePath == "/pluginfile.php";

    private static bool IsHtml(HttpResponseMessage response) =>
        response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() is "text/html" or "application/xhtml+xml";

    private static string? ResourceNameFromPath(Uri uri)
    {
        string name = Uri.UnescapeDataString(uri.Segments[^1]);
        return name is ("pluginfile.php" or "view.php" or "." or "..") || string.IsNullOrWhiteSpace(name) ||
            name.Contains('/') || name.Contains('\\') || name.Any(char.IsControl) ? null : name;
    }

    private static async Task<MoodleCourseFileResult> ReadResourceResponseAsync(HttpResponseMessage response,
        Uri uri, string fallbackName, Func<HttpResponseMessage, string, CancellationToken, Task<MoodleCourseFileResult>> read,
        CancellationToken token)
    {
        if (response.StatusCode != HttpStatusCode.OK)
            return new(ClassifyHttpStatus(response.StatusCode) ?? ProbeStatus.UnexpectedResponse);

        if (IsHtml(response))
        {
            string html = await ReadBoundedTextAsync(response.Content, MaxPageBytes, token).ConfigureAwait(false);
            if (IsMoodleLoginPage(html))
                return new(ProbeStatus.AuthenticationRequired);
            if (IsMoodlePermissionPage(html))
                return new(ProbeStatus.PermissionDenied);
            return new(ProbeStatus.UnexpectedResponse);
        }

        var disposition = response.Content.Headers.ContentDisposition;
        if (response.Content.Headers.ContentType?.MediaType is null || (!IsResourceFileUri(uri) && disposition is null))
            return new(ProbeStatus.UnexpectedResponse);

        string proposedName = disposition?.FileNameStar ?? disposition?.FileName?.Trim('"') ??
            ResourceNameFromPath(uri) ?? fallbackName;
        if (string.IsNullOrWhiteSpace(proposedName))
            proposedName = fallbackName;
        MoodleCourseFileResult result = await read(response, proposedName, token).ConfigureAwait(false);
        return result.Status == ProbeStatus.Success
            ? result with { Version = CreateFileVersion(uri, response) }
            : result;
    }

    private static MoodleCourseFileResult ReadFileVersionResponse(HttpResponseMessage response, Uri uri, string fallbackName)
    {
        MoodleFileVersion unknownOrPartial = CreateFileVersion(uri, null);
        if (response.StatusCode != HttpStatusCode.OK)
            return new(ClassifyHttpStatus(response.StatusCode) ?? ProbeStatus.UnexpectedResponse)
            {
                Version = unknownOrPartial
            };

        if (IsHtml(response))
            return new(ProbeStatus.UnexpectedResponse) { Version = unknownOrPartial };

        var disposition = response.Content.Headers.ContentDisposition;
        if (!IsResourceFileUri(uri) &&
            (response.Content.Headers.ContentType?.MediaType is null || disposition is null))
            return new(ProbeStatus.UnexpectedResponse) { Version = unknownOrPartial };

        string proposedName = disposition?.FileNameStar ?? disposition?.FileName?.Trim('"') ??
            ResourceNameFromPath(uri) ?? fallbackName;
        if (string.IsNullOrWhiteSpace(proposedName))
            proposedName = fallbackName;
        return new(ProbeStatus.Success, proposedName) { Version = CreateFileVersion(uri, response) };
    }

    private static MoodleFileVersion CreateFileVersion(Uri uri, HttpResponseMessage? response)
    {
        string? strongETag = response?.Headers.ETag is { IsWeak: false } etag ? etag.ToString() : null;
        DateTimeOffset? lastModified = response?.Content.Headers.LastModified;
        long? contentLength = response?.Content.Headers.ContentLength;
        if (contentLength is < 0)
            contentLength = null;
        return new MoodleFileVersion(strongETag, lastModified, contentLength, ResourceRevisionFromUri(uri));
    }

    private static long? ResourceRevisionFromUri(Uri uri)
    {
        string[] parts = uri.AbsolutePath.Split('/');
        return parts.Length >= 7 && parts[1] == "pluginfile.php" &&
            long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out long contextId) && contextId > 0 &&
            parts[3] == "mod_resource" && parts[4] == "content" &&
            long.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out long revision) && revision >= 0
                ? revision
                : null;
    }

    private static Func<HttpResponseMessage, string, CancellationToken, Task<MoodleCourseFileResult>> ReadPreview(bool allowOffice) =>
        async (response, name, token) =>
        {
            await using Stream stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            return await ReadPreviewBytesAsync(stream, name, response.Content.Headers.ContentLength, token, allowOffice).ConfigureAwait(false);
        };

    internal static async Task<MoodleCourseFileResult> ReadPreviewBytesAsync(
        Stream stream, string name, long? contentLength, CancellationToken token, bool allowOffice = false)
    {
        byte[] chunk = new byte[81920];
        int size = await stream.ReadAtLeastAsync(chunk.AsMemory(0, 12), 12, false, token)
            .ConfigureAwait(false);
        string? extension = GetPreviewExtension(chunk.AsSpan(0, size));
        bool checkOffice = false;
        if (extension is null && allowOffice && chunk.AsSpan(0, size).StartsWith("PK\u0003\u0004"u8) &&
            CoursePreviewApplication.ExtensionFor(name) is (".pptx" or ".docx" or ".xlsx") and var officeExtension)
        {
            extension = officeExtension;
            checkOffice = true;
        }
        if (extension is null)
            return new(ProbeStatus.Success, name);
        if (contentLength > MaxPreviewBytes)
            return new(ProbeStatus.Success, name, PreviewTooLarge: true);

        using var buffer = new MemoryStream();
        do
        {
            if (buffer.Length + size > MaxPreviewBytes)
                return new(ProbeStatus.Success, name, PreviewTooLarge: true);
            buffer.Write(chunk, 0, size);
            size = await stream.ReadAsync(chunk.AsMemory(), token).ConfigureAwait(false);
        }
        while (size > 0);

        byte[] bytes = buffer.ToArray();
        token.ThrowIfCancellationRequested();
        return checkOffice && !CourseOfficePreview.Matches(bytes, extension, token)
            ? new(ProbeStatus.Success, name) : new(ProbeStatus.Success, name, bytes, extension);
    }

    private static string? GetPreviewExtension(ReadOnlySpan<byte> prefix)
    {
        if (prefix.StartsWith("%PDF-"u8)) return ".pdf";
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a])) return ".png";
        if (prefix.StartsWith((ReadOnlySpan<byte>)[0xff, 0xd8, 0xff])) return ".jpg";
        if (prefix.StartsWith("GIF87a"u8) || prefix.StartsWith("GIF89a"u8)) return ".gif";
        if (prefix.StartsWith("BM"u8)) return ".bmp";
        if (prefix.Length >= 12 && prefix.StartsWith("RIFF"u8) && prefix[8..].StartsWith("WEBP"u8)) return ".webp";
        return null;
    }
}

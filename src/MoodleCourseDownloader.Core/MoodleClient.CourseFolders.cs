using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace MoodleCourseDownloader.Core;

public sealed partial class MoodleClient
{
    private static readonly Regex FolderHtmlTags = new(
        """<!--[\s\S]*?(?:-->|\z)|<(?<raw>script|style|textarea|template)\b[^>]*>[\s\S]*?(?:</\k<raw>\s*>|\z)|<(?<close>/)?(?<tag>[a-z][a-z0-9:-]*)(?=[\s/>])(?<attrs>(?:[^<>'"]|"[^"]*"|'[^']*')*)>""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    private static readonly Regex FolderHtmlAttributes = new(
        """(?<name>[^\s=/'"<>]+)(?:\s*=\s*(?:"(?<value>[^"]*)"|'(?<value>[^']*)'|(?<value>[^\s"'=<>`]+)))?""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(2));

    private static Uri FolderPageUri(long moduleId) =>
        new(MoodleOrigin, "/mod/folder/view.php?id=" + moduleId.ToString(CultureInfo.InvariantCulture));

    public Task<MoodleFolderResult> GetCourseFolderAsync(long moduleId, IReadOnlyList<MoodleCookie> cookies,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(moduleId);
        return WithContentSessionAsync(cookies, ProbeTimeout, status => new MoodleFolderResult(status),
            async (client, token) =>
            {
                Uri folderPage = FolderPageUri(moduleId);
                Uri uri = folderPage;
                for (int redirects = 0; ; redirects++)
                {
                    using HttpResponseMessage response = await client.GetAsync(uri,
                        HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                    if (IsRedirectStatus(response.StatusCode))
                    {
                        if (response.Headers.Location is not { } location || !Uri.TryCreate(uri, location, out Uri? target))
                            return new(ProbeStatus.UnexpectedResponse);
                        if (IsLoginUri(target))
                            return new(ProbeStatus.AuthenticationRequired);
                        if (redirects >= MaxRedirects || !IsSameOrigin(target) ||
                            (target.PathAndQuery != folderPage.PathAndQuery && !IsInlineFolderPage(target)))
                            return new(ProbeStatus.UnexpectedResponse);
                        uri = target;
                        continue;
                    }

                    if (response.StatusCode != HttpStatusCode.OK)
                        return new(ClassifyHttpStatus(response.StatusCode) ?? ProbeStatus.UnexpectedResponse);
                    string html = await ReadBoundedTextAsync(response.Content, MaxCourseStateBytes, token).ConfigureAwait(false);
                    if (IsMoodleLoginPage(html))
                        return new(ProbeStatus.AuthenticationRequired);
                    if (IsMoodlePermissionPage(html))
                        return new(ProbeStatus.PermissionDenied);
                    string? inlineModule = IsInlineFolderPage(uri) ? FormattableString.Invariant($"module-{moduleId}") : null;
                    try { return ParseFolderFiles(html, uri, inlineModule, token); }
                    catch (RegexMatchTimeoutException) { return new(ProbeStatus.UnexpectedResponse); }
                }
            }, cancellationToken);
    }

    private static bool IsInlineFolderPage(Uri uri) => uri.AbsolutePath is "/course/view.php" or "/course/section.php";

    private static MoodleFolderResult ParseFolderFiles(string html, Uri page, string? inlineModule, CancellationToken token)
    {
        string? moduleTag = null;
        int moduleDepth = 0;
        int treeDepth = 0;
        bool foundTree = false;
        var files = new List<MoodleFolderFile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in FolderHtmlTags.Matches(html))
        {
            token.ThrowIfCancellationRequested();
            string tag = match.Groups["tag"].Value.ToLowerInvariant();
            if (tag.Length == 0)
                continue; // Comments and raw-text elements are never a source of links.
            bool closing = match.Groups["close"].Success;
            string attributes = match.Groups["attrs"].Value;
            if (inlineModule is not null && moduleDepth == 0)
            {
                if (!closing && tag is ("li" or "div" or "section") && Attribute(attributes, "id") == inlineModule)
                {
                    moduleTag = tag;
                    moduleDepth = 1;
                }
                continue;
            }

            if (tag == moduleTag)
            {
                moduleDepth += closing ? -1 : 1;
                if (moduleDepth == 0)
                    break;
            }

            if (tag == "div")
            {
                if (treeDepth > 0)
                    treeDepth += closing ? -1 : 1;
                else if (!closing && IsFolderTree(attributes))
                {
                    foundTree = true;
                    treeDepth = 1;
                }
            }

            if (treeDepth == 0 || closing || tag != "a" || Attribute(attributes, "href") is not { } href ||
                !Uri.TryCreate(page, href, out Uri? url) || !TryGetFolderFilePath(url, out string[] parts) ||
                !seen.Add(url.AbsolutePath))
                continue;

            // Keep only the file identifier. A preview query could request a thumbnail of the same file.
            var download = new UriBuilder(url) { Query = "forcedownload=1", Fragment = string.Empty };
            files.Add(new(download.Uri, parts[^1], Array.AsReadOnly(parts[..^1])));
        }
        return foundTree ? new(ProbeStatus.Success, files.AsReadOnly()) : new(ProbeStatus.UnexpectedResponse);
    }

    private static bool IsFolderTree(string attributes) =>
        Attribute(attributes, "class")?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Contains("foldertree", StringComparer.Ordinal) == true ||
        (Attribute(attributes, "id") is { } id && id.StartsWith("folder_tree", StringComparison.Ordinal) &&
            id.Length > "folder_tree".Length && id["folder_tree".Length..].All(char.IsAsciiDigit));

    private static string? Attribute(string attributes, string name)
    {
        foreach (Match match in FolderHtmlAttributes.Matches(attributes))
            if (match.Groups["name"].Value.Equals(name, StringComparison.OrdinalIgnoreCase))
                return WebUtility.HtmlDecode(match.Groups["value"].Value);
        return null;
    }

    private static bool TryGetFolderFilePath(Uri uri, out string[] files)
    {
        files = [];
        if (!IsSameOrigin(uri) || !uri.AbsolutePath.StartsWith("/pluginfile.php/", StringComparison.Ordinal))
            return false;
        string[] parts = uri.AbsolutePath.Split('/');
        if (parts.Length < 7 || parts[3] != "mod_folder" || parts[4] != "content" || parts[5] != "0" ||
            !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out long context) || context <= 0)
            return false;

        files = parts[6..].Select(Uri.UnescapeDataString).ToArray();
        return files.All(part => part is not ("" or "." or "..") && !part.Contains('/') && !part.Contains('\\') &&
            !part.Any(char.IsControl));
    }

    internal static bool IsValidCachedFolderFile(MoodleFolderFile file) => file.Url is { IsAbsoluteUri: true } url &&
        url.Query == "?forcedownload=1" && url.Fragment.Length == 0 && TryGetFolderFilePath(url, out var parts) &&
        file.Subfolders is not null && file.FileName == parts[^1] && file.Subfolders.SequenceEqual(parts[..^1]);
}

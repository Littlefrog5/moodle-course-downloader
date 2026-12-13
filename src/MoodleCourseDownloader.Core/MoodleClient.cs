using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MoodleCourseDownloader.Core;

public sealed partial class MoodleClient
{
    private const string EnrolledCoursesMethod = "core_course_get_enrolled_courses_by_timeline_classification";
    private const int MaxRedirects = 5;
    private const int MaxInputCookies = 64;
    private const int MaxCookiePaths = 128;
    private const int MaxPageBytes = 1024 * 1024;
    private const int MaxApiBytes = 512 * 1024;
    private const int MaxCourseListPageBytes = 2 * 1024 * 1024;
    private const int CourseListPageSize = 20;
    private const int MaxCourseListPages = 128;
    private const int MaxMoodleConfigCharacters = 256 * 1024;
    private const int MaxFormCharacters = 64 * 1024;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan CourseListTimeout = TimeSpan.FromSeconds(45);
    private static readonly Uri MoodleOrigin = new("https://l.xmu.edu.my/", UriKind.Absolute);

    private readonly Func<CookieContainer, HttpMessageHandler> _handlerFactory;

    public static Uri Origin => MoodleOrigin;

    public MoodleClient(Func<CookieContainer, HttpMessageHandler>? handlerFactory = null)
    {
        _handlerFactory = handlerFactory ?? CreateDefaultHandler;
    }

    public Task<MoodleProbeResult> ProbeAsync(
        IReadOnlyList<MoodleCookie> cookies,
        CancellationToken cancellationToken = default) =>
        QueryCoursesAsync(cookies, CourseQuery.Sample, cancellationToken);

    public Task<MoodleProbeResult> ProbeAnonymousAsync(CancellationToken cancellationToken = default) =>
        QueryCoursesAsync([], CourseQuery.AnonymousSample, cancellationToken);

    public Task<MoodleProbeResult> ListCoursesAsync(
        IReadOnlyList<MoodleCookie> cookies,
        CancellationToken cancellationToken = default) =>
        QueryCoursesAsync(cookies, CourseQuery.FullList, cancellationToken);

    private async Task<MoodleProbeResult> QueryCoursesAsync(
        IReadOnlyList<MoodleCookie> cookies,
        CourseQuery query,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        ProbeFailureStage stage = ProbeFailureStage.SessionImport;
        if (cookies is null || cookies.Count > MaxInputCookies)
        {
            return Result(ProbeStatus.UnexpectedResponse, stage);
        }

        foreach (MoodleCookie? cookie in cookies)
        {
            if (!MoodleCookieRules.IsValid(cookie))
            {
                return Result(ProbeStatus.UnexpectedResponse, stage);
            }
        }

        var cookieContainer = new CookieContainer(256, MaxInputCookies, 8192);
        var cookiePaths = new HashSet<string>(StringComparer.Ordinal);
        AddCookiePath(cookiePaths, "/");
        AddCookiePath(cookiePaths, "/my/courses.php");
        AddCookiePath(cookiePaths, "/lib/ajax/service.php");

        try
        {
            SeedCookies(cookieContainer, cookiePaths, cookies);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(query == CourseQuery.FullList ? CourseListTimeout : ProbeTimeout);

            using HttpMessageHandler handler = _handlerFactory(cookieContainer);
            if (handler is null)
            {
                return Result(ProbeStatus.UnexpectedResponse, stage);
            }

            using var client = new HttpClient(handler, disposeHandler: false)
            {
                Timeout = Timeout.InfiniteTimeSpan
            };

            if (query == CourseQuery.AnonymousSample)
            {
                // Call the same service directly with a fresh cookie jar and no authenticated sesskey.
                stage = ProbeFailureStage.CoursesService;
                return await RequestEnrolledCoursesAsync(client, cookieContainer, cookiePaths, null, timeout.Token)
                    .ConfigureAwait(false);
            }

            stage = ProbeFailureStage.CoursesPage;
            PageFetchResult pageFetch = await FetchCoursesPageAsync(
                client,
                cookiePaths,
                timeout.Token).ConfigureAwait(false);

            if (pageFetch.Status is ProbeStatus pageStatus)
            {
                return Result(pageStatus, stage);
            }

            using HttpResponseMessage? pageResponse = pageFetch.Response;
            if (pageResponse is null)
            {
                return Result(ProbeStatus.UnexpectedResponse, stage);
            }

            ProbeStatus? pageHttpStatus = ClassifyHttpStatus(pageResponse.StatusCode);
            if (pageHttpStatus is ProbeStatus classifiedPageStatus)
            {
                return Result(classifiedPageStatus);
            }

            if (pageResponse.StatusCode != HttpStatusCode.OK)
            {
                return Result(ProbeStatus.UnexpectedResponse, stage);
            }

            string page = await ReadBoundedTextAsync(
                pageResponse.Content,
                MaxPageBytes,
                timeout.Token).ConfigureAwait(false);

            if (IsMoodleLoginPage(page))
            {
                return Result(ProbeStatus.AuthenticationRequired);
            }

            if (IsMoodlePermissionPage(page))
            {
                return Result(ProbeStatus.PermissionDenied);
            }

            if (!TryReadSesskey(page, out string sesskey))
            {
                return Result(ProbeStatus.UnexpectedResponse, ProbeFailureStage.CoursesPageConfiguration);
            }

            stage = ProbeFailureStage.CoursesService;
            if (query == CourseQuery.FullList)
            {
                return await RequestCourseListAsync(client, cookieContainer, cookiePaths, sesskey, timeout.Token)
                    .ConfigureAwait(false);
            }

            return await RequestEnrolledCoursesAsync(client, cookieContainer, cookiePaths, sesskey, timeout.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Result(ProbeStatus.NetworkError);
        }
        catch (HttpRequestException)
        {
            return Result(ProbeStatus.NetworkError);
        }
        catch (IOException)
        {
            return Result(ProbeStatus.NetworkError);
        }
        catch (SocketException)
        {
            return Result(ProbeStatus.NetworkError);
        }
        catch (TimeoutException)
        {
            return Result(ProbeStatus.NetworkError);
        }
        catch (ResponseLimitExceededException)
        {
            return Result(ProbeStatus.UnexpectedResponse, stage);
        }
        catch (JsonException)
        {
            return Result(ProbeStatus.UnexpectedResponse, stage);
        }
        catch (CookieException)
        {
            return Result(ProbeStatus.UnexpectedResponse, stage);
        }
    }

    private static async Task<MoodleProbeResult> RequestCourseListAsync(
        HttpClient client,
        CookieContainer cookieContainer,
        HashSet<string> cookiePaths,
        string sesskey,
        CancellationToken cancellationToken)
    {
        var courses = new List<CourseSample>();
        var seenIds = new HashSet<long>();
        int offset = 0;

        for (int pageNumber = 0; pageNumber < MaxCourseListPages; pageNumber++)
        {
            MoodleProbeResult page = await RequestEnrolledCoursesAsync(
                client, cookieContainer, cookiePaths, sesskey, cancellationToken, listPage: true, offset: offset)
                .ConfigureAwait(false);
            if (page.Status is not (ProbeStatus.Success or ProbeStatus.NoCourses))
                return page;

            // The server counts the records it processed, including any records absent from this page.
            if (page.NextOffset is not int nextOffset || nextOffset < offset || nextOffset - offset < page.Courses.Count)
                return Result(ProbeStatus.UnexpectedResponse, ProbeFailureStage.CoursesPagination);

            if (nextOffset == offset)
            {
                return new MoodleProbeResult(
                    courses.Count == 0 ? ProbeStatus.NoCourses : ProbeStatus.Success,
                    courses.FirstOrDefault(),
                    CollectSessionCookies(cookieContainer, cookiePaths))
                {
                    Courses = courses.AsReadOnly()
                };
            }

            foreach (CourseSample course in page.Courses)
            {
                if (seenIds.Add(course.Id))
                    courses.Add(course);
            }

            offset = nextOffset;
        }

        return Result(ProbeStatus.UnexpectedResponse, ProbeFailureStage.CoursesPagination);
    }

    private static async Task<MoodleProbeResult> RequestEnrolledCoursesAsync(
        HttpClient client,
        CookieContainer cookieContainer,
        HashSet<string> cookiePaths,
        string? sesskey,
        CancellationToken cancellationToken,
        bool listPage = false,
        int offset = 0)
    {
        string query = "info=" + EnrolledCoursesMethod;
        if (sesskey is not null)
        {
            query = "sesskey=" + Uri.EscapeDataString(sesskey) + "&" + query;
        }

        Uri serviceUri = new(MoodleOrigin, "/lib/ajax/service.php?" + query);
        if (!IsSameOrigin(serviceUri))
        {
            return Result(ProbeStatus.UnexpectedResponse, ProbeFailureStage.CoursesService);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, serviceUri);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new StringContent(CreateServicePayload(listPage, offset), Encoding.UTF8, "application/json");

        using HttpResponseMessage response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

        RememberCookiePaths(cookiePaths, response, serviceUri);

        if (ClassifyHttpStatus(response.StatusCode) is ProbeStatus httpStatus)
        {
            return Result(httpStatus);
        }

        int statusCode = (int)response.StatusCode;
        if (statusCode is >= 300 and < 400)
        {
            return Result(ClassifyApiRedirect(response, serviceUri), ProbeFailureStage.CoursesService);
        }

        int maxBytes = listPage ? MaxCourseListPageBytes : MaxApiBytes;
        string body = await ReadBoundedTextAsync(response.Content, maxBytes, cancellationToken).ConfigureAwait(false);
        if (IsMoodleLoginPage(body))
        {
            return Result(ProbeStatus.AuthenticationRequired);
        }

        MoodleProbeResult parsed = ParseApiResponse(body, listPage);
        if (parsed.Status is not (ProbeStatus.Success or ProbeStatus.NoCourses))
            return parsed;

        if (statusCode is < 200 or >= 300)
        {
            return Result(ProbeStatus.UnexpectedResponse, ProbeFailureStage.CoursesService);
        }

        return listPage ? parsed : parsed with { UpdatedCookies = CollectSessionCookies(cookieContainer, cookiePaths) };
    }

    private static HttpMessageHandler CreateDefaultHandler(CookieContainer cookies)
    {
        return new HttpClientHandler
        {
            CookieContainer = cookies,
            UseCookies = true,
            AllowAutoRedirect = false,
            AutomaticDecompression =
                DecompressionMethods.GZip |
                DecompressionMethods.Deflate |
                DecompressionMethods.Brotli,
            MaxResponseHeadersLength = 32
        };
    }

    private static void SeedCookies(
        CookieContainer cookieContainer,
        HashSet<string> cookiePaths,
        IReadOnlyList<MoodleCookie> cookies)
    {
        foreach (MoodleCookie cookie in cookies)
        {
            AddCookiePath(cookiePaths, cookie.Path);

            if (cookie.ExpiresUtc is DateTimeOffset expiresUtc &&
                expiresUtc <= DateTimeOffset.UtcNow)
            {
                continue;
            }

            var scopedCookie = new Cookie(cookie.Name, cookie.Value, cookie.Path)
            {
                Secure = true,
                HttpOnly = cookie.HttpOnly
            };

            if (cookie.ExpiresUtc is DateTimeOffset expiry)
            {
                scopedCookie.Expires = expiry.UtcDateTime;
            }

            cookieContainer.Add(MoodleOrigin, scopedCookie);
        }
    }

    private static async Task<PageFetchResult> FetchCoursesPageAsync(
        HttpClient client,
        HashSet<string> cookiePaths,
        CancellationToken cancellationToken)
    {
        Uri current = new(MoodleOrigin, "/my/courses.php");

        for (int redirectCount = 0; ; redirectCount++)
        {
            if (!IsSameOrigin(current))
            {
                return new PageFetchResult(null, ProbeStatus.UnexpectedResponse);
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/xhtml+xml"));

            HttpResponseMessage response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);

            RememberCookiePaths(cookiePaths, response, current);

            if (!IsRedirectStatus(response.StatusCode))
            {
                return new PageFetchResult(response, null);
            }

            Uri? location = response.Headers.Location;
            if (location is null || !Uri.TryCreate(current, location, out Uri? target))
            {
                response.Dispose();
                return new PageFetchResult(null, ProbeStatus.UnexpectedResponse);
            }

            response.Dispose();

            if (IsLoginUri(target))
            {
                return new PageFetchResult(null, ProbeStatus.AuthenticationRequired);
            }

            if (!IsSameOrigin(target) ||
                target.AbsolutePath is not ("/my" or "/my/" or "/my/index.php" or "/my/courses.php") ||
                redirectCount >= MaxRedirects)
            {
                return new PageFetchResult(null, ProbeStatus.UnexpectedResponse);
            }

            current = target;
        }
    }

    private static bool IsRedirectStatus(HttpStatusCode statusCode)
    {
        return (int)statusCode is 301 or 302 or 303 or 307 or 308;
    }

    private static ProbeStatus? ClassifyHttpStatus(HttpStatusCode statusCode)
    {
        int code = (int)statusCode;

        if (code == 401)
        {
            return ProbeStatus.AuthenticationRequired;
        }

        if (code == 403)
        {
            return ProbeStatus.PermissionDenied;
        }

        if (code == 429 || code is >= 500 and <= 599)
        {
            return ProbeStatus.NetworkError;
        }

        return null;
    }

    private static ProbeStatus ClassifyApiRedirect(
        HttpResponseMessage response,
        Uri requestUri)
    {
        Uri? location = response.Headers.Location;
        if (location is null || !Uri.TryCreate(requestUri, location, out Uri? target))
        {
            return ProbeStatus.UnexpectedResponse;
        }

        if (IsLoginUri(target))
        {
            return ProbeStatus.AuthenticationRequired;
        }

        return ProbeStatus.UnexpectedResponse;
    }

    private static bool IsLoginUri(Uri uri)
    {
        if (IsSameOrigin(uri))
        {
            return uri.AbsolutePath is "/login" or "/login/" or "/login/index.php";
        }

        return uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
               string.Equals(uri.IdnHost, "cas.xmu.edu.my", StringComparison.OrdinalIgnoreCase) &&
               string.IsNullOrEmpty(uri.UserInfo);
    }

    private static bool IsSameOrigin(Uri uri)
    {
        return uri.IsAbsoluteUri &&
               string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(uri.IdnHost, MoodleOrigin.IdnHost, StringComparison.OrdinalIgnoreCase) &&
               uri.Port == MoodleOrigin.Port &&
               string.IsNullOrEmpty(uri.UserInfo);
    }

    private static async Task<string> ReadBoundedTextAsync(
        HttpContent content,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is long contentLength && contentLength > maximumBytes)
        {
            throw new ResponseLimitExceededException();
        }

        await using Stream stream = await content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[8192];

        while (true)
        {
            int read = await stream.ReadAsync(
                chunk.AsMemory(0, chunk.Length),
                cancellationToken).ConfigureAwait(false);

            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > maximumBytes)
            {
                throw new ResponseLimitExceededException();
            }

            buffer.Write(chunk, 0, read);
        }

        Encoding encoding = Encoding.UTF8;
        string? charset = content.Headers.ContentType?.CharSet?.Trim().Trim('"').Trim('\'');
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                encoding = Encoding.GetEncoding(charset);
            }
            catch (ArgumentException)
            {
                encoding = Encoding.UTF8;
            }
        }

        return encoding.GetString(buffer.ToArray());
    }

    private static bool TryReadSesskey(string page, out string sesskey)
    {
        sesskey = string.Empty;
        int searchFrom = 0;
        int markerCount = 0;

        while (markerCount < 32)
        {
            int marker = page.IndexOf("M.cfg", searchFrom, StringComparison.Ordinal);
            if (marker < 0)
            {
                return false;
            }

            markerCount++;
            searchFrom = marker + "M.cfg".Length;
            int cursor = searchFrom;
            SkipWhitespace(page, ref cursor);

            if (cursor >= page.Length || page[cursor] != '=')
            {
                continue;
            }

            cursor++;
            SkipWhitespace(page, ref cursor);
            if (cursor >= page.Length || page[cursor] != '{')
            {
                continue;
            }

            int end = FindJsonObjectEnd(page, cursor, MaxMoodleConfigCharacters);
            if (end < 0)
            {
                continue;
            }

            try
            {
                using JsonDocument config = JsonDocument.Parse(
                    page.AsMemory(cursor, end - cursor + 1),
                    new JsonDocumentOptions { MaxDepth = 32 });

                if (config.RootElement.ValueKind == JsonValueKind.Object &&
                    config.RootElement.TryGetProperty("sesskey", out JsonElement keyElement) &&
                    keyElement.ValueKind == JsonValueKind.String)
                {
                    string? value = keyElement.GetString();
                    if (!string.IsNullOrWhiteSpace(value) && value.Length <= 256)
                    {
                        sesskey = value;
                        return true;
                    }
                }
            }
            catch (JsonException)
            {
                // Keep scanning the bounded response for a valid M.cfg assignment.
            }
        }

        return false;
    }

    private static int FindJsonObjectEnd(string text, int start, int maximumCharacters)
    {
        int limit = (int)Math.Min(text.Length, (long)start + maximumCharacters);
        int depth = 0;
        bool inString = false;
        bool escaped = false;

        for (int index = start; index < limit; index++)
        {
            char current = text[index];

            if (inString)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (current == '\\')
                {
                    escaped = true;
                }
                else if (current == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (current == '"')
            {
                inString = true;
            }
            else if (current == '{')
            {
                depth++;
            }
            else if (current == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return index;
                }
            }
        }

        return -1;
    }

    private static void SkipWhitespace(string text, ref int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index]))
        {
            index++;
        }
    }

    private static bool IsMoodleLoginPage(string html)
    {
        int formStart = 0;
        int scannedForms = 0;
        bool moodleLoginBody = HasAttributeValue(
            FindOpeningTag(html, "body"),
            "id",
            "page-login-index");

        while (scannedForms < 64)
        {
            int start = html.IndexOf("<form", formStart, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                return false;
            }

            int nameEnd = start + 5;
            if (nameEnd < html.Length &&
                !char.IsWhiteSpace(html[nameEnd]) &&
                html[nameEnd] != '>')
            {
                formStart = nameEnd;
                continue;
            }

            scannedForms++;
            int tagEnd = html.IndexOf('>', nameEnd);
            if (tagEnd < 0 || tagEnd - start > 8192)
            {
                return false;
            }

            int closingStart = html.IndexOf("</form", tagEnd + 1, StringComparison.OrdinalIgnoreCase);
            if (closingStart < 0 || closingStart - start > MaxFormCharacters)
            {
                formStart = tagEnd + 1;
                continue;
            }

            string openingTag = html.Substring(start, tagEnd - start + 1);
            string formContents = html.Substring(tagEnd + 1, closingStart - tagEnd - 1);
            string? id = GetAttributeValue(openingTag, "id");
            string? classes = GetAttributeValue(openingTag, "class");
            string? action = GetAttributeValue(openingTag, "action");
            bool loginFormMarker =
                string.Equals(id, "login", StringComparison.OrdinalIgnoreCase) ||
                HasClass(classes, "login") ||
                HasClass(classes, "loginform") ||
                HasClass(classes, "login-form") ||
                action?.IndexOf("login/index.php", StringComparison.OrdinalIgnoreCase) >= 0;

            if ((loginFormMarker || moodleLoginBody) && HasPasswordInput(formContents))
            {
                return true;
            }

            formStart = closingStart + "</form".Length;
        }

        return false;
    }

    private static string FindOpeningTag(string html, string tagName)
    {
        int start = html.IndexOf("<" + tagName, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return string.Empty;
        }

        int end = html.IndexOf('>', start);
        return end < 0 || end - start > 8192
            ? string.Empty
            : html.Substring(start, end - start + 1);
    }

    private static bool HasInputWithName(string html, string expectedName)
    {
        int inputStart = 0;
        int scannedInputs = 0;

        while (scannedInputs < 128)
        {
            int start = html.IndexOf("<input", inputStart, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                return false;
            }

            int tagEnd = html.IndexOf('>', start);
            if (tagEnd < 0 || tagEnd - start > 8192)
            {
                return false;
            }

            scannedInputs++;
            string tag = html.Substring(start, tagEnd - start + 1);
            if (string.Equals(
                    GetAttributeValue(tag, "name"),
                    expectedName,
                    StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            inputStart = tagEnd + 1;
        }

        return false;
    }

    private static bool HasPasswordInput(string html)
    {
        int inputStart = 0;
        int scannedInputs = 0;

        while (scannedInputs < 128)
        {
            int start = html.IndexOf("<input", inputStart, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                return false;
            }

            int tagEnd = html.IndexOf('>', start);
            if (tagEnd < 0 || tagEnd - start > 8192)
            {
                return false;
            }

            scannedInputs++;
            string tag = html.Substring(start, tagEnd - start + 1);
            string? type = GetAttributeValue(tag, "type");
            string? name = GetAttributeValue(tag, "name");
            if (string.Equals(type, "password", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "password", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            inputStart = tagEnd + 1;
        }

        return false;
    }

    private static string? GetAttributeValue(string tag, string attributeName)
    {
        int searchFrom = 0;

        while (searchFrom < tag.Length)
        {
            int start = tag.IndexOf(attributeName, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                return null;
            }

            bool leftBoundary = start == 0 ||
                                char.IsWhiteSpace(tag[start - 1]) ||
                                tag[start - 1] == '<' ||
                                tag[start - 1] == '/';
            int cursor = start + attributeName.Length;

            if (!leftBoundary)
            {
                searchFrom = cursor;
                continue;
            }

            SkipWhitespace(tag, ref cursor);
            if (cursor >= tag.Length || tag[cursor] != '=')
            {
                searchFrom = cursor;
                continue;
            }

            cursor++;
            SkipWhitespace(tag, ref cursor);
            if (cursor >= tag.Length)
            {
                return null;
            }

            char quote = tag[cursor] is '"' or '\'' ? tag[cursor++] : '\0';
            int valueStart = cursor;

            while (cursor < tag.Length)
            {
                char current = tag[cursor];
                if ((quote != '\0' && current == quote) ||
                    (quote == '\0' && (char.IsWhiteSpace(current) || current == '>')))
                {
                    break;
                }

                cursor++;
            }

            return tag.Substring(valueStart, cursor - valueStart);
        }

        return null;
    }

    private static bool HasClass(string? classValue, string expectedClass)
    {
        if (classValue is null)
        {
            return false;
        }

        return classValue.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Any(value => string.Equals(value, expectedClass, StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasAttributeValue(string tag, string attributeName, string expectedValue)
    {
        return string.Equals(
            GetAttributeValue(tag, attributeName),
            expectedValue,
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsMoodlePermissionPage(string html)
    {
        bool structuredError =
            html.IndexOf("class=\"errormessage\"", StringComparison.OrdinalIgnoreCase) >= 0 ||
            html.IndexOf("class='errormessage'", StringComparison.OrdinalIgnoreCase) >= 0 ||
            html.IndexOf("class=\"errorbox\"", StringComparison.OrdinalIgnoreCase) >= 0 ||
            html.IndexOf("class='errorbox'", StringComparison.OrdinalIgnoreCase) >= 0 ||
            html.IndexOf("class=\"alert alert-danger", StringComparison.OrdinalIgnoreCase) >= 0 ||
            html.IndexOf("class='alert alert-danger", StringComparison.OrdinalIgnoreCase) >= 0;

        if (!structuredError)
        {
            return false;
        }

        return html.IndexOf("you do not have permission", StringComparison.OrdinalIgnoreCase) >= 0 ||
               html.IndexOf("you do not currently have permissions", StringComparison.OrdinalIgnoreCase) >= 0 ||
               html.IndexOf("you don't have permission", StringComparison.OrdinalIgnoreCase) >= 0 ||
               html.IndexOf("not authorised", StringComparison.OrdinalIgnoreCase) >= 0 ||
               html.IndexOf("not authorized", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static string CreateServicePayload(bool listPage, int offset)
    {
        // Use the site's default course fields. Older Moodle versions reject a field projection argument.
        var request = new
        {
            index = 0,
            methodname = EnrolledCoursesMethod,
            args = new
            {
                classification = listPage ? "allincludinghidden" : "all",
                limit = listPage ? CourseListPageSize : 1,
                offset,
                sort = listPage ? "fullname ASC, id ASC" : "fullname ASC"
            }
        };

        return JsonSerializer.Serialize(new[] { request });
    }

    private static MoodleProbeResult ParseApiResponse(string body, bool listPage)
    {
        using JsonDocument document = JsonDocument.Parse(
            body,
            new JsonDocumentOptions { MaxDepth = 64 });

        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() != 1)
        {
            return Result(ProbeStatus.UnexpectedResponse, ProbeFailureStage.CoursesService);
        }

        JsonElement envelope = root[0];
        if (envelope.ValueKind != JsonValueKind.Object ||
            !envelope.TryGetProperty("error", out JsonElement errorElement))
        {
            return Result(ProbeStatus.UnexpectedResponse, ProbeFailureStage.CoursesService);
        }

        if (errorElement.ValueKind == JsonValueKind.True)
        {
            return ParseMoodleError(envelope);
        }

        if (errorElement.ValueKind != JsonValueKind.False ||
            !envelope.TryGetProperty("data", out JsonElement data) ||
            data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("courses", out JsonElement courses) ||
            courses.ValueKind != JsonValueKind.Array)
        {
            return Result(ProbeStatus.UnexpectedResponse, ProbeFailureStage.CoursesService);
        }

        int? nextOffset = null;
        if (listPage)
        {
            if (courses.GetArrayLength() > CourseListPageSize ||
                !data.TryGetProperty("nextoffset", out JsonElement nextOffsetElement) ||
                nextOffsetElement.ValueKind != JsonValueKind.Number ||
                !nextOffsetElement.TryGetInt32(out int value))
            {
                return Result(ProbeStatus.UnexpectedResponse, ProbeFailureStage.CoursesPagination);
            }

            nextOffset = value;
        }

        var parsedCourses = new List<CourseSample>();
        foreach (JsonElement course in courses.EnumerateArray())
        {
            if (ParseCourse(course) is not { } parsed)
                return Result(ProbeStatus.UnexpectedResponse, ProbeFailureStage.CoursesService);

            parsedCourses.Add(parsed);
            if (!listPage)
                break;
        }

        return new MoodleProbeResult(
            parsedCourses.Count == 0 ? ProbeStatus.NoCourses : ProbeStatus.Success,
            parsedCourses.FirstOrDefault())
        {
            Courses = parsedCourses.AsReadOnly(),
            NextOffset = nextOffset
        };
    }

    private static CourseSample? ParseCourse(JsonElement course)
    {
        if (course.ValueKind != JsonValueKind.Object ||
            !course.TryGetProperty("id", out JsonElement idElement) ||
            idElement.ValueKind != JsonValueKind.Number ||
            !idElement.TryGetInt64(out long id) ||
            id <= 0 ||
            !course.TryGetProperty("fullname", out JsonElement nameElement) ||
            nameElement.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string? name = nameElement.GetString();
        if (string.IsNullOrWhiteSpace(name))
            return null;

        return new CourseSample(id, name)
        {
            StartDate = ReadCourseDate(course, "startdate"),
            EndDate = ReadCourseDate(course, "enddate")
        };
    }

    private static DateTimeOffset? ReadCourseDate(JsonElement course, string property)
    {
        if (course.TryGetProperty(property, out JsonElement date) &&
            date.ValueKind == JsonValueKind.Number &&
            date.TryGetInt64(out long seconds) &&
            seconds > 0 && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }

        return null;
    }

    private static MoodleProbeResult ParseMoodleError(JsonElement envelope)
    {
        MoodleProbeResult failure = Result(ProbeStatus.UnexpectedResponse, ProbeFailureStage.CoursesServiceError);
        JsonElement codeElement;
        if (!envelope.TryGetProperty("errorcode", out codeElement) &&
            (!envelope.TryGetProperty("exception", out JsonElement exception) ||
             exception.ValueKind != JsonValueKind.Object ||
             !exception.TryGetProperty("errorcode", out codeElement)))
        {
            return failure;
        }

        if (codeElement.ValueKind != JsonValueKind.String ||
            codeElement.GetString() is not { Length: > 0 and <= 64 } code)
        {
            return failure;
        }

        // Pass only recognized Moodle codes to the UI. Server messages and debug details can contain private data.
        string normalizedCode = code.ToLowerInvariant();
        return normalizedCode switch
        {
            "invalidsesskey" or
            "requireloginerror" or
            "servicerequireslogin" or
            "sessionexpired" or
            "invalidsessionkey" => Result(ProbeStatus.AuthenticationRequired),
            "nopermissions" or
            "nopermission" or
            "accessdenied" or
            "accessexception" or
            "permissiondenied" or
            "forbidden" => Result(ProbeStatus.PermissionDenied),
            "invalidparameter" or
            "invalidresponse" or
            "codingerror" or
            "dmlreadexception" or
            "generalexceptionmessage" or
            "servicenotavailable" => failure with { MoodleErrorCode = normalizedCode },
            _ => failure
        };
    }

    private static MoodleProbeResult Result(ProbeStatus status, ProbeFailureStage? stage = null)
    {
        return new MoodleProbeResult(status)
        {
            FailureStage = status == ProbeStatus.UnexpectedResponse ? stage : null
        };
    }

    private static void RememberCookiePaths(
        HashSet<string> cookiePaths,
        HttpResponseMessage response,
        Uri requestUri)
    {
        AddCookiePath(cookiePaths, requestUri.AbsolutePath);
        AddCookiePath(cookiePaths, GetDefaultCookiePath(requestUri.AbsolutePath));

        if (!response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? values) ||
            values is null)
        {
            return;
        }

        foreach (string header in values)
        {
            string[] attributes = header.Split(';');
            for (int index = 1; index < attributes.Length; index++)
            {
                string attribute = attributes[index].Trim();
                int equals = attribute.IndexOf('=');
                if (equals <= 0 ||
                    !string.Equals(
                        attribute[..equals].Trim(),
                        "path",
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string path = attribute[(equals + 1)..].Trim().Trim('"').Trim('\'');
                AddCookiePath(cookiePaths, path);
            }
        }
    }

    private static string GetDefaultCookiePath(string requestPath)
    {
        int lastSlash = requestPath.LastIndexOf('/');
        return lastSlash <= 0 ? "/" : requestPath[..lastSlash];
    }

    private static void AddCookiePath(HashSet<string> paths, string? path)
    {
        if (string.IsNullOrEmpty(path) ||
            path.Length > 1024 ||
            !path.StartsWith("/", StringComparison.Ordinal) ||
            path.Contains('?') ||
            path.Contains('#') ||
            path.Contains('\\'))
        {
            return;
        }

        foreach (char character in path)
        {
            if (char.IsControl(character))
            {
                return;
            }
        }

        if (paths.Count < MaxCookiePaths || paths.Contains(path))
        {
            paths.Add(path);
        }
    }

    private static IReadOnlyList<MoodleCookie> CollectSessionCookies(
        CookieContainer cookieContainer,
        HashSet<string> cookiePaths)
    {
        var selected = new Dictionary<(string Name, string Path), MoodleCookie>();

        foreach (string path in cookiePaths)
        {
            Uri scopeUri = new UriBuilder(MoodleOrigin) { Path = path }.Uri;
            foreach (Cookie cookie in cookieContainer.GetCookies(scopeUri))
            {
                if (!cookie.Name.StartsWith("MoodleSession", StringComparison.Ordinal))
                {
                    continue;
                }

                DateTimeOffset? expiresUtc = cookie.Expires == DateTime.MinValue
                    ? null
                    : new DateTimeOffset(cookie.Expires).ToUniversalTime();

                if (expiresUtc is DateTimeOffset expiry && expiry <= DateTimeOffset.UtcNow)
                {
                    continue;
                }

                var selectedCookie = new MoodleCookie(
                    cookie.Name,
                    cookie.Value,
                    string.IsNullOrEmpty(cookie.Path) ? "/" : cookie.Path,
                    expiresUtc,
                    cookie.HttpOnly);

                if (MoodleCookieRules.IsValid(selectedCookie))
                {
                    selected[(selectedCookie.Name, selectedCookie.Path)] = selectedCookie;
                }
            }
        }

        return selected.Values.ToArray();
    }

    private enum CourseQuery { Sample, AnonymousSample, FullList }

    private sealed record PageFetchResult(HttpResponseMessage? Response, ProbeStatus? Status);

    private sealed class ResponseLimitExceededException : Exception
    {
    }
}

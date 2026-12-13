using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;

namespace MoodleCourseDownloader.Core;

public sealed partial class MoodleClient
{
    private const string CourseStateMethod = "core_courseformat_get_state";
    private const int MaxCourseStateBytes = 4 * 1024 * 1024;

    public static Uri CoursePageUri(long courseId) =>
        new(MoodleOrigin, "/course/view.php?id=" + courseId.ToString(CultureInfo.InvariantCulture));

    public Task<MoodleDirectoryResult> GetCourseDirectoryAsync(
        long courseId, IReadOnlyList<MoodleCookie> cookies, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(courseId);
        return WithContentSessionAsync(cookies, ProbeTimeout, status => new MoodleDirectoryResult(status),
            async (client, token) =>
            {
                var cookiePaths = new HashSet<string>(StringComparer.Ordinal);
                PageFetchResult pageFetch = await FetchCoursesPageAsync(client, cookiePaths, token).ConfigureAwait(false);
                if (pageFetch.Status is ProbeStatus failure)
                    return new MoodleDirectoryResult(failure);

                using HttpResponseMessage page = pageFetch.Response!;
                if (page.StatusCode != HttpStatusCode.OK)
                    return new MoodleDirectoryResult(ClassifyHttpStatus(page.StatusCode) ?? ProbeStatus.UnexpectedResponse);

                string html = await ReadBoundedTextAsync(page.Content, MaxPageBytes, token).ConfigureAwait(false);
                if (IsMoodleLoginPage(html))
                    return new MoodleDirectoryResult(ProbeStatus.AuthenticationRequired);
                if (IsMoodlePermissionPage(html))
                    return new MoodleDirectoryResult(ProbeStatus.PermissionDenied);
                if (!TryReadSesskey(html, out string sesskey))
                    return new MoodleDirectoryResult(ProbeStatus.UnexpectedResponse);

                Uri endpoint = new(MoodleOrigin, $"/lib/ajax/service.php?info={CourseStateMethod}&sesskey={Uri.EscapeDataString(sesskey)}");
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = JsonContent.Create(new[] { new { index = 0, methodname = CourseStateMethod, args = new { courseid = courseId } } })
                };
                using HttpResponseMessage response = await client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if (IsRedirectStatus(response.StatusCode))
                    return new MoodleDirectoryResult(ClassifyApiRedirect(response, endpoint));
                if (response.StatusCode != HttpStatusCode.OK)
                    return new MoodleDirectoryResult(ClassifyHttpStatus(response.StatusCode) ?? ProbeStatus.UnexpectedResponse);

                string body = await ReadBoundedTextAsync(response.Content, MaxCourseStateBytes, token).ConfigureAwait(false);
                if (IsMoodleLoginPage(body))
                    return new MoodleDirectoryResult(ProbeStatus.AuthenticationRequired);
                return ParseCourseDirectory(body, courseId);
            }, cancellationToken);
    }

    private static MoodleDirectoryResult ParseCourseDirectory(string body, long courseId)
    {
        using var envelope = JsonDocument.Parse(body);
        if (envelope.RootElement.ValueKind != JsonValueKind.Array || envelope.RootElement.GetArrayLength() != 1)
            return new(ProbeStatus.UnexpectedResponse);
        JsonElement call = envelope.RootElement[0];
        if (call.ValueKind != JsonValueKind.Object || !call.TryGetProperty("error", out JsonElement error))
            return new(ProbeStatus.UnexpectedResponse);
        if (error.ValueKind == JsonValueKind.True)
            return new(ParseMoodleError(call).Status);
        if (error.ValueKind != JsonValueKind.False || !call.TryGetProperty("data", out JsonElement data))
            return new(ProbeStatus.UnexpectedResponse);

        // Moodle 4.x wraps the serialized course editor state in a JSON string.
        using var stateDocument = data.ValueKind == JsonValueKind.String ? JsonDocument.Parse(data.GetString()!) : null;
        JsonElement root = stateDocument?.RootElement ?? data;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("course", out JsonElement course) || course.ValueKind != JsonValueKind.Object ||
            !course.TryGetProperty("id", out JsonElement id) || ReadStateId(id) != courseId ||
            !TryGetStateArray(course, "sectionlist", out JsonElement order) ||
            !TryGetStateArray(root, "section", out JsonElement sections) ||
            !TryGetStateArray(root, "cm", out JsonElement modules))
            return new(ProbeStatus.UnexpectedResponse);

        var sectionsById = new Dictionary<long, JsonElement>();
        foreach (JsonElement section in sections.EnumerateArray())
        {
            if (section.ValueKind == JsonValueKind.Object && section.TryGetProperty("id", out JsonElement sectionId) &&
                ReadStateId(sectionId) is > 0 and var key)
                sectionsById.TryAdd(key, section);
        }

        var modulesById = new Dictionary<long, MoodleCourseItem>();
        foreach (JsonElement entry in modules.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object || !IsStateFlag(entry, "uservisible", true) ||
                IsStateFlag(entry, "accessvisible", false) || IsStateFlag(entry, "stealth", true) ||
                !entry.TryGetProperty("id", out JsonElement moduleId) || ReadStateId(moduleId) is not (> 0 and var key) ||
                ReadStateText(entry, "module") is not { } module)
                continue;

            string? url = ReadStateText(entry, "url");
            if (module == "folder" && url is null)
                url = FolderPageUri(key).AbsoluteUri; // An inline folder can have no activity link in the editor state.
            if (url is null || !Uri.TryCreate(MoodleOrigin, url, out Uri? uri) || !IsSameOrigin(uri) ||
                !uri.AbsolutePath.StartsWith("/mod/", StringComparison.Ordinal))
                continue;

            if ((module == "resource" && uri.AbsolutePath != "/mod/resource/view.php") ||
                (module == "folder" && uri.AbsolutePath != "/mod/folder/view.php"))
                continue;
            string name = ReadStateText(entry, "name") ?? $"活动 {key}";
            long revision = entry.TryGetProperty("timemodified", out var modified) ? ReadStateId(modified) : 0;
            modulesById.TryAdd(key, new(key, name, module, uri) { ContentRevision = revision > 0 ? revision : null });
        }

        var results = new List<MoodleCourseSection>();
        var emittedSections = new HashSet<long>();
        var emittedModules = new HashSet<long>();
        foreach (JsonElement sectionId in order.EnumerateArray())
        {
            long key = ReadStateId(sectionId);
            if (!sectionsById.TryGetValue(key, out JsonElement section) || !emittedSections.Add(key) ||
                IsStateFlag(section, "visible", false))
                continue;

            var items = new List<MoodleCourseItem>();
            if (TryGetStateArray(section, "cmlist", out JsonElement moduleOrder))
            {
                foreach (JsonElement moduleId in moduleOrder.EnumerateArray())
                {
                    long moduleKey = ReadStateId(moduleId);
                    if (modulesById.TryGetValue(moduleKey, out MoodleCourseItem? item) && emittedModules.Add(moduleKey))
                        items.Add(item);
                }
            }
            string name = ReadStateText(section, "title") ?? "课程资料";
            results.Add(new(name, items.AsReadOnly()));
        }

        return new(ProbeStatus.Success, results.AsReadOnly());
    }

    private static bool TryGetStateArray(JsonElement parent, string name, out JsonElement value) =>
        parent.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Array;

    private static string? ReadStateText(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String &&
        WebUtility.HtmlDecode(value.GetString())?.Trim() is { Length: > 0 } text ? text : null;

    private static long ReadStateId(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetInt64(out long number) => number,
        JsonValueKind.String when long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out long number) => number,
        _ => 0
    };

    private static bool IsStateFlag(JsonElement parent, string name, bool expected) =>
        parent.TryGetProperty(name, out JsonElement value) &&
        (value.ValueKind == (expected ? JsonValueKind.True : JsonValueKind.False) ||
         (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) && number == (expected ? 1 : 0)));

    private async Task<T> WithContentSessionAsync<T>(IReadOnlyList<MoodleCookie> cookies, TimeSpan timeLimit,
        Func<ProbeStatus, T> failure, Func<HttpClient, CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (cookies.Count == 0)
            return failure(ProbeStatus.AuthenticationRequired);
        if (cookies.Count > MaxInputCookies || cookies.Any(cookie => !MoodleCookieRules.IsValid(cookie)))
            return failure(ProbeStatus.UnexpectedResponse);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeLimit);
        try
        {
            var jar = new CookieContainer(256, MaxInputCookies, 8192);
            SeedCookies(jar, new HashSet<string>(StringComparer.Ordinal), cookies);
            using var client = new HttpClient(_handlerFactory(jar)) { Timeout = Timeout.InfiniteTimeSpan };
            return await action(client, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or TimeoutException)
        {
            return failure(ProbeStatus.NetworkError);
        }
        catch (Exception ex) when (ex is JsonException or ResponseLimitExceededException or CookieException)
        {
            return failure(ProbeStatus.UnexpectedResponse);
        }
    }
}

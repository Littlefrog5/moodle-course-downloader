using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using MoodleCourseDownloader.Core;

internal static partial class Program
{
    private const string CourseState = """
        {
          "course": {"id":"13848","sectionlist":["81","85","89"]},
          "section":[
            {"id":"85","title":"Week 1 &amp; Lab","visible":true,"cmlist":["211","210","213","214","215","216"]},
            {"id":"89","title":"Hidden","visible":false,"cmlist":["217"]},
            {"id":"81","title":"General","visible":true,"cmlist":[]}
          ],
          "cm":[
            {"id":"210","name":"Lab","module":"assign","uservisible":true,"url":"/mod/assign/view.php?id=210"},
            {"id":"211","name":"Lecture","module":"resource","uservisible":true,"url":"https://l.xmu.edu.my/mod/resource/view.php?id=211"},
            {"id":"213","name":"Unavailable","module":"resource","uservisible":false,"url":"/mod/resource/view.php?id=213"},
            {"id":"214","name":"Stealth","module":"resource","uservisible":true,"stealth":true,"url":"/mod/resource/view.php?id=214"},
            {"id":"215","name":"Untrusted origin","module":"url","uservisible":true,"url":"https://example.invalid/mod/url/view.php?id=215"},
            {"id":"216","name":"Locked","module":"resource","uservisible":true,"accessvisible":false,"url":"/mod/resource/view.php?id=216"},
            {"id":"217","name":"Hidden section","module":"resource","uservisible":true,"url":"/mod/resource/view.php?id=217"}
          ]
        }
        """;

    private static async Task CourseDirectoryOrder()
    {
        int requests = 0;
        var client = Client(async (jar, request, token) =>
        {
            Uri uri = request.RequestUri!;
            Expect(jar.GetCookies(uri).Any(cookie => cookie.Value == FakeSecret), "Expected Moodle cookie.");
            if (++requests == 1)
            {
                Equal("/my/courses.php", uri.AbsolutePath);
                return Html(CoursesPage);
            }
            Equal(HttpMethod.Post, request.Method);
            Equal("/lib/ajax/service.php", uri.AbsolutePath);
            Expect(uri.Query.Contains($"sesskey={FakeSesskey}", StringComparison.Ordinal), "Missing Moodle sesskey.");
            using var requestJson = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Equal("core_courseformat_get_state", requestJson.RootElement[0].GetProperty("methodname").GetString());
            Equal(13848, requestJson.RootElement[0].GetProperty("args").GetProperty("courseid").GetInt32());
            return Json(JsonSerializer.Serialize(new[] { new { error = false, data = CourseState } }));
        });

        MoodleDirectoryResult result = await client.GetCourseDirectoryAsync(13848, [Cookie]);
        Equal(2, requests);
        Equal(ProbeStatus.Success, result.Status);
        var sections = result.Sections ?? throw new InvalidOperationException("Missing course sections.");
        Equal("General|Week 1 & Lab", string.Join('|', sections.Select(section => section.Name)));
        Equal("211|210", string.Join('|', sections[1].Items.Select(item => item.Id)));
        Expect(sections[1].Items[0].IsFile && !sections[1].Items[1].IsFile, "Wrong module presentation.");
    }

    private static async Task CourseDirectoryFailures()
    {
        var cases = new[]
        {
            (Payload: """[{"error":false,"data":{"course":{"id":13848,"sectionlist":[]},"section":[],"cm":[]}}]""", Status: ProbeStatus.Success),
            (Payload: """[{"error":true,"exception":{"errorcode":"invalidsesskey"}}]""", Status: ProbeStatus.AuthenticationRequired),
            (Payload: """[{"error":true,"exception":{"errorcode":"nopermissions"}}]""", Status: ProbeStatus.PermissionDenied),
            (Payload: """[{"error":false,"data":{"course":{"id":99999,"sectionlist":[]},"section":[],"cm":[]}}]""", Status: ProbeStatus.UnexpectedResponse)
        };
        foreach (var (payload, status) in cases)
        {
            var client = Client((_, request, _) => Task.FromResult(request.Method == HttpMethod.Get ? Html(CoursesPage) : Json(payload)));
            MoodleDirectoryResult result = await client.GetCourseDirectoryAsync(13848, [Cookie]);
            Equal(status, result.Status);
            if (status == ProbeStatus.Success)
                Equal(0, result.Sections!.Count);
        }
    }

    private static async Task CourseFilePreviewFormats()
    {
        var cases = new (byte[] Content, string? Extension)[]
        {
            ("%PDF-1.7 course fixture"u8.ToArray(), ".pdf"),
            ([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a], ".png"),
            ("PK unsupported fixture"u8.ToArray(), null)
        };
        foreach (var (bytes, extension) in cases)
        {
            int calls = 0;
            var client = Client((jar, request, _) =>
            {
                Uri uri = request.RequestUri!;
                Expect(jar.GetCookies(uri).Any(cookie => cookie.Value == FakeSecret), "Missing file session.");
                if (++calls == 1)
                {
                    Equal("/mod/resource/view.php?id=211&redirect=1", uri.PathAndQuery);
                    return Task.FromResult(FileRedirect("/pluginfile.php/301/mod_resource/content/1/lecture.pdf"));
                }
                Equal("/pluginfile.php/301/mod_resource/content/1/lecture.pdf", uri.AbsolutePath);
                return Task.FromResult(FilePayload(bytes));
            });
            MoodleCourseFileResult file = await client.PreviewCourseFileAsync(211, [Cookie]);
            Equal(2, calls);
            Equal(ProbeStatus.Success, file.Status);
            Equal("lecture.pdf", file.FileName);
            Equal(extension, file.PreviewExtension);
            Expect(extension is null ? file.PreviewBytes is null : file.PreviewBytes!.SequenceEqual(bytes), "Preview bytes were altered.");
        }
    }

    private static async Task CourseFileDownloads()
    {
        byte[] binary = "unmodified download bytes"u8.ToArray();
        DateTimeOffset modified = new(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var client = Client((_, request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.StartsWith("/mod/"))
                return Task.FromResult(FileRedirect("/pluginfile.php/301/mod_resource/content/1/lecture.docx"));
            HttpResponseMessage response = FilePayload(binary);
            response.Headers.ETag = new EntityTagHeaderValue("\"lecture-v1\"");
            response.Content.Headers.LastModified = modified;
            return Task.FromResult(response);
        });
        using var buffer = new MemoryStream();
        MoodleCourseFileResult saved = await client.DownloadCourseFileAsync(211, [Cookie], buffer);
        Equal(ProbeStatus.Success, saved.Status);
        Expect(buffer.ToArray().SequenceEqual(binary), "Download bytes were altered.");
        Equal("\"lecture-v1\"", saved.Version?.StrongETag);
        Equal<DateTimeOffset?>(modified, saved.Version?.LastModified);
        Equal<long?>(binary.LongLength, saved.Version?.ContentLength);
        Equal<long?>(1, saved.Version?.ResourceRevision);

        foreach (var (location, status) in new[]
        {
            ("https://cas.xmu.edu.my/cas/login", ProbeStatus.AuthenticationRequired),
            ("https://example.invalid/pluginfile.php/lecture.pdf", ProbeStatus.UnexpectedResponse),
            ("/login/logout.php", ProbeStatus.UnexpectedResponse)
        })
        {
            int calls = 0;
            var redirecting = Client((_, _, _) => { calls++; return Task.FromResult(FileRedirect(location)); });
            Equal(status, (await redirecting.PreviewCourseFileAsync(211, [Cookie])).Status);
            Equal(1, calls);
        }
    }

    private static async Task CourseFileVersionUsesHeadWithoutReadingBodyOrStoringQuery()
    {
        const string privateQuery = "ticket=version-query-secret";
        DateTimeOffset modified = new(2026, 12, 2, 10, 15, 0, TimeSpan.Zero);
        int requests = 0;
        var client = Client((jar, request, _) =>
        {
            requests++;
            Equal(HttpMethod.Head, request.Method);
            Expect(jar.GetCookies(request.RequestUri!).Any(cookie => cookie.Value == FakeSecret), "Expected the authenticated file session.");
            if (requests == 1)
            {
                Equal("/mod/resource/view.php?id=211&redirect=1", request.RequestUri!.PathAndQuery);
                return Task.FromResult(FileRedirect($"/pluginfile.php/301/mod_resource/content/17/lecture.pdf?{privateQuery}"));
            }

            Equal($"/pluginfile.php/301/mod_resource/content/17/lecture.pdf?{privateQuery}", request.RequestUri!.PathAndQuery);
            var response = HeadMetadataResponse(HttpStatusCode.OK, "\"lecture-v17\"", modified, 4096);
            return Task.FromResult(response);
        });

        MoodleCourseFileResult result = await client.GetCourseFileVersionAsync(211, [Cookie]);
        Equal(ProbeStatus.Success, result.Status);
        Equal(2, requests);
        Equal("lecture.pdf", result.FileName);
        Equal("\"lecture-v17\"", result.Version?.StrongETag);
        Equal<DateTimeOffset?>(modified, result.Version?.LastModified);
        Equal<long?>(4096, result.Version?.ContentLength);
        Equal<long?>(17, result.Version?.ResourceRevision);
        Equal<long?>(null, result.Version?.ActivityRevision);
        Expect(!result.ToString().Contains(privateQuery, StringComparison.Ordinal), "The result must not retain URL query data.");
    }

    private static async Task CourseFileVersionLeavesWeakAndMissingHeadersUnknown()
    {
        int requests = 0;
        var client = Client((_, request, _) =>
        {
            requests++;
            Equal(HttpMethod.Head, request.Method);
            return Task.FromResult(request.RequestUri!.AbsolutePath.StartsWith("/mod/")
                ? FileRedirect("/pluginfile.php/301/mod_resource/content/-2/lecture.pdf")
                : HeadMetadataResponse(HttpStatusCode.OK, "W/\"weak-v1\"", null, null));
        });

        MoodleCourseFileResult result = await client.GetCourseFileVersionAsync(211, [Cookie]);
        Equal(ProbeStatus.Success, result.Status);
        Equal(2, requests);
        Equal<string?>(null, result.Version?.StrongETag);
        Equal<DateTimeOffset?>(null, result.Version?.LastModified);
        Equal<long?>(null, result.Version?.ContentLength);
        Equal<long?>(null, result.Version?.ResourceRevision);
        Equal<long?>(null, result.Version?.ActivityRevision);
    }

    private static async Task CourseFileVersionDoesNotGetWhenHeadIsUnsupported()
    {
        int requests = 0;
        var client = Client((_, request, _) =>
        {
            requests++;
            Equal(HttpMethod.Head, request.Method);
            return Task.FromResult(request.RequestUri!.AbsolutePath.StartsWith("/mod/")
                ? FileRedirect("/pluginfile.php/301/mod_resource/content/8/lecture.pdf")
                : HeadMetadataResponse(HttpStatusCode.MethodNotAllowed, null, null, null));
        });

        MoodleCourseFileResult result = await client.GetCourseFileVersionAsync(211, [Cookie]);
        Equal(ProbeStatus.UnexpectedResponse, result.Status);
        Equal(2, requests);
        Equal<long?>(8, result.Version?.ResourceRevision);
        Equal<string?>(null, result.Version?.StrongETag);
    }

    private static async Task CourseFileVersionRejectsUnsafeRedirects()
    {
        foreach (var (location, expected) in new[]
        {
            ("/login/index.php", ProbeStatus.AuthenticationRequired),
            ("https://cas.xmu.edu.my/cas/login", ProbeStatus.AuthenticationRequired),
            ("https://example.invalid/pluginfile.php/301/mod_resource/content/1/file.pdf", ProbeStatus.UnexpectedResponse),
            ("/course/view.php?id=1", ProbeStatus.UnexpectedResponse)
        })
        {
            int requests = 0;
            var client = Client((_, request, _) =>
            {
                requests++;
                Equal(HttpMethod.Head, request.Method);
                return Task.FromResult(FileRedirect(location));
            });

            Equal(expected, (await client.GetCourseFileVersionAsync(211, [Cookie])).Status);
            Equal(1, requests);
        }
    }

    private static async Task CourseFileSizeLimit()
    {
        var client = Client((_, _, _) =>
        {
            HttpResponseMessage response = FilePayload("%PDF-1.7 sample"u8.ToArray());
            response.Content.Headers.ContentLength = 33 * 1024 * 1024;
            return Task.FromResult(response);
        });
        MoodleCourseFileResult result = await client.PreviewCourseFileAsync(211, [Cookie]);
        Equal(ProbeStatus.Success, result.Status);
        Expect(result.PreviewTooLarge && result.PreviewBytes is null, "Expected a download-only result for a large PDF.");
    }

    private static HttpResponseMessage FileRedirect(string destination)
    {
        var message = new HttpResponseMessage(HttpStatusCode.SeeOther);
        message.Headers.Location = new Uri(destination, UriKind.RelativeOrAbsolute);
        return message;
    }

    private static HttpResponseMessage FilePayload(byte[] bytes)
    {
        var message = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        message.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment");
        return message;
    }

    private static HttpResponseMessage HeadMetadataResponse(HttpStatusCode status, string? etag,
        DateTimeOffset? modified, long? contentLength)
    {
        var message = new HttpResponseMessage(status) { Content = new UnreadableHttpContent() };
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        if (etag is not null)
            message.Headers.ETag = EntityTagHeaderValue.Parse(etag);
        message.Content.Headers.LastModified = modified;
        message.Content.Headers.ContentLength = contentLength;
        return message;
    }

    private sealed class UnreadableHttpContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.FromException(new InvalidOperationException("A HEAD response body was read."));

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromException<Stream>(new InvalidOperationException("A HEAD response body was read."));
    }
}

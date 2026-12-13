using System.Net;
using System.Text;
using MoodleCourseDownloader.Core;

internal static partial class Program
{
    private static async Task Ajax(
        string payload,
        ProbeStatus status,
        ProbeFailureStage? stage = null,
        string? moodleErrorCode = null,
        HttpStatusCode responseStatus = HttpStatusCode.OK)
    {
        var client = Client((_, request, _) =>
        {
            if (request.Method == HttpMethod.Get)
                return Task.FromResult(Html(CoursesPage));

            var response = Json(payload);
            response.StatusCode = responseStatus;
            return Task.FromResult(response);
        });
        var result = await client.ProbeAsync([Cookie]);
        Equal(status, result.Status);
        Equal(stage, result.FailureStage);
        Equal(moodleErrorCode, result.MoodleErrorCode);
        string diagnostics = result.ToString();
        Expect(!diagnostics.Contains("RAW_SERVER_MESSAGE_SENTINEL", StringComparison.Ordinal) &&
               !diagnostics.Contains("DEBUG_STACK_SENTINEL", StringComparison.Ordinal) &&
               !diagnostics.Contains("unapproved_private_code_731", StringComparison.Ordinal),
            "The probe result exposed raw Moodle error details.");
    }

    private static async Task MoodleErrorCodes()
    {
        string[] codes =
        [
            "invalidparameter",
            "invalidresponse",
            "codingerror",
            "dmlreadexception",
            "generalexceptionmessage",
            "servicenotavailable"
        ];

        foreach (string code in codes)
        {
            string direct = $$"""[{"error":true,"errorcode":"{{code}}","message":"RAW_SERVER_MESSAGE_SENTINEL","debuginfo":"DEBUG_STACK_SENTINEL"}]""";
            string nested = $$$"""[{"error":true,"exception":{"errorcode":"{{{code}}}","message":"RAW_SERVER_MESSAGE_SENTINEL","debuginfo":"DEBUG_STACK_SENTINEL"}}]""";
            await Ajax(direct, ProbeStatus.UnexpectedResponse, ProbeFailureStage.CoursesServiceError, code);
            await Ajax(nested, ProbeStatus.UnexpectedResponse, ProbeFailureStage.CoursesServiceError, code);
        }
    }

    private static async Task UntrustedMoodleErrorDetails()
    {
        await Ajax(
            """[{"error":true,"errorcode":"unapproved_private_code_731","message":"RAW_SERVER_MESSAGE_SENTINEL","debuginfo":"DEBUG_STACK_SENTINEL"}]""",
            ProbeStatus.UnexpectedResponse,
            ProbeFailureStage.CoursesServiceError);
        await Ajax(
            """[{"error":true,"exception":{"message":"RAW_SERVER_MESSAGE_SENTINEL","debuginfo":"DEBUG_STACK_SENTINEL"}}]""",
            ProbeStatus.UnexpectedResponse,
            ProbeFailureStage.CoursesServiceError);
    }

    private static Task Http400MoodleError() => Ajax(
        """[{"error":true,"errorcode":"invalidparameter","message":"RAW_SERVER_MESSAGE_SENTINEL","debuginfo":"DEBUG_STACK_SENTINEL"}]""",
        ProbeStatus.UnexpectedResponse, ProbeFailureStage.CoursesServiceError, "invalidparameter", HttpStatusCode.BadRequest);

    private static async Task Redirect(string location, ProbeStatus? expected = null)
    {
        int requests = 0;
        var client = Client((_, _, _) =>
        {
            requests++;
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
            return Task.FromResult(response);
        });
        var result = await client.ProbeAsync([Cookie]);
        Expect(result.Status is not ProbeStatus.Success and not ProbeStatus.NoCourses, "A blocked redirect was accepted.");
        if (expected is not null)
            Equal(expected.Value, result.Status);
        Equal(1, requests);
    }

    private static async Task Single(
        HttpResponseMessage response,
        ProbeStatus status,
        ProbeFailureStage? stage = null)
    {
        var client = Client((_, _, _) => Task.FromResult(response));
        var result = await client.ProbeAsync([Cookie]);
        Equal(status, result.Status);
        Equal(stage, result.FailureStage);
        Equal<string?>(null, result.MoodleErrorCode);
    }

    private static async Task Failure(Exception exception)
    {
        var client = Client((_, _, _) => throw exception);
        Equal(ProbeStatus.NetworkError, (await client.ProbeAsync([Cookie])).Status);
    }

    private static async Task NoCookieControl()
    {
        int requests = 0;
        var client = Client(async (jar, request, token) =>
        {
            requests++;
            var uri = request.RequestUri!;
            Equal(0, jar.GetCookies(uri).Count);
            Expect(!request.Headers.Contains("Cookie"), "Anonymous request must not include a cookie.");
            Equal(HttpMethod.Post, request.Method);
            Equal("https://l.xmu.edu.my/lib/ajax/service.php?info=core_course_get_enrolled_courses_by_timeline_classification", uri.AbsoluteUri);
            var body = await request.Content!.ReadAsStringAsync(token);
            Expect(body.Contains("core_course_get_enrolled_courses_by_timeline_classification", StringComparison.Ordinal), "Expected enrolled-course method.");
            return Reply("""[{"error":true,"exception":{"errorcode":"requireloginerror"}}]""", "application/json");
        });
        var result = await client.ProbeAnonymousAsync();
        Equal(ProbeStatus.AuthenticationRequired, result.Status);
        Equal<string?>(null, result.MoodleErrorCode);
        Equal(1, requests);
        Expect(result.Course is null && result.UpdatedCookies is null, "No course or reusable session should be returned.");
    }

    private static MoodleClient Client(Func<CookieContainer, HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(jar => new FakeHandler((request, token) => send(jar, request, token)));

    private static HttpResponseMessage Html(string body) => Reply(body, "text/html");

    private static HttpResponseMessage Json(string body) => Reply(body, "application/json");

    private static HttpResponseMessage Reply(string body, string contentType) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, contentType) };

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected {expected}, received {actual}.");
    }

    private static void Expect(bool condition, string reason)
    {
        if (!condition)
            throw new InvalidOperationException(reason);
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}

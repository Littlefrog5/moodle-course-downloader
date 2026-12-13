using System.Net;
using System.Text.Json;
using MoodleCourseDownloader.Core;

internal static partial class Program
{
    private static async Task CoursesAcrossPages()
    {
        List<int> offsets = [];
        var refreshedCookie = Cookie with { Value = "fixture-refreshed-session" };
        var result = await ListFromFixture((offset, jar) =>
        {
            offsets.Add(offset);
            if (offset == 13)
                jar.Add(MoodleClient.Origin, new Cookie(refreshedCookie.Name, refreshedCookie.Value, "/")
                {
                    Secure = true,
                    HttpOnly = true
                });

            return offset switch
            {
                0 => CoursePage(4, new(11, "计算机与数学"), new(20, "Shared name")),
                4 => CoursePage(7, new(20, "Shared name"), new(21, "Shared name")),
                7 => CoursePage(12),
                12 => CoursePage(13, new CourseSample(33, "历史课程")),
                13 => CoursePage(13),
                _ => throw new InvalidOperationException($"Unexpected offset {offset}.")
            };
        });

        Equal(ProbeStatus.Success, result.Status);
        Expect(offsets.SequenceEqual(new[] { 0, 4, 7, 12, 13 }), "Course query did not follow the server's cursor.");
        Expect(result.Courses.Select(course => course.Id).SequenceEqual(new long[] { 11, 20, 21, 33 }),
            "Course IDs should remain in order while duplicate IDs are dropped.");
        Equal(new CourseSample(11, "计算机与数学"), result.Course);
        Expect(result.UpdatedCookies?.Single().Value == refreshedCookie.Value, "Expected the final page's updated cookie.");
    }

    private static async Task EmptyCourseList()
    {
        var result = await ListFromFixture((offset, _) => CoursePage(offset));
        Equal(ProbeStatus.NoCourses, result.Status);
        Equal(0, result.Courses.Count);
        Equal<CourseSample?>(null, result.Course);
    }

    private static async Task InvalidCoursePageCursors()
    {
        var missing = await ListFromFixture((_, _) => Json("""[{"error":false,"data":{"courses":[]}}]"""));
        var stalled = await ListFromFixture((offset, _) => CoursePage(offset, new CourseSample(11, "Fixture")));
        var regressed = await ListFromFixture((offset, _) => offset == 0
            ? CoursePage(3, new CourseSample(11, "Fixture")) : CoursePage(2));
        var stringCursor = await ListFromFixture((_, _) =>
            Json("""[{"error":false,"data":{"courses":[],"nextoffset":"0"}}]"""));

        foreach (var result in new[] { missing, stalled, regressed, stringCursor })
        {
            Equal(ProbeStatus.UnexpectedResponse, result.Status);
            Equal<ProbeFailureStage?>(ProbeFailureStage.CoursesPagination, result.FailureStage);
            Equal(0, result.Courses.Count);
        }
    }

    private static async Task MalformedLaterCourse()
    {
        var result = await ListFromFixture((_, _) =>
            CoursePage(2, new(11, "Good course"), new(0, "Invalid ID")));
        Equal(ProbeStatus.UnexpectedResponse, result.Status);
        Equal<ProbeFailureStage?>(ProbeFailureStage.CoursesService, result.FailureStage);
        Equal(0, result.Courses.Count);
    }

    private static async Task CourseListPageFailure()
    {
        var expired = await ListFromFixture((offset, _) => offset == 0 ? CoursePage(1, new CourseSample(11, "Fixture"))
            : Json("""[{"error":true,"exception":{"errorcode":"invalidsesskey"}}]"""));
        var retry = await ListFromFixture((offset, _) => offset == 0 ? CoursePage(1, new CourseSample(11, "Fixture"))
            : new(HttpStatusCode.ServiceUnavailable));

        Equal(ProbeStatus.AuthenticationRequired, expired.Status);
        Equal(ProbeStatus.NetworkError, retry.Status);
        foreach (var result in new[] { expired, retry })
        {
            Equal(0, result.Courses.Count);
            Equal<IReadOnlyList<MoodleCookie>?>(null, result.UpdatedCookies);
        }
    }

    private static async Task CourseListPageBudget()
    {
        int pages = 0;
        var result = await ListFromFixture((offset, _) =>
        {
            Equal(pages++, offset);
            return CoursePage(offset + 1);
        });

        Equal(128, pages);
        Equal(ProbeStatus.UnexpectedResponse, result.Status);
        Equal<ProbeFailureStage?>(ProbeFailureStage.CoursesPagination, result.FailureStage);
    }

    private static async Task<MoodleProbeResult> ListFromFixture(Func<int, CookieContainer, HttpResponseMessage> sendPage)
    {
        int coursesPageRequests = 0;
        var client = Client(async (jar, request, token) =>
        {
            var uri = request.RequestUri!;
            Equal(MoodleClient.Origin.Authority, uri.Authority);
            Equal("https", uri.Scheme);
            Expect(jar.GetCookies(uri).Any(cookie => cookie.Name == "MoodleSession"), "Missing the fixture session.");
            if (request.Method == HttpMethod.Get)
            {
                coursesPageRequests++;
                Equal("/my/courses.php", uri.AbsolutePath);
                return Html(CoursesPage);
            }

            Equal(HttpMethod.Post, request.Method);
            Equal("/lib/ajax/service.php", uri.AbsolutePath);
            Equal($"?sesskey={FakeSesskey}&info={Method}", uri.Query);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var payload = json.RootElement[0];
            Equal(Method, payload.GetProperty("methodname").GetString());
            var args = payload.GetProperty("args");
            Equal("allincludinghidden", args.GetProperty("classification").GetString());
            Equal(20, args.GetProperty("limit").GetInt32());
            Equal("fullname ASC, id ASC", args.GetProperty("sort").GetString());
            Expect(!args.TryGetProperty("requiredfields", out _), "Request used an incompatible Moodle argument.");
            return sendPage(args.GetProperty("offset").GetInt32(), jar);
        });

        var result = await client.ListCoursesAsync([Cookie]);
        Equal(1, coursesPageRequests);
        return result;
    }

    private static HttpResponseMessage CoursePage(int nextOffset, params CourseSample[] courses) =>
        Json(JsonSerializer.Serialize(new[]
        {
            new
            {
                error = false,
                data = new { courses = courses.Select(course => new { id = course.Id, fullname = course.Name }), nextoffset = nextOffset }
            }
        }));
}

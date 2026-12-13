using System.Net;
using System.Text.Json;
using MoodleCourseDownloader.Core;

internal static partial class Program
{
    private const string FakeSecret = "moodleSessionFixture-104d6f";
    private const string FakeSesskey = "AbCdEf1234";
    private const string Method = "core_course_get_enrolled_courses_by_timeline_classification";
    private const string CoursesPage = """
        <!doctype html><html><head><script>
        var M = {}; M.yui = {};
        M.cfg = {"wwwroot":"https:\/\/l.xmu.edu.my","sesskey":"AbCdEf1234","userId":42};
        </script></head><body id="page-my-courses" class="pagelayout-mydashboard">My courses</body></html>
        """;

    private static readonly MoodleCookie Cookie = new("MoodleSession", FakeSecret, "/", null, true);

    private static async Task<int> Main(string[] args)
    {
        if (args is ["--performance"]) return await MeasurePerformanceAsync();
        if (args is ["--verify-xmum-anonymous"])
        {
            var result = await new MoodleClient().ProbeAnonymousAsync();
            Console.WriteLine($"XMUM anonymous enrolled-course endpoint: {result.Status}");
            return result.Status == ProbeStatus.AuthenticationRequired ? 0 : 1;
        }

        if (args is ["--verify-cst301-zips", var courseRoot])
        {
            try { return await VerifyCst301Zips(courseRoot); }
            catch (Exception error)
            {
                Console.Error.WriteLine($"FAIL CST301 ZIP verification: {error.GetType().Name}: {error.Message}");
                return 1;
            }
        }

        if (args is ["--reopen-test-session", var sessionPath])
        {
            var loaded = new SessionStore(sessionPath).Load();
            if (loaded.Status != SessionLoadStatus.Loaded || loaded.Cookies is null)
                return 1;
            await ReadCourse(loaded.Cookies);
            Console.WriteLine($"pid={Environment.ProcessId} transport=mock-http course=426");
            return 0;
        }

        if (args is ["--reopen-test-accounts", var vaultPath])
        {
            var store = new AccountStore(vaultPath);
            if (store.Load().DefaultAccount is not { } account ||
                store.ReadDefaultPassword(account) != TestPassword ||
                !store.ReadDefaultSession(account).SequenceEqual([Cookie]))
                return 1;
            Console.WriteLine($"pid={Environment.ProcessId} saved-account=ok");
            return 0;
        }

        (string Name, Func<Task> Test)[] tests =
        [
            ("auth page and AJAX return the expected course", () => ReadCourse([Cookie])),
            ("authenticated empty course list", () => Ajax("""[{"error":false,"data":{"courses":[],"nextoffset":0}}]""", ProbeStatus.NoCourses)),
            ("Moodle login redirect", () => Redirect("/login/index.php", ProbeStatus.AuthenticationRequired)),
            ("SSO redirect does not forward cookies", () => Redirect("https://cas.xmu.edu.my/cas/login", ProbeStatus.AuthenticationRequired)),
            ("redirect to another port is blocked", () => Redirect("https://l.xmu.edu.my:8443/my/courses.php", ProbeStatus.UnexpectedResponse)),
            ("redirect to an unknown external host is blocked", () => Redirect("https://example.invalid/sso", ProbeStatus.UnexpectedResponse)),
            ("same-origin redirect outside the course pages is blocked", () => Redirect("/login/logout.php", ProbeStatus.UnexpectedResponse)),
            ("HTTP 200 login page", () => Single(Html("""<html><body id="page-login-index"><form id="login" action="/login/index.php"><input name="logintoken"><input type="password" name="password"></form></body></html>"""), ProbeStatus.AuthenticationRequired)),
            ("unrecognized HTML reports missing page configuration", () => Single(Html("<html><body>Service page</body></html>"), ProbeStatus.UnexpectedResponse, ProbeFailureStage.CoursesPageConfiguration)),
            ("HTTP 403 permission denied", () => Single(new(HttpStatusCode.Forbidden), ProbeStatus.PermissionDenied)),
            ("HTTP 401 requires login", () => Single(new(HttpStatusCode.Unauthorized), ProbeStatus.AuthenticationRequired)),
            ("HTTP 503 allows retry", () => Single(new(HttpStatusCode.ServiceUnavailable), ProbeStatus.NetworkError)),
            ("DNS failure allows retry", () => Failure(new HttpRequestException("simulated DNS error"))),
            ("timeout allows retry", () => Failure(new TaskCanceledException("simulated timeout", new TimeoutException()))),
            ("invalid Moodle sesskey requires login", () => Ajax("""[{"error":true,"exception":{"errorcode":"invalidsesskey"}}]""", ProbeStatus.AuthenticationRequired)),
            ("Moodle permission error remains permission denied", () => Ajax("""[{"error":true,"exception":{"errorcode":"nopermissions"}}]""", ProbeStatus.PermissionDenied)),
            ("malformed course response cannot prove login", () => Ajax("""[{"error":false,"data":{"courses":[{"id":0,"fullname":"invalid"}]}}]""", ProbeStatus.UnexpectedResponse, ProbeFailureStage.CoursesService)),
            ("Moodle service error is distinct from a missing session", () => Ajax("""[{"error":true,"exception":{"errorcode":"codingerror","message":"Synthetic server error"}}]""", ProbeStatus.UnexpectedResponse, ProbeFailureStage.CoursesServiceError, "codingerror")),
            ("allowlisted Moodle error codes are exposed from either standard location", MoodleErrorCodes),
            ("untrusted error values and server details are not exposed", UntrustedMoodleErrorDetails),
            ("HTTP 400 Moodle error preserves an allowlisted code", Http400MoodleError),
            ("HTTP 400 with course data cannot prove login", () => Ajax("""[{"error":false,"data":{"courses":[{"id":426,"fullname":"Moodle fixture"}]}}]""", ProbeStatus.UnexpectedResponse, ProbeFailureStage.CoursesService, responseStatus: HttpStatusCode.BadRequest)),
            ("negative control calls the course endpoint with no cookie or sesskey", NoCookieControl),
            ("course listing follows server offsets, deduplicates IDs and includes courses hidden on the dashboard", CoursesAcrossPages),
            ("course listing accepts an authenticated empty list", EmptyCourseList),
            ("course listing rejects missing, stalled and regressing cursors", InvalidCoursePageCursors),
            ("course listing rejects a malformed entry after a valid one", MalformedLaterCourse),
            ("course listing cannot report partial results after the session expires or the network fails", CourseListPageFailure),
            ("course listing bounds a server that keeps advancing empty pages", CourseListPageBudget),
            ("course listing reads optional Moodle startdate and enddate", CourseDatesFromMoodle),
            ("missing or invalid Moodle dates leave courses available", InvalidCourseDatesFromMoodle),
            ("titles recognize all four term formats and take precedence over dates", TitleBasedSemesters),
            ("course 11308 recognizes 09/2025 in its title", SlashMonthBeforeYearInTitle),
            ("conflicting and unsupported title terms cannot fall back to dates", BlockedTitleSemesters),
            ("course dates infer a term only in a single verified school calendar window", CalendarBasedSemesters),
            ("DPAPI file works in a new process", RestoreInNewProcess),
            ("missing, corrupt and unreadable cache are distinguishable", BrokenStore),
            ("invalid cookies cannot be saved", RejectInvalidCookie),
            ("account vault isolates defaults, revisions and sessions", AccountVaultLifecycle),
            ("first-run credentials preserve a competing default change", AccountVaultSetupCredentials),
            ("a separate process restores the saved default credentials and session", ReopenAccountVaultInNewProcess),
            ("corrupt or stale account updates cannot overwrite the vault", AccountVaultFailures),
            ("default login uses a fresh cookie jar, current token and one submission", DefaultLoginHandshake),
            ("unsafe, ambiguous and challenged login pages never receive a password", DefaultLoginRefusesUnexpectedForm),
            ("login never resends credentials on redirects, rejection or network errors", DefaultLoginDoesNotRetry),
            ..CoursePreferencesTests.Cases,
            ("course directory follows Moodle's section and activity order and filters inaccessible links", CourseDirectoryOrder),
            ("course directory distinguishes empty, expired and invalid results", CourseDirectoryFailures),
            ("directory cache coalesces same-key requests and keeps the last success on network failure", CatalogReadCoalescing),
            ("DPAPI catalogs restore classifications with no network and reject corruption and other account revisions", CatalogStorageIsolation),
            ("course file previews use the content signature and authenticated Moodle file endpoint", CourseFilePreviewFormats),
            ("course file downloads stream the original bytes and redirects stay on Moodle", CourseFileDownloads),
            ("course file previews stop at the size limit", CourseFileSizeLimit),
            ("version inspection follows final HEAD without requesting a body", CourseFileVersionUsesHeadWithoutReadingBodyOrStoringQuery),
            ("weak and missing version headers remain unknown", CourseFileVersionLeavesWeakAndMissingHeadersUnknown),
            ("unsupported HEAD does not fall back to download", CourseFileVersionDoesNotGetWhenHeadIsUnsupported),
            ("version inspection refuses unsafe redirects", CourseFileVersionRejectsUnsafeRedirects),
            ("folder version inspection uses the validated HEAD URL", FolderFileVersionUsesValidatedHeadUrl),
            ..LibraryStoreTests.Cases,
            ..LibraryTests.Cases,
            ("slow metadata publishes completed groups and resumes safely after cancellation", SlowMetadataPreviewAsync),
            ..ReviewPreviewTests.Cases,
            ..ReviewMatchingTests.Cases,
            ..WeekDownloadTests.Cases,
            ..PreviewApplicationCases,
            ..ZipActivityCases,
            ("material names resolve explicit types in the activity title or original filename", MaterialNames),
            ("material classification uses verified course conventions and precise section labels", MaterialContext),
            ("material classification flags unclear and contradictory names for review", MaterialUncertain),
            ("CST210 Lab filenames resolve the audited title conflicts with named evidence", MaterialCst210LabNames),
            ("Moodle folder lists expand nested original files and exclude links outside the visible tree", CourseFolderLinks),
            ("inline folders only expose files inside their own activity", CourseInlineFolder),
            ("folder and resource metadata handle authentication, permission and redirect failures", FolderAndMetadataFailures),
            ("folder members can be selected and reclassified individually on disk and in ZIP", BatchFolderSelections),
            ("scan retry preserves the identities of already listed files and downloads require confirmation", BatchRetryPreparation),
            ("destination-free review waits for a destination and uses the reviewed category", BatchReviewBeforeDestination),
            ("batch downloads only checked resources and saves original bytes without overwriting", BatchSelectedFiles),
            ("semester archive includes course and category structure and only current batch files", BatchSemesterArchive),
            ("batch classifies across weeks and reports conflicts independently of downloads", BatchClassifiesAcrossSections),
            ("batch retries only confirmed transfers and reports scan failures independently", BatchRetryFailures),
            ("expired batch stops immediately and can resume with refreshed cookies", BatchLoginRequired),
            ("cancelling during a file transfer keeps completed files and removes the partial file", BatchCancelTransfer),
            ("cancelling during ZIP creation keeps files and can retry just the ZIP", BatchCancelArchive),
            ("an activity-only course cannot create an empty semester archive", BatchNoFiles)
        ];

        tests = args switch
        {
            ["--deep-organize"] => DeepOrganizeTests(),
            ["--diagnostic-logs"] => DiagnosticLogTests(),
            _ => [.. tests, .. DeepOrganizeTests(), .. DiagnosticLogTests()]
        };
        int failed = 0;
        foreach (var (name, test) in tests)
        {
            try
            {
                await test();
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception error)
            {
                failed++;
                Console.Error.WriteLine($"FAIL {name}: {error.GetType().Name}: {error.Message}");
            }
        }
        Console.WriteLine($"{tests.Length - failed}/{tests.Length} passed.");
        return failed == 0 ? 0 : 1;
    }

    private static async Task ReadCourse(IReadOnlyList<MoodleCookie> cookies)
    {
        int requests = 0;
        var client = Client(async (jar, request, token) =>
        {
            var uri = request.RequestUri!;
            Equal(MoodleClient.Origin.Authority, uri.Authority);
            Equal("https", uri.Scheme);
            Expect(jar.GetCookies(uri).Any(c => c.Name == "MoodleSession" && c.Value == FakeSecret), "Expected test cookie on Moodle origin.");
            Equal(0, jar.GetCookies(new Uri("https://xmu.edu.my/")).Count);
            Equal(0, jar.GetCookies(new Uri("https://test.l.xmu.edu.my/")).Count);
            Equal(0, jar.GetCookies(new Uri("http://l.xmu.edu.my/")).Count);

            if (++requests == 1)
            {
                Equal(HttpMethod.Get, request.Method);
                Equal("/my/courses.php", uri.AbsolutePath);
                return Html(CoursesPage);
            }

            Equal(HttpMethod.Post, request.Method);
            Equal("/lib/ajax/service.php", uri.AbsolutePath);
            Expect(uri.Query.Contains($"sesskey={FakeSesskey}", StringComparison.Ordinal), "Expected the page sesskey.");
            Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
            using var json = JsonDocument.Parse(await request.Content.ReadAsStringAsync(token));
            var call = json.RootElement[0];
            Equal(0, call.GetProperty("index").GetInt32());
            Equal(Method, call.GetProperty("methodname").GetString());
            var args = call.GetProperty("args");
            Equal("all", args.GetProperty("classification").GetString());
            Equal(1, args.GetProperty("limit").GetInt32());
            Equal(0, args.GetProperty("offset").GetInt32());
            Equal("fullname ASC", args.GetProperty("sort").GetString());
            if (args.TryGetProperty("requiredfields", out _))
                return Json("""[{"error":true,"exception":{"errorcode":"invalidparameter","message":"Invalid parameter"}}]""");
            return Json("""[{"error":false,"data":{"courses":[{"id":426,"fullname":"Moodle 测试课程","shortname":"Moodle 测试课程","visible":1,"enddate":0,"summary":"Extra course fields are accepted."}],"nextoffset":1}}]""");
        });

        var result = await client.ProbeAsync(cookies);
        Equal(2, requests);
        Equal(ProbeStatus.Success, result.Status);
        Equal(new CourseSample(426, "Moodle 测试课程"), result.Course);
    }
}

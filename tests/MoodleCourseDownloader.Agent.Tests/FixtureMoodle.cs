using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MoodleCourseDownloader.Core;
using MoodleCourseDownloader.Agent;

namespace MoodleCourseDownloader.Agent.Tests;

internal sealed class FixtureMoodle(string root, string scenario = "standard")
{
    internal const string DefaultScenario = "standard";
    internal const string ScenarioEnvironment = "MOODLE_COURSE_DOWNLOADER_AGENT_TEST_SCENARIO";
    internal const long CourseId = 101;
    internal const long MissingMaterialId = 11;
    internal const long ExistingMaterialId = 12;
    internal const string CourseName = "2026/09 算法与数据结构";
    internal const string MissingFileName = "Lecture 1.pdf";
    internal const string ExistingFileName = "Lecture 2.pdf";
    internal static readonly byte[] MissingBody = Encoding.UTF8.GetBytes("fixture missing material bytes");
    internal static readonly byte[] UpdatedBody = Encoding.UTF8.GetBytes("fixture Moodle newer material bytes");
    internal static readonly byte[] OriginalBody = Encoding.UTF8.GetBytes("fixture baseline original bytes; keep untouched");

    private readonly object _logGate = new();
    private readonly string _requestsPath = Path.Combine(root, "fixture-requests.log");
    private readonly string _downloadsRoot = Path.Combine(root, "课件 下载目录");

    internal string DownloadsRoot => _downloadsRoot;
    internal string ExistingOriginalPath => Path.Combine(_downloadsRoot, "Lecture", ExistingFileName);
    internal string RequestsPath => _requestsPath;

    internal CourseLibraryState OpenDesktopLibrary()
    {
        var accounts = new AccountStore(Path.Combine(root, "accounts", "accounts.dpapi"));
        var library = new CourseLibraryStore(Path.Combine(root, "library"));
        var account = accounts.Load().DefaultAccount ?? throw new InvalidOperationException("Fixture account was not seeded.");
        return library.OpenShared(account, library.Load(account), accounts);
    }

    internal AgentService CreateService(string? sharedClient = null, Func<CancellationToken, Task>? beforeRequest = null)
    {
        Directory.CreateDirectory(root);
        var accounts = new AccountStore(Path.Combine(root, "accounts", "accounts.dpapi"));
        var catalog = new CourseCatalogStore(Path.Combine(root, "catalog"));
        var library = new CourseLibraryStore(Path.Combine(root, "library"));
        if (scenario != "no-default-account" && sharedClient is null)
        {
            SavedMoodleAccount account = accounts.Add("fixture-agent-user", "fixture-only-password");
            bool sessionSaved = accounts.SaveDefaultSession(account,
            [
                new MoodleCookie("MoodleSession", "isolated-fixture-session", "/", null, HttpOnly: true)
            ]);
            if (!sessionSaved)
                throw new InvalidOperationException("Could not seed the fixture-only Moodle session.");

            CourseCatalogSnapshot catalogSnapshot = CreateCatalogSnapshot();
            if (!catalog.Save(account, catalogSnapshot, checkedAt: scenario == "offline" ? null : DateTimeOffset.UtcNow))
                throw new InvalidOperationException("Could not seed the fixture-only catalog cache.");

            var libraryState = new CourseLibraryState();
            if (scenario != "no-destination")
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ExistingOriginalPath)!);
                File.WriteAllBytes(ExistingOriginalPath, OriginalBody);
                if (!libraryState.SetRoot(CourseId, _downloadsRoot))
                    throw new InvalidOperationException("Could not configure the fixture-only download root.");
                string existingDirectory = Path.GetDirectoryName(ExistingOriginalPath)!;
                string originalSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(OriginalBody));
                if (!libraryState.RecordFile(new CourseLibraryFileRecord(
                        $"{CourseId}:{ExistingMaterialId}",
                        existingDirectory,
                        ExistingOriginalPath,
                        new MoodleFileVersion(StrongETag: "\"fixture-v1\"", ContentLength: OriginalBody.Length,
                            LastModified: scenario == "weak-version" ? DateTimeOffset.UnixEpoch : null),
                        originalSha256)))
                    throw new InvalidOperationException("Could not seed the fixture-only original file record.");
            }
            if (!library.Save(account, libraryState.Capture()))
                throw new InvalidOperationException("Could not persist the fixture-only library.");
        }

        var remote = new FixtureMoodleState(_logGate,
            sharedClient is null ? _requestsPath : Path.Combine(root, $"fixture-requests-{sharedClient}.log"),
            scenario, sharedClient is null ? null : Path.Combine(root, "transfer-gate"), sharedClient) { BeforeRequest = beforeRequest };
        var client = new MoodleClient(_ => remote.OpenHandler());
        return new AgentService(client, accounts, catalog, library);
    }

    internal static IReadOnlyList<string> ReadRequests(string path)
    {
        if (!File.Exists(path))
            return [];
        return File.ReadAllLines(path, Encoding.UTF8);
    }

    private static CourseCatalogSnapshot CreateCatalogSnapshot()
    {
        var first = new MoodleCourseItem(MissingMaterialId, "Lecture 1", "resource",
            new Uri(MoodleClient.Origin, "/mod/resource/view.php?id=11"));
        var second = new MoodleCourseItem(ExistingMaterialId, "Lecture 2", "resource",
            new Uri(MoodleClient.Origin, "/mod/resource/view.php?id=12"));
        MoodleCourseSection[] sections = [new("Lecture", [first, second])];
        CachedActivityDetails[] details =
        [
            new(MissingMaterialId, MissingFileName, null),
            new(ExistingMaterialId, ExistingFileName, null)
        ];
        CachedMaterialAssessment[] assessments =
        [
            new(MissingMaterialId, CourseName, "Lecture", first.Name, "resource", MissingFileName, "",
                new(new(CourseMaterialCategory.Lecture), CourseMaterialEvidence.ActivityTitle | CourseMaterialEvidence.FileName)),
            new(ExistingMaterialId, CourseName, "Lecture", second.Name, "resource", ExistingFileName, "",
                new(new(CourseMaterialCategory.Lecture), CourseMaterialEvidence.ActivityTitle | CourseMaterialEvidence.FileName))
        ];
        return new(
            [new CourseSample(CourseId, CourseName)],
            [new CachedCourseCatalog(CourseId, sections, details, assessments)],
            new Dictionary<string, CourseMaterialCategory>(StringComparer.Ordinal));
    }
}

internal sealed class FixtureMoodleState(object logGate, string requestsPath, string scenario,
    string? transferGate, string? sharedClient)
{
    private const string Origin = "https://l.xmu.edu.my";
    private readonly string _scenario = scenario;
    private readonly string? _transferGate = transferGate, _sharedClient = sharedClient;
    private int _existingBodyRequests;
    internal string Scenario => _scenario;
    internal Func<CancellationToken, Task>? BeforeRequest { get; init; }

    internal HttpMessageHandler OpenHandler() => new Handler(this);

    private void Log(HttpRequestMessage request)
    {
        string line = $"{request.Method.Method} {request.RequestUri!.AbsolutePath}";
        lock (logGate)
            File.AppendAllText(requestsPath, line + "\n", new UTF8Encoding(false));
    }

    private sealed class Handler(FixtureMoodleState fixture) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Uri uri = request.RequestUri ?? throw new InvalidOperationException("Fixture request has no URI.");
            if (!string.Equals(uri.GetLeftPart(UriPartial.Authority), Origin, StringComparison.Ordinal))
                throw new InvalidOperationException("Fixture rejected a non-Moodle origin request.");

            fixture.Log(request);
            if (fixture.BeforeRequest is { } gateRead) await gateRead(token).ConfigureAwait(false);
            if (fixture.Scenario == "offline")
                throw new HttpRequestException("Simulated Moodle connection failure.");
            if (fixture.Scenario == "third-party-auth" && uri.AbsolutePath == "/my/courses.php")
                return Redirect("/login/index.php");
            if (fixture.Scenario == "third-party-auth" && uri.AbsolutePath == "/login/index.php")
                return Text("<!doctype html><html><body><main id=\"sso\"><a href=\"https://identity.example.invalid/sso\">Continue with campus account</a></main></body></html>", "text/html");
            if (uri.AbsolutePath == "/my/courses.php")
                return Text("<script>M.cfg = {\"sesskey\":\"fixture-sesskey\"};</script>", "text/html");

            if (uri.AbsolutePath == "/lib/ajax/service.php" && request.Method == HttpMethod.Post)
            {
                string body = await request.Content!.ReadAsStringAsync(token).ConfigureAwait(false);
                using JsonDocument document = JsonDocument.Parse(body);
                JsonElement args = document.RootElement[0].GetProperty("args");
                return args.TryGetProperty("courseid", out JsonElement course)
                    ? Directory(course.GetInt64())
                    : Courses(args.GetProperty("offset").GetInt32());
            }

            if (uri.AbsolutePath == "/mod/resource/view.php")
            {
                long id = ReadQueryId(uri.Query);
                string fileName = id switch
                {
                    FixtureMoodle.MissingMaterialId => FixtureMoodle.MissingFileName,
                    FixtureMoodle.ExistingMaterialId => FixtureMoodle.ExistingFileName,
                    _ => throw new InvalidOperationException($"Unexpected material ID {id}.")
                };
                return Redirect($"/pluginfile.php/101/mod_resource/content/0/{Uri.EscapeDataString(fileName)}");
            }

            if (uri.AbsolutePath.StartsWith("/pluginfile.php/101/mod_resource/content/0/", StringComparison.Ordinal))
            {
                string fileName = Uri.UnescapeDataString(Path.GetFileName(uri.AbsolutePath));
                if (request.Method == HttpMethod.Get && fixture._transferGate is { } gate)
                {
                    File.WriteAllText(Path.Combine(gate, fixture._sharedClient + ".ready"), fileName);
                    while (!File.Exists(Path.Combine(gate, "release")))
                        await Task.Delay(20, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                }
                byte[] bytes = fileName switch
                {
                    FixtureMoodle.MissingFileName => FixtureMoodle.MissingBody,
                    FixtureMoodle.ExistingFileName => FixtureMoodle.UpdatedBody,
                    _ => throw new InvalidOperationException($"Unexpected fixture file {fileName}.")
                };
                if (fixture.Scenario == "remote-changed" && fileName == FixtureMoodle.ExistingFileName && request.Method == HttpMethod.Get)
                    Interlocked.Increment(ref fixture._existingBodyRequests);
                bool changedAfterDownload = fixture.Scenario == "remote-changed" && fileName == FixtureMoodle.ExistingFileName &&
                    request.Method == HttpMethod.Head && Volatile.Read(ref fixture._existingBodyRequests) > 0;
                string etag = fileName == FixtureMoodle.ExistingFileName
                    ? changedAfterDownload ? "\"fixture-v3\"" : "\"fixture-v2\""
                    : "\"fixture-missing-v1\"";
                if (fixture.Scenario == "weak-version" && fileName == FixtureMoodle.ExistingFileName)
                {
                    var weak = FileResponse(request.Method, fileName,
                        Enumerable.Repeat((byte)'W', FixtureMoodle.OriginalBody.Length).ToArray(), "W/\"fixture-weak\"");
                    weak.Content.Headers.LastModified = DateTimeOffset.UnixEpoch.AddDays(1);
                    return weak;
                }
                return FileResponse(request.Method, fileName, bytes, etag);
            }

            throw new InvalidOperationException($"Unexpected fixture Moodle path {uri.AbsolutePath}.");
        }

        private static HttpResponseMessage Courses(int offset)
        {
            object[] courses = offset == 0
                ? [new { id = FixtureMoodle.CourseId, fullname = FixtureMoodle.CourseName }]
                : [];
            return Json(new[]
            {
                new { error = false, data = new { nextoffset = 1, courses } }
            });
        }

        private static HttpResponseMessage Directory(long courseId)
        {
            if (courseId != FixtureMoodle.CourseId)
                throw new InvalidOperationException($"Unexpected fixture course ID {courseId}.");
            var state = new
            {
                course = new { id = courseId, sectionlist = new[] { 1 } },
                section = new[] { new { id = 1, title = "Lecture", cmlist = new[] { FixtureMoodle.MissingMaterialId, FixtureMoodle.ExistingMaterialId }, visible = true } },
                cm = new[]
                {
                    new { id = FixtureMoodle.MissingMaterialId, name = "Lecture 1", module = "resource", uservisible = true, timemodified = 0, url = "/mod/resource/view.php?id=11" },
                    new { id = FixtureMoodle.ExistingMaterialId, name = "Lecture 2", module = "resource", uservisible = true, timemodified = 0, url = "/mod/resource/view.php?id=12" }
                }
            };
            return Json(new[] { new { error = false, data = state } });
        }

        private static long ReadQueryId(string query)
        {
            foreach (string part in query.TrimStart('?').Split('&'))
            {
                string[] pair = part.Split('=', 2);
                if (pair.Length == 2 && pair[0] == "id" && long.TryParse(pair[1], out long id))
                    return id;
            }
            throw new InvalidOperationException("Fixture Moodle resource query has no ID.");
        }

        private static HttpResponseMessage FileResponse(HttpMethod method, string fileName, byte[] bytes, string etag)
        {
            var content = method == HttpMethod.Head ? new ByteArrayContent([]) : new ByteArrayContent(bytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            content.Headers.ContentLength = bytes.Length;
            content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
            {
                FileNameStar = fileName
            };
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            response.Headers.ETag = EntityTagHeaderValue.Parse(etag);
            return response;
        }

        private static HttpResponseMessage Redirect(string path) => new(HttpStatusCode.SeeOther)
        {
            Headers = { Location = new Uri(path, UriKind.Relative) }
        };

        private static HttpResponseMessage Json<T>(T value) => Text(JsonSerializer.Serialize(value), "application/json");

        private static HttpResponseMessage Text(string body, string contentType) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, contentType)
        };
    }
}

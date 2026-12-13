using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace MoodleCourseDownloader.WorkspaceTests;

internal sealed class MoodleFixture
{
    internal const string PrimaryCourse = "2026/09 算法与数据结构";
    internal const string SecondaryCourse = "2026/09 系统编程";
    internal const string OtherAccountCourse = "2026/09 第二账户课程";
    internal static readonly string LongFileName = "课程资料_" + new string('A', 108) + ".pdf";
    internal static readonly string LongCourseName = "2025/09 " + new string('长', 49) + "课程";
    internal static readonly int[] MatchingFileIds = [751067, 753346, 753345, 752435];
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIHWP4z8DwHwAFgAI/ScLttAAAAABJRU5ErkJggg==");
    internal static readonly byte[] Archive = MakeZip();

    internal ConcurrentQueue<string> Logins { get; } = new();
    internal ConcurrentQueue<int> Transfers { get; } = new();
    internal ConcurrentQueue<int> Directories { get; } = new();
    internal ConcurrentQueue<int> Metadata { get; } = new();
    internal ConcurrentQueue<string> ActivityPageReads { get; } = new();
    internal ConcurrentQueue<(int Course, long At)> FailedCatalogChecks { get; } = new();
    internal ConcurrentDictionary<int, string> RemoteEtags { get; } = new();
    internal ConcurrentDictionary<int, byte[]> RemoteBodies { get; } = new();
    internal ConcurrentDictionary<int, string> RemoteNames { get; } = new();
    internal volatile bool Offline;
    internal volatile bool AddPrimaryFile;
    internal volatile bool RemovePrimaryFile;
    internal volatile bool ShowForum;
    internal volatile bool RenameAssignment;
    internal volatile int AdditionalPrimaryFiles;
    internal volatile int FolderRevision;
    internal volatile int FailDirectoryFor;
    internal volatile bool FailFolder;
    internal volatile bool ExpireOnFile;
    internal volatile bool SlowFile;
    internal volatile int FailBodyFor;
    internal volatile int FailBodyStatus = 503;
    internal volatile bool ReversePrimaryDirectory;
    internal volatile int HoldDirectory;
    internal volatile int HoldMetadata;
    internal bool MatchingCourse;
    internal bool EmptyCourses;
    internal string PrimarySection = "Week 1";
    internal TaskCompletionSource DirectoryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource ReleaseDirectory { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource MetadataStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource ReleaseMetadata { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource MetadataCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource SlowStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource SlowCancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _firstLoginGeneration;
    private DirectoryGate? _gate;
    private BodyGate? _bodyGate;

    internal BodyGate HoldNextBody(int id)
    {
        var gate = new BodyGate(id);
        Volatile.Write(ref _bodyGate, gate);
        return gate;
    }

    internal sealed class BodyGate(int id)
    {
        internal int Id { get; } = id;
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal DirectoryGate HoldNextDirectory(int course)
    {
        var gate = new DirectoryGate(course);
        Volatile.Write(ref _gate, gate);
        return gate;
    }

    internal sealed class DirectoryGate(int course)
    {
        internal int Course { get; } = course;
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal HttpMessageHandler Open(CookieContainer cookies) => new Handler(this, cookies);

    internal static string Name(int file) => file switch
    {
        11 => LongFileName, 12 => "Lecture 2.pdf", 15 => "Tutorial 5.pdf", 21 => "Lab 2.png", 31 => "Handout 31.pdf",
        131 => "Lab 7.pdf", 132 => "Week 8.zip", >= 41 and <= 340 => $"Supplement {file}.pdf",
        751067 => "Lecture 4  5 - Divide and Conquer Part 1.pdf",
        753346 => "Lecture 4  5 - Divide and Conquer Part 2.pdf",
        753345 => "Lecture 4  5 - Divide and Conquer Part 3.pdf",
        752435 => "CST207 Tutorial 4 202609.pdf",
        _ => throw new ArgumentOutOfRangeException(nameof(file))
    };

    internal static byte[] Bytes(int file) => file switch
    {
        21 => Png, 132 => Archive, _ => Encoding.UTF8.GetBytes($"original-{file}")
    };

    internal void SetRemoteVersion(int file, string strongETag, byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        RemoteEtags[file] = strongETag;
        RemoteBodies[file] = bytes.ToArray();
    }

    private sealed class Handler(MoodleFixture fixture, CookieContainer cookies) : HttpMessageHandler
    {
        private const string Origin = "https://l.xmu.edu.my";
        private const string Login = "/login/index.php";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Uri uri = request.RequestUri!;
            if (uri.GetLeftPart(UriPartial.Authority) != Origin)
                throw new InvalidOperationException("Fixture expected the configured Moodle origin.");
            if (fixture.Offline)
                return new(HttpStatusCode.ServiceUnavailable);

            string? session = cookies.GetCookies(uri)["MoodleSession"]?.Value;
            if (uri.AbsolutePath == Login)
            {
                if (request.Method == HttpMethod.Get)
                {
                    SetSession(uri, "fixture-fresh");
                    return Text("""
                        <html><body><form id="login" method="post" action="/login/index.php">
                        <input type="hidden" name="logintoken" value="fixture-token">
                        <input name="username"><input type="password" name="password">
                        <button type="submit">Log in</button></form></body></html>
                        """, "text/html");
                }
                string body = await request.Content!.ReadAsStringAsync(token);
                if (session != "fixture-fresh")
                    throw new InvalidOperationException("Fixture expected a fresh login cookie.");
                const string prefix = "logintoken=fixture-token&username=";
                switch (body)
                {
                    case prefix + "fixture-first&password=fixture-first-pass":
                        fixture.Logins.Enqueue("fixture-first");
                        SetSession(uri, "fixture-first-" + Interlocked.Increment(ref fixture._firstLoginGeneration));
                        break;
                    case prefix + "fixture-second&password=fixture-second-pass":
                    case prefix + "fixture-second&password=fixture-updated-pass":
                        fixture.Logins.Enqueue(body.EndsWith("updated-pass", StringComparison.Ordinal) ? "fixture-edited" : "fixture-second");
                        SetSession(uri, "fixture-second-session");
                        break;
                    default:
                        return Redirect(Login + "?loginredirect=1");
                }
                return Redirect("/my/");
            }

            bool first = session == "fixture-first-" + Volatile.Read(ref fixture._firstLoginGeneration);
            bool second = session == "fixture-second-session";
            if (!first && !second)
                return Redirect(Login);
            if (uri.AbsolutePath == "/my/courses.php")
                return Text("""<script>M.cfg = {"sesskey":"AbCdEf1234"};</script>""", "text/html");
            if (uri.AbsolutePath == "/lib/ajax/service.php")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
                var args = body.RootElement[0].GetProperty("args");
                if (!args.TryGetProperty("courseid", out var course))
                    return Courses(args.GetProperty("offset").GetInt32(), second, fixture.EmptyCourses);
                int id = course.GetInt32();
                fixture.Directories.Enqueue(id);
                if (fixture.HoldDirectory == id)
                {
                    fixture.DirectoryStarted.TrySetResult();
                    await fixture.ReleaseDirectory.Task.WaitAsync(token);
                }
                var gate = Volatile.Read(ref fixture._gate);
                if (gate?.Course == id && ReferenceEquals(Interlocked.CompareExchange(ref fixture._gate, null, gate), gate))
                {
                    gate.Started.TrySetResult();
                    await gate.Release.Task.WaitAsync(token);
                }
                if (fixture.FailDirectoryFor == id)
                {
                    fixture.FailedCatalogChecks.Enqueue((id, Stopwatch.GetTimestamp()));
                    return new(HttpStatusCode.ServiceUnavailable);
                }
                return DirectoryPage(id, fixture.ReversePrimaryDirectory, fixture.AddPrimaryFile && !second,
                    fixture.RemovePrimaryFile && !second, fixture.FolderRevision, second ? 0 : fixture.AdditionalPrimaryFiles,
                    fixture.MatchingCourse && !second, fixture.ShowForum, fixture.RenameAssignment, fixture.PrimarySection);
            }

            if (uri.AbsolutePath is "/mod/forum/view.php" or "/mod/assign/view.php")
            {
                fixture.ActivityPageReads.Enqueue(uri.PathAndQuery);
                return new(HttpStatusCode.NotFound);
            }

            if (uri.AbsolutePath == "/mod/folder/view.php" && uri.Query == "?id=13")
            {
                fixture.Metadata.Enqueue(13);
                return fixture.FailFolder ? new(HttpStatusCode.ServiceUnavailable) : Text("""
                    <div class="foldertree"><div id="folder_tree0">
                      <a href="/pluginfile.php/80/mod_folder/content/0/Lab%207.pdf">Experiment</a>
                      <a href="/pluginfile.php/80/mod_folder/content/0/Week%208.zip">Archive</a>
                    </div></div>
                    """, "text/html");
            }

            int file = uri.AbsolutePath switch
            {
                "/mod/resource/view.php" => int.Parse(uri.Query[4..].Split('&')[0], System.Globalization.CultureInfo.InvariantCulture),
                "/pluginfile.php/80/mod_folder/content/0/Lab%207.pdf" => 131,
                "/pluginfile.php/80/mod_folder/content/0/Week%208.zip" => 132,
                _ => 0
            };
            if (file == 0) return new(HttpStatusCode.NotFound);
            if (request.Method == HttpMethod.Head)
            {
                fixture.Metadata.Enqueue(file);
                if (fixture.HoldMetadata == file)
                {
                    fixture.MetadataStarted.TrySetResult();
                    try { await fixture.ReleaseMetadata.Task.WaitAsync(token); }
                    finally { if (token.IsCancellationRequested) fixture.MetadataCancelled.TrySetResult(); }
                }
            }
            if (request.Method == HttpMethod.Get)
            {
                fixture.Transfers.Enqueue(file);
                var gate = Volatile.Read(ref fixture._bodyGate);
                if (gate?.Id == file && ReferenceEquals(Interlocked.CompareExchange(ref fixture._bodyGate, null, gate), gate))
                {
                    gate.Started.TrySetResult();
                    try { await gate.Release.Task.WaitAsync(token); }
                    finally { if (token.IsCancellationRequested) gate.Cancelled.TrySetResult(); }
                }
                if (fixture.FailBodyFor == file)
                    return new((HttpStatusCode)fixture.FailBodyStatus);
                if (file == 12 && fixture.ExpireOnFile)
                {
                    fixture.ExpireOnFile = false;
                    Interlocked.Increment(ref fixture._firstLoginGeneration);
                    return Redirect(Login);
                }
                if (file == 12 && fixture.SlowFile)
                {
                    fixture.SlowStarted.TrySetResult();
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                    finally { if (token.IsCancellationRequested) fixture.SlowCancelled.TrySetResult(); }
                }
            }
            byte[] bytes = fixture.RemoteBodies.TryGetValue(file, out var remoteBytes) ? remoteBytes : Bytes(file);
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new MediaTypeHeaderValue(file == 21 ? "image/png" : "application/octet-stream");
            content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
                { FileNameStar = fixture.RemoteNames.GetValueOrDefault(file) ?? Name(file) };
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            if (fixture.RemoteEtags.TryGetValue(file, out var etag))
                response.Headers.ETag = EntityTagHeaderValue.Parse(etag);
            return response;
        }

        private void SetSession(Uri address, string value) =>
            cookies.Add(address, new Cookie("MoodleSession", value, "/") { Secure = true, HttpOnly = true });

        private static HttpResponseMessage Courses(int offset, bool second, bool empty)
        {
            var courses = empty ? [] : second ? new[] { new { id = 101, fullname = OtherAccountCourse } } :
                [new { id = 101, fullname = PrimaryCourse }, new { id = 102, fullname = SecondaryCourse },
                 new { id = 103, fullname = LongCourseName }, new { id = 104, fullname = "非学期活动" }];
            var page = new { error = false, data = new { nextoffset = courses.Length, courses = offset == 0 ? courses : [] } };
            return Text(JsonSerializer.Serialize(new[] { page }), "application/json");
        }

        private static HttpResponseMessage DirectoryPage(int course, bool reversePrimary, bool added, bool removed,
            int folderRevision, int additionalPrimaryFiles, bool matching, bool showForum, bool renameAssignment, string primarySection)
        {
            int[] files = course switch { 101 => [11, 12, 13, 14], 102 => [21], 103 => [31], _ => [] };
            if (course == 101 && matching) files = [.. files, .. MatchingFileIds];
            if (course == 101 && additionalPrimaryFiles > 0)
                files = [.. files, .. Enumerable.Range(41, Math.Min(additionalPrimaryFiles, 300)).Where(id => id is not (131 or 132))];
            if (course == 101 && added) files = [..files, 15];
            if (course == 101 && showForum) files = [..files, 16];
            if (course == 101 && removed) files = files.Where(file => file != 12).ToArray();
            if (course == 101 && reversePrimary) Array.Reverse(files);
            var state = new
            {
                course = new { id = course, sectionlist = new[] { 1 } },
                section = new[] { new { id = 1, title = course == 101 ? primarySection : "Week 1", cmlist = files, visible = true } },
                cm = files.Select(file =>
                {
                    string module = file switch { 13 => "folder", 14 => "assign", 16 => "forum", _ => "resource" };
                    string name = file switch { 13 => "实践资料", 14 when renameAssignment => "Updated assignment title", 16 => "Announcements", 15 => "Tutorial 5 worksheet", 752435 => "CST207 Tutorial 4",
                        751067 or 753346 or 753345 => Path.GetFileNameWithoutExtension(Name(file)), _ => $"课件 {file}" };
                    return new { id = file, name, module, uservisible = true, timemodified = file == 13 ? folderRevision : 0,
                        url = $"/mod/{module}/view.php?id={file}" };
                })
            };
            return Text(JsonSerializer.Serialize(new[] { new { error = false, data = state } }), "application/json");
        }

        private static HttpResponseMessage Redirect(string path) => new(HttpStatusCode.SeeOther)
        {
            Headers = { Location = new Uri(path, UriKind.Relative) }
        };

        private static HttpResponseMessage Text(string body, string mime) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, mime)
        };
    }

    private static byte[] MakeZip()
    {
        using var output = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(output, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        using (var contents = archive.CreateEntry("fixture.txt").Open())
            contents.Write("keep original ZIP bytes"u8);
        return output.ToArray();
    }
}

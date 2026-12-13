using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MoodleCourseDownloader.Agent;

namespace MoodleCourseDownloader.Agent.Tests;

internal static partial class Program
{
    private const string ProtocolVersion = "2025-11-25";
    private static int _checks;

    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args is ["--packaged-verification", var executable])
            {
                await VerifyPackagedSetupAsync(executable).ConfigureAwait(false);
                return 0;
            }

            if (args is ["--fixture-stdio-shared", var sharedRoot, var client])
            {
                if (client is not ("first" or "second") || !Path.IsPathFullyQualified(sharedRoot) ||
                    !IsWithin(sharedRoot, Path.Combine(AppContext.BaseDirectory, ".fixture-data")) ||
                    !Directory.Exists(Path.Combine(sharedRoot, "transfer-gate")))
                    throw new ArgumentException("Shared fixture must point at a seeded test directory and use a known client ID.");
                await AgentHost.RunAsync(new FixtureMoodle(sharedRoot).CreateService(client)).ConfigureAwait(false);
                return 0;
            }

            if (args is ["--fixture-stdio-restartable", var fixtureBase])
            {
                string fullBase = Path.GetFullPath(fixtureBase);
                if (!Path.IsPathFullyQualified(fixtureBase))
                    throw new ArgumentException("--fixture-stdio-restartable requires an absolute base directory path.");
                Directory.CreateDirectory(fullBase);
                string runRoot = CreateRestartableFixtureDirectory(fullBase);
                string scenario = Environment.GetEnvironmentVariable(FixtureMoodle.ScenarioEnvironment) ?? FixtureMoodle.DefaultScenario;
                var fixture = new FixtureMoodle(runRoot, scenario);
                AgentService service = fixture.CreateService();
                await AgentHost.RunAsync(service).ConfigureAwait(false);
                return 0;
            }

            if (args is ["--fixture-stdio", var fixtureRoot])
            {
                string fullRoot = Path.GetFullPath(fixtureRoot);
                if (!Path.IsPathFullyQualified(fixtureRoot))
                    throw new ArgumentException("--fixture-stdio requires an absolute directory path.");
                if (Directory.Exists(fullRoot) && Directory.EnumerateFileSystemEntries(fullRoot).Any())
                    throw new ArgumentException("--fixture-stdio requires a fresh, empty fixture directory.");
                string scenario = Environment.GetEnvironmentVariable(FixtureMoodle.ScenarioEnvironment) ?? FixtureMoodle.DefaultScenario;
                var fixture = new FixtureMoodle(fullRoot, scenario);
                AgentService service = fixture.CreateService();
                await AgentHost.RunAsync(service).ConfigureAwait(false);
                return 0;
            }

            if (args.Length != 0)
                throw new ArgumentException("Usage: MoodleCourseDownloader.Agent.Tests [--packaged-verification <absolute-exe> | --fixture-stdio <absolute-directory> | --fixture-stdio-restartable <absolute-base-directory>]");

            await RunConcurrentReadsAsync().ConfigureAwait(false);
            await RunProtocolScenariosAsync().ConfigureAwait(false);
            await RunRestartableFixtureScenariosAsync().ConfigureAwait(false);
            await RunBoundaryScenariosAsync().ConfigureAwait(false);
            await RunLibrarySafetyScenariosAsync().ConfigureAwait(false);
            Console.WriteLine($"PASS: {_checks} MCP fixture assertions");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static async Task RunConcurrentReadsAsync()
    {
        string root = CreateFixtureRoot();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var fixture = new FixtureMoodle(root);
            var service = fixture.CreateService(beforeRequest: ct => { started.TrySetResult(); return gate.Task.WaitAsync(ct); });
            int Requests() => FixtureMoodle.ReadRequests(fixture.RequestsPath).Count;
            using var one = CancellationTokenSource.CreateLinkedTokenSource(token);
            var first = service.ListMaterialsAsync(101, null, true, 1, one.Token);
            await started.Task.WaitAsync(token);
            var other = service.ListMaterialsAsync(101, "Lecture 2", true, 1, token);
            var cached = await service.ListMaterialsAsync(101, null, false, 1, token);
            Equal("cache", JsonSerializer.SerializeToElement(cached).GetProperty("source").GetString(), "cache does not join refresh");
            one.Cancel();
            try { await first; throw new Exception("waiter ignored cancellation"); } catch (OperationCanceledException) { }
            gate.SetResult();
            Equal(1, JsonSerializer.SerializeToElement(await other).GetProperty("total").GetInt32(), "each query filters independently");
            int once = Requests();
            await service.ListMaterialsAsync(101, null, true, 1, token);
            True(once > 0 && Requests() == 2 * once, "two concurrent callers use one listing; next refresh reads again");
            started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int before = Requests();
            var a = service.CheckUpdatesAsync(101, ["101:11", "101:12"], token);
            await started.Task.WaitAsync(token);
            var b = service.CheckUpdatesAsync(101, ["101:12", "101:11"], token);
            gate.SetResult();
            await a;
            Equal("101:12", JsonSerializer.SerializeToElement(await b).GetProperty("items")[0].GetProperty("material_id").GetString(), "caller order preserved");
            int inspection = Requests() - before;
            await service.CheckUpdatesAsync(101, ["101:11", "101:12"], token);
            Equal(2 * inspection, Requests() - before, "one concurrent inspection; fresh recheck after completion");
            var reads = new InFlightReads<int, int>();
            try { await reads.ReadAsync(1, _ => Task.FromException<int>(new IOException()), token); throw new Exception("failure swallowed"); }
            catch (IOException) { }
            Equal(2, await reads.ReadAsync(1, _ => Task.FromResult(2), token), "failed flight not cached");
            using var last = CancellationTokenSource.CreateLinkedTokenSource(token);
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = reads.ReadAsync(1, async ct =>
            {
                using var registration = ct.Register(() => stopped.TrySetResult());
                await Task.Delay(Timeout.Infinite, ct);
                return 0;
            }, last.Token);
            last.Cancel();
            try { await pending; throw new Exception("last waiter ignored cancellation"); } catch (OperationCanceledException) { }
            await stopped.Task.WaitAsync(token);
            Console.WriteLine($"PASS overlapping read pairs: list={once}, inspection={inspection} fixture HTTP requests (same as single); cancel, retry, order");
        }
        finally { gate.TrySetResult(); DeleteFixtureRoot(root); }
    }

    private static async Task RunProtocolScenariosAsync()
    {
        string fixtureRoot = CreateFixtureRoot();
        Process? child = null;
        try
        {
            var fixture = new FixtureMoodle(fixtureRoot, FixtureMoodle.DefaultScenario);
            Process process = child = StartFixtureProcess(fixtureRoot, FixtureMoodle.DefaultScenario);
            var protocol = new McpProcess(process);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));

            JsonDocument initialized = await protocol.RequestAsync("initialize", new
            {
                protocolVersion = ProtocolVersion,
                capabilities = new { },
                clientInfo = new { name = "MoodleCourseDownloader.Agent.Tests", version = "1.0" }
            }, deadline.Token).ConfigureAwait(false);
            JsonElement initializeResult = initialized.RootElement.GetProperty("result");
            Equal(ProtocolVersion, initializeResult.GetProperty("protocolVersion").GetString(),
                "server must negotiate the requested MCP protocol version");
            Pass("initialize negotiates protocol 2025-11-25");

            await protocol.NotifyAsync("notifications/initialized", new { }, deadline.Token).ConfigureAwait(false);
            using JsonDocument toolsResponse = await protocol.RequestAsync("tools/list", new { }, deadline.Token).ConfigureAwait(false);
            JsonElement toolsResult = toolsResponse.RootElement.GetProperty("result");
            string[] tools = toolsResult.GetProperty("tools").EnumerateArray()
                .Select(tool => tool.GetProperty("name").GetString() ?? "")
                .ToArray();
            string[] required = ["list_courses", "list_materials", "check_updates", "download_materials", "job_status", "cancel_job", "verify_setup"];
            foreach (string name in required)
                True(tools.Contains(name, StringComparer.Ordinal), $"tools/list must expose {name}");
            Equal(required.Length, tools.Length, "tools/list exposes exactly six existing tools and setup verification");
            Pass("tools/list keeps the six existing tools and adds verify_setup");

            Equal(0, FixtureMoodle.ReadRequests(fixture.RequestsPath).Count,
                "MCP initialization and tool discovery must not contact Moodle");
            Pass("MCP initialization and tool discovery make zero Moodle requests");
            await VerifySetupScenariosAsync(protocol, fixture, deadline.Token).ConfigureAwait(false);

            JsonElement cachedCourses = await CallToolAsync(protocol, "list_courses", new { }, deadline.Token).ConfigureAwait(false);
            JsonElement courses = cachedCourses.GetProperty("courses");
            JsonElement course = courses.EnumerateArray().Single(item =>
                item.GetProperty("name").GetString() == FixtureMoodle.CourseName);
            Equal("cache", ReadMetadata(cachedCourses, courses, "source"), "cached course source");
            True(!string.IsNullOrWhiteSpace(ReadMetadata(cachedCourses, courses, "checked_at")),
                "cached course results include checked_at");
            True(course.TryGetProperty("course_id", out JsonElement courseId), "course result uses course_id");
            Equal("101", Scalar(courseId), "cached course ID");
            Pass("list_courses returns the fixture course from the encrypted cache");
            Equal(0, FixtureMoodle.ReadRequests(fixture.RequestsPath).Count,
                "the default course query should use the cache");

            JsonElement cachedMaterials = await CallToolAsync(protocol, "list_materials",
                new { course_id = courseId.Clone() }, deadline.Token).ConfigureAwait(false);
            JsonElement materialArray = cachedMaterials.GetProperty("materials");
            Equal("cache", ReadMetadata(cachedMaterials, materialArray, "source"), "cached material source");
            True(!string.IsNullOrWhiteSpace(ReadMetadata(cachedMaterials, materialArray, "checked_at")),
                "cached material results include checked_at");
            JsonElement missing = FindMaterial(materialArray, FixtureMoodle.MissingFileName);
            JsonElement existing = FindMaterial(materialArray, FixtureMoodle.ExistingFileName);
            True(missing.TryGetProperty("material_id", out _), "material result uses material_id");
            Pass("list_materials returns cached file IDs and names");
            Equal(0, FixtureMoodle.ReadRequests(fixture.RequestsPath).Count,
                "the default material query should use the cache");

            JsonElement refreshedCourses = await CallToolAsync(protocol, "list_courses",
                new { refresh = true }, deadline.Token).ConfigureAwait(false);
            Equal("moodle", ReadMetadata(refreshedCourses, refreshedCourses.GetProperty("courses"), "source"),
                "refreshed course source");
            True(refreshedCourses.GetProperty("courses").GetArrayLength() > 0,
                "refresh=true should return simulated Moodle courses");
            True(FixtureMoodle.ReadRequests(fixture.RequestsPath).Count > 0,
                "refresh=true should reach only the simulated Moodle handler");
            Pass("explicit course refresh reads the simulated Moodle");

            JsonElement refreshedMaterials = await CallToolAsync(protocol, "list_materials",
                new { course_id = courseId.Clone(), refresh = true }, deadline.Token).ConfigureAwait(false);
            Equal("moodle", ReadMetadata(refreshedMaterials, refreshedMaterials.GetProperty("materials"), "source"),
                "refreshed material source");
            True(refreshedMaterials.GetProperty("materials").GetArrayLength() >= 2,
                "refreshed directory should return both simulated files");
            Pass("explicit material refresh returns the simulated course directory");

            JsonElement missingId = missing.GetProperty("material_id").Clone();
            JsonElement existingId = existing.GetProperty("material_id").Clone();
            JsonElement updateCheck = await CallToolAsync(protocol, "check_updates",
                new { course_id = courseId.Clone(), material_ids = new[] { existingId } }, deadline.Token).ConfigureAwait(false);
            JsonElement updateItem = FindItemByMaterialId(updateCheck, existingId);
            Equal("update_available", RequiredString(updateItem, "status"),
                "check_updates status for a changed remote version and unchanged local baseline");
            Pass("check_updates recognizes the newer remote version from metadata");

            string originalShaBefore = HashFile(fixture.ExistingOriginalPath);
            JsonElement missingDownload = await CallToolAsync(protocol, "download_materials",
                new { course_id = courseId.Clone(), material_ids = new[] { missingId }, mode = "missing" }, deadline.Token)
                .ConfigureAwait(false);
            JsonElement missingJob = await WaitForJobAsync(protocol, RequiredString(missingDownload, "job_id"), deadline.Token)
                .ConfigureAwait(false);
            JsonElement missingItem = FindJobItem(missingJob, missingId);
            Equal("saved", RequiredString(missingItem, "status"), "new missing download item status");
            string missingPath = RequiredString(missingItem, "path");
            True(Path.IsPathFullyQualified(missingPath), "missing download returns an absolute path");
            True(IsWithin(missingPath, fixture.DownloadsRoot), "missing download stays inside the configured fixture library");
            True(File.Exists(missingPath), "missing download path points to a saved file");
            True(File.ReadAllBytes(missingPath).SequenceEqual(FixtureMoodle.MissingBody),
                "missing download contains the simulated remote bytes");
            Equal(originalShaBefore, HashFile(fixture.ExistingOriginalPath),
                "downloading another material must preserve the existing original");
            Pass("download_materials saves a missing file and job_status returns its actual path");

            JsonElement repeatedMissing = await CallToolAsync(protocol, "download_materials",
                new { course_id = courseId.Clone(), material_ids = new[] { missingId }, mode = "missing" }, deadline.Token)
                .ConfigureAwait(false);
            JsonElement repeatedMissingJob = await WaitForJobAsync(protocol, RequiredString(repeatedMissing, "job_id"), deadline.Token)
                .ConfigureAwait(false);
            Equal("current", RequiredString(FindJobItem(repeatedMissingJob, missingId), "status"),
                "already-present missing-mode item status");
            int missingTransfers = CountTransfers(FixtureMoodle.ReadRequests(fixture.RequestsPath), FixtureMoodle.MissingFileName);
            Equal(1, missingTransfers, "repeating missing mode must not download the existing file again");
            Equal(FixtureMoodle.MissingBody.Length, new FileInfo(missingPath).Length,
                "repeating missing mode must preserve the saved file");
            Pass("repeated missing download is idempotent");

            JsonElement newCopyDownload = await CallToolAsync(protocol, "download_materials",
                new { course_id = courseId.Clone(), material_ids = new[] { existingId }, mode = "new_copy" }, deadline.Token)
                .ConfigureAwait(false);
            JsonElement newCopyJob = await WaitForJobAsync(protocol, RequiredString(newCopyDownload, "job_id"), deadline.Token)
                .ConfigureAwait(false);
            JsonElement newCopyItem = FindJobItem(newCopyJob, existingId);
            Equal("saved", RequiredString(newCopyItem, "status"), "newer-copy item status");
            string newCopyPath = RequiredString(newCopyItem, "path");
            True(File.Exists(newCopyPath), "new_copy job returns the saved copy path");
            True(Path.GetFullPath(newCopyPath).Contains("Moodle新版", StringComparison.Ordinal),
                "newer copy uses the documented Moodle新版 filename suffix");
            True(File.ReadAllBytes(newCopyPath).SequenceEqual(FixtureMoodle.UpdatedBody),
                "newer copy contains current simulated Moodle bytes");
            Equal(originalShaBefore, HashFile(fixture.ExistingOriginalPath),
                "new_copy must leave the preexisting original byte-for-byte unchanged");
            Pass("new_copy saves the newer version beside the untouched original");

            JsonElement duplicateCopy = await CallToolAsync(protocol, "download_materials",
                new { course_id = courseId.Clone(), material_ids = new[] { existingId }, mode = "new_copy" }, deadline.Token)
                .ConfigureAwait(false);
            _ = await WaitForJobAsync(protocol, RequiredString(duplicateCopy, "job_id"), deadline.Token)
                .ConfigureAwait(false);
            string[] newerCopies = Directory.EnumerateFiles(fixture.DownloadsRoot, "*Moodle新版*", SearchOption.AllDirectories).ToArray();
            Equal(1, newerCopies.Length, "a repeated new_copy request must not create duplicate copies");
            Equal(originalShaBefore, HashFile(fixture.ExistingOriginalPath),
                "repeated new_copy requests must continue to preserve the original");
            Pass("repeated new_copy request creates no duplicate and leaves original intact");

            await protocol.CloseInputAsync().ConfigureAwait(false);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            Equal(0, process.ExitCode, "fixture MCP server exit code after stdin closes");
            Pass("stdio server exits cleanly when the client closes stdin");

            await RunStrictModeReuseCheckAsync(fixtureRoot, deadline.Token).ConfigureAwait(false);
        }
        finally
        {
            if (child is not null)
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync().ConfigureAwait(false);
                }
                child.Dispose();
            }
            DeleteFixtureRoot(fixtureRoot);
        }
    }

    private static async Task RunRestartableFixtureScenariosAsync()
    {
        string fixtureBase = CreateFixtureRoot();
        try
        {
            string firstRun = await RunRestartableFixtureInstanceAsync(fixtureBase, refreshAfterCacheRead: true)
                .ConfigureAwait(false);
            string[] afterFirst = Directory.GetDirectories(fixtureBase, "run-*", SearchOption.TopDirectoryOnly);
            Equal(1, afterFirst.Length, "first restartable launch creates one run directory");
            Equal(firstRun, afterFirst.Single(), "first restartable run directory is discoverable under the base");
            Pass("restartable fixture creates a discoverable isolated run directory");

            string secondRun = await RunRestartableFixtureInstanceAsync(fixtureBase, refreshAfterCacheRead: false)
                .ConfigureAwait(false);
            string[] afterSecond = Directory.GetDirectories(fixtureBase, "run-*", SearchOption.TopDirectoryOnly);
            Equal(2, afterSecond.Length, "second launch against the same base creates a second run directory");
            True(!string.Equals(firstRun, secondRun, StringComparison.OrdinalIgnoreCase),
                "each restartable launch receives a distinct run directory");
            True(afterSecond.Contains(firstRun, StringComparer.OrdinalIgnoreCase) &&
                 afterSecond.Contains(secondRun, StringComparer.OrdinalIgnoreCase),
                "both run directories remain discoverable after restart");
            True(FixtureMoodle.ReadRequests(Path.Combine(firstRun, "fixture-requests.log")).Count > 0,
                "first run's simulated Moodle requests are stored in its own directory");
            Equal(0, FixtureMoodle.ReadRequests(Path.Combine(secondRun, "fixture-requests.log")).Count,
                "second run's cache query does not read or inherit the first run's request log");
            True(File.Exists(Path.Combine(firstRun, "课件 下载目录", "Lecture", FixtureMoodle.ExistingFileName)) &&
                 File.Exists(Path.Combine(secondRun, "课件 下载目录", "Lecture", FixtureMoodle.ExistingFileName)),
                "each run receives its own seeded original file");
            Pass("restarting against one base keeps fixture state and Moodle logs independent");
        }
        finally
        {
            DeleteFixtureRoot(fixtureBase);
        }
    }

    private static async Task<string> RunRestartableFixtureInstanceAsync(string fixtureBase, bool refreshAfterCacheRead)
    {
        HashSet<string> existingRunRoots = Directory.GetDirectories(fixtureBase, "run-*", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Process? child = null;
        try
        {
            Process process = child = StartFixtureProcess(fixtureBase, FixtureMoodle.DefaultScenario,
                "--fixture-stdio-restartable");
            var protocol = new McpProcess(process);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));

            using JsonDocument initialized = await protocol.RequestAsync("initialize", new
            {
                protocolVersion = ProtocolVersion,
                capabilities = new { },
                clientInfo = new { name = "MoodleCourseDownloader.Agent.Tests", version = "1.0" }
            }, deadline.Token).ConfigureAwait(false);
            Equal(ProtocolVersion, initialized.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString(),
                "restartable fixture negotiates the requested MCP protocol version");
            await protocol.NotifyAsync("notifications/initialized", new { }, deadline.Token).ConfigureAwait(false);
            using JsonDocument toolsResponse = await protocol.RequestAsync("tools/list", new { }, deadline.Token)
                .ConfigureAwait(false);
            string[] tools = toolsResponse.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray()
                .Select(tool => tool.GetProperty("name").GetString() ?? "")
                .ToArray();
            True(tools.Contains("list_courses", StringComparer.Ordinal),
                "restartable fixture exposes list_courses after initialize");

            string[] newRunRoots = Directory.GetDirectories(fixtureBase, "run-*", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFullPath).Where(path => !existingRunRoots.Contains(path)).ToArray();
            Equal(1, newRunRoots.Length, "each restartable launch adds exactly one fresh run directory");
            string runRoot = newRunRoots.Single();
            True(Path.GetFileName(runRoot).StartsWith("run-", StringComparison.Ordinal),
                "restartable fixture names each child run directory with the run- prefix");
            True(Directory.Exists(Path.Combine(runRoot, "accounts")) &&
                 Directory.Exists(Path.Combine(runRoot, "catalog")) &&
                 Directory.Exists(Path.Combine(runRoot, "library")),
                "fixture account, catalog, and library data are seeded inside the run directory");

            JsonElement coursesResult = await CallToolAsync(protocol, "list_courses", new { }, deadline.Token)
                .ConfigureAwait(false);
            JsonElement courses = coursesResult.GetProperty("courses");
            JsonElement course = courses.EnumerateArray().Single(item =>
                item.GetProperty("name").GetString() == FixtureMoodle.CourseName);
            Equal("cache", ReadMetadata(coursesResult, courses, "source"),
                "restartable fixture reads the seeded cached course");
            Equal("101", Scalar(course.GetProperty("course_id")), "restartable fixture cached course ID");
            Equal(0, FixtureMoodle.ReadRequests(Path.Combine(runRoot, "fixture-requests.log")).Count,
                "cached course query makes no simulated Moodle requests");
            Pass("restartable fixture initializes MCP and reads its isolated course cache");

            if (refreshAfterCacheRead)
            {
                JsonElement refreshed = await CallToolAsync(protocol, "list_courses",
                    new { refresh = true }, deadline.Token).ConfigureAwait(false);
                Equal("moodle", ReadMetadata(refreshed, refreshed.GetProperty("courses"), "source"),
                    "restartable fixture explicit refresh uses the simulated Moodle");
                True(FixtureMoodle.ReadRequests(Path.Combine(runRoot, "fixture-requests.log")).Count > 0,
                    "restartable fixture logs simulated requests under its own run directory");
            }

            await protocol.CloseInputAsync().ConfigureAwait(false);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            Equal(0, process.ExitCode, "restartable fixture subprocess exits cleanly");
            return Path.GetFullPath(runRoot);
        }
        finally
        {
            if (child is not null)
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync().ConfigureAwait(false);
                }
                child.Dispose();
            }
        }
    }

    private static async Task RunStrictModeReuseCheckAsync(string fixtureRoot, CancellationToken token)
    {
        var errorLines = new List<string>();
        using Process process = StartFixtureProcess(fixtureRoot, FixtureMoodle.DefaultScenario,
            onStandardError: errorLines.Add);
        await process.WaitForExitAsync(token).ConfigureAwait(false);
        process.WaitForExit();
        Equal(1, process.ExitCode, "strict fixture mode still rejects a previously used directory");
        True(errorLines.Any(line => line.Contains("fresh, empty fixture directory", StringComparison.Ordinal)),
            "strict fixture reuse rejection explains that its directory must be empty");
        Pass("strict --fixture-stdio behavior remains unchanged for a nonempty directory");
    }

    private static async Task RunBoundaryScenariosAsync()
    {
        await RunFixtureScenarioAsync("no-default-account", async (protocol, fixture, token) =>
        {
            JsonElement error = await CallToolErrorAsync(protocol, "list_courses", new { refresh = true }, token)
                .ConfigureAwait(false);
            Equal("no_default_account", RequiredString(error, "error"), "missing default account error code");
            Equal(0, FixtureMoodle.ReadRequests(fixture.RequestsPath).Count,
                "missing default account must fail before contacting Moodle");
            Pass("missing default account returns no_default_account without network access");
        }).ConfigureAwait(false);

        await RunFixtureScenarioAsync("third-party-auth", async (protocol, fixture, token) =>
        {
            JsonElement error = await CallToolErrorAsync(protocol, "list_courses", new { refresh = true }, token)
                .ConfigureAwait(false);
            Equal("login_required", RequiredString(error, "error"), "third-party authentication error code");
            string message = RequiredString(error, "message");
            True(message.Contains("额外验证", StringComparison.Ordinal), "login error explains that extra authentication is required");
            True(message.Contains("不要把密码发给 AI", StringComparison.Ordinal), "login error keeps password entry out of the AI flow");
            True(!message.Contains("fixture-only-password", StringComparison.Ordinal), "login error must not disclose the fixture password");
            True(FixtureMoodle.ReadRequests(fixture.RequestsPath).Any(line => line.EndsWith("/login/index.php", StringComparison.Ordinal)),
                "the simulated third-party login flow must be exercised");
            Pass("third-party authentication returns login_required without exposing credentials");
        }).ConfigureAwait(false);

        await RunFixtureScenarioAsync("no-destination", async (protocol, fixture, token) =>
        {
            string materialId = $"{FixtureMoodle.CourseId}:{FixtureMoodle.MissingMaterialId}";
            JsonElement started = await CallToolAsync(protocol, "download_materials",
                new { course_id = FixtureMoodle.CourseId, material_ids = new[] { materialId }, mode = "missing" }, token)
                .ConfigureAwait(false);
            JsonElement job = await WaitForTerminalJobAsync(protocol, RequiredString(started, "job_id"), token)
                .ConfigureAwait(false);
            Equal("failed", RequiredString(job, "status"), "download with no destination job status");
            Equal("no_destination", RequiredString(job, "error"), "download with no destination job error");
            Equal("no_destination", RequiredString(FindJobItem(job, materialId), "status"),
                "download with no destination item status");
            Equal(0, CountTransfers(FixtureMoodle.ReadRequests(fixture.RequestsPath), FixtureMoodle.MissingFileName),
                "download with no destination must not fetch file contents");
            Pass("configured account without a destination returns no_destination and downloads no body");
        }).ConfigureAwait(false);

        await RunFixtureScenarioAsync("remote-changed", async (protocol, fixture, token) =>
        {
            string materialId = $"{FixtureMoodle.CourseId}:{FixtureMoodle.ExistingMaterialId}";
            string originalSha = HashFile(fixture.ExistingOriginalPath);
            JsonElement started = await CallToolAsync(protocol, "download_materials",
                new { course_id = FixtureMoodle.CourseId, material_ids = new[] { materialId }, mode = "new_copy" }, token)
                .ConfigureAwait(false);
            using JsonDocument materialIdDocument = JsonDocument.Parse(JsonSerializer.Serialize(materialId));
            JsonElement job = await WaitForTerminalJobAsync(protocol, RequiredString(started, "job_id"), token)
                .ConfigureAwait(false);
            Equal("failed", RequiredString(job, "status"), "remote change download job status");
            Equal("remote_changed", RequiredString(job, "error"), "remote change download job error");
            Equal("remote_changed", RequiredString(FindJobItem(job, materialIdDocument.RootElement), "status"),
                "remote change download item status");
            Equal(1, CountTransfers(FixtureMoodle.ReadRequests(fixture.RequestsPath), FixtureMoodle.ExistingFileName),
                "remote change fixture must transfer the body once before revalidation");
            Equal(originalSha, HashFile(fixture.ExistingOriginalPath), "remote change must preserve the original bytes");
            Equal(0, Directory.EnumerateFiles(fixture.DownloadsRoot, "*Moodle新版*", SearchOption.AllDirectories).Count(),
                "remote change must not commit a newer copy");
            Equal(0, Directory.EnumerateFiles(fixture.DownloadsRoot, "*.part", SearchOption.AllDirectories).Count(),
                "remote change must remove its uncommitted partial file");
            Pass("Moodle changing during new_copy returns remote_changed and preserves the original");
        }).ConfigureAwait(false);
    }

    private static async Task RunFixtureScenarioAsync(string scenario,
        Func<McpProcess, FixtureMoodle, CancellationToken, Task> run)
    {
        string fixtureRoot = CreateFixtureRoot();
        Process? child = null;
        try
        {
            var fixture = new FixtureMoodle(fixtureRoot, scenario);
            Process process = child = StartFixtureProcess(fixtureRoot, scenario);
            var protocol = new McpProcess(process);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            using JsonDocument initialized = await protocol.RequestAsync("initialize", new
            {
                protocolVersion = ProtocolVersion,
                capabilities = new { },
                clientInfo = new { name = "MoodleCourseDownloader.Agent.Tests", version = "1.0" }
            }, deadline.Token).ConfigureAwait(false);
            Equal(ProtocolVersion, initialized.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString(),
                $"{scenario} fixture MCP version");
            await protocol.NotifyAsync("notifications/initialized", new { }, deadline.Token).ConfigureAwait(false);
            Equal(0, FixtureMoodle.ReadRequests(fixture.RequestsPath).Count,
                $"{scenario} fixture startup must not contact Moodle");
            await run(protocol, fixture, deadline.Token).ConfigureAwait(false);
            await protocol.CloseInputAsync().ConfigureAwait(false);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            Equal(0, process.ExitCode, $"{scenario} fixture subprocess exit code");
        }
        finally
        {
            if (child is not null)
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync().ConfigureAwait(false);
                }
                child.Dispose();
            }
            DeleteFixtureRoot(fixtureRoot);
        }
    }

    private static string CreateFixtureRoot()
    {
        string container = Path.Combine(AppContext.BaseDirectory, ".fixture-data");
        Directory.CreateDirectory(container);
        string root = Path.Combine(container, $"xmum-agent-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteFixtureRoot(string fixtureRoot)
    {
        string container = Path.Combine(AppContext.BaseDirectory, ".fixture-data");
        if (!IsWithin(fixtureRoot, container) || !Path.GetFileName(fixtureRoot).StartsWith("xmum-agent-", StringComparison.Ordinal))
            throw new InvalidOperationException("Refusing to delete outside the test fixture area.");
        try { Directory.Delete(fixtureRoot, recursive: true); }
        catch (DirectoryNotFoundException) { }
        if (Directory.Exists(container) && !Directory.EnumerateFileSystemEntries(container).Any())
            Directory.Delete(container);
    }

    private static Process StartFixtureProcess(string fixtureRoot, string scenario,
        string fixtureOption = "--fixture-stdio", Action<string>? onStandardError = null, string? sharedClient = null)
    {
        string executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate the test executable.");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = fixtureRoot
        };
        start.Environment[FixtureMoodle.ScenarioEnvironment] = scenario;
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetEntryAssembly()!.Location);
        start.ArgumentList.Add(fixtureOption);
        start.ArgumentList.Add(Path.GetFullPath(fixtureRoot));
        if (sharedClient is not null) start.ArgumentList.Add(sharedClient);
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        if (!process.Start())
            throw new InvalidOperationException("Could not start the isolated fixture subprocess.");
        process.ErrorDataReceived += (_, eventArgs) =>
        {
            if (eventArgs.Data is not null)
            {
                Console.Error.WriteLine($"[fixture stderr] {eventArgs.Data}");
                onStandardError?.Invoke(eventArgs.Data);
            }
        };
        process.BeginErrorReadLine();
        return process;
    }

    private static string CreateRestartableFixtureDirectory(string fixtureBase)
    {
        for (int attempt = 0; attempt < 16; attempt++)
        {
            string runRoot = Path.Combine(fixtureBase, $"run-{Guid.NewGuid():N}");
            if (Directory.Exists(runRoot) || File.Exists(runRoot))
                continue;
            Directory.CreateDirectory(runRoot);
            return runRoot;
        }
        throw new IOException("Could not create a unique restartable fixture run directory.");
    }

    private static async Task<JsonElement> CallToolAsync(McpProcess process, string name, object arguments, CancellationToken token)
    {
        using JsonDocument response = await process.RequestAsync("tools/call", new { name, arguments }, token).ConfigureAwait(false);
        JsonElement result = response.RootElement.GetProperty("result");
        if (result.TryGetProperty("isError", out JsonElement isError) && isError.ValueKind == JsonValueKind.True)
            throw new InvalidOperationException($"MCP tool {name} failed: {ExtractText(result)}");
        return ExtractToolPayload(result);
    }

    private static async Task<JsonElement> CallToolErrorAsync(McpProcess process, string name, object arguments, CancellationToken token)
    {
        using JsonDocument response = await process.RequestAsync("tools/call", new { name, arguments }, token).ConfigureAwait(false);
        JsonElement result = response.RootElement.GetProperty("result");
        True(result.TryGetProperty("isError", out JsonElement isError) && isError.ValueKind == JsonValueKind.True,
            $"MCP tool {name} should return isError=true");
        return ExtractToolPayload(result);
    }

    private static JsonElement ExtractToolPayload(JsonElement result)
    {
        if (result.TryGetProperty("structuredContent", out JsonElement structured) && structured.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            return structured.Clone();
        if (result.TryGetProperty("content", out JsonElement content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement block in content.EnumerateArray())
            {
                if (block.ValueKind != JsonValueKind.Object || !block.TryGetProperty("text", out JsonElement text) || text.ValueKind != JsonValueKind.String)
                    continue;
                try
                {
                    using JsonDocument document = JsonDocument.Parse(text.GetString()!);
                    return document.RootElement.Clone();
                }
                catch (JsonException) { }
            }
        }
        throw new InvalidOperationException("MCP tool result had neither JSON structuredContent nor JSON content[].text.");
    }

    private static async Task<JsonElement> WaitForJobAsync(McpProcess process, string jobId, CancellationToken token)
    {
        JsonElement current = await WaitForTerminalJobAsync(process, jobId, token).ConfigureAwait(false);
        string status = RequiredString(current, "status");
        True(status is "completed" or "partial", $"download job should complete, got {status}");
        return current;
    }

    private static async Task<JsonElement> WaitForTerminalJobAsync(McpProcess process, string jobId, CancellationToken token)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            JsonElement current = await CallToolAsync(process, "job_status", new { job_id = jobId }, token).ConfigureAwait(false);
            string status = RequiredString(current, "status");
            if (status is "completed" or "partial" or "failed" or "cancelled")
                return current;
            True(status is "queued" or "running", $"job_status returned unknown state {status}");
            await Task.Delay(50, token).ConfigureAwait(false);
        }
        throw new TimeoutException($"Download job {jobId} did not reach a terminal state.");
    }

    private static JsonElement FindMaterial(JsonElement materials, string fileName) => materials.EnumerateArray()
        .Single(item => item.TryGetProperty("file_name", out JsonElement name) && name.GetString() == fileName);

    private static JsonElement FindJobItem(JsonElement job, JsonElement materialId) => job.GetProperty("items").EnumerateArray()
        .Single(item => item.TryGetProperty("material_id", out JsonElement id) && Scalar(id) == Scalar(materialId));

    private static JsonElement FindJobItem(JsonElement job, string materialId) => job.GetProperty("items").EnumerateArray()
        .Single(item => item.TryGetProperty("material_id", out JsonElement id) && Scalar(id) == materialId);

    private static JsonElement FindItemByMaterialId(JsonElement result, JsonElement materialId)
    {
        foreach (string property in new[] { "items", "materials", "results" })
            if (result.TryGetProperty(property, out JsonElement items) && items.ValueKind == JsonValueKind.Array)
                foreach (JsonElement item in items.EnumerateArray())
                    if (item.TryGetProperty("material_id", out JsonElement id) && Scalar(id) == Scalar(materialId))
                        return item;
        throw new InvalidOperationException("check_updates did not return the selected material ID.");
    }

    private static string? ReadMetadata(JsonElement result, JsonElement entries, string property)
    {
        if (result.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String)
            return value.GetString();
        foreach (JsonElement entry in entries.EnumerateArray())
            if (entry.TryGetProperty(property, out value) && value.ValueKind == JsonValueKind.String)
                return value.GetString();
        return null;
    }

    private static string RequiredString(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(value.GetString()))
            throw new InvalidOperationException($"Expected nonempty {name} in MCP result.");
        return value.GetString()!;
    }

    private static string Scalar(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString()! : value.ToString();

    private static string ExtractText(JsonElement result) => result.TryGetProperty("content", out JsonElement content) && content.ValueKind == JsonValueKind.Array
        ? string.Join("\n", content.EnumerateArray().Where(item => item.TryGetProperty("text", out _)).Select(item => item.GetProperty("text").GetString()))
        : result.GetRawText();

    private static int CountTransfers(IEnumerable<string> requests, string fileName) => requests.Count(line =>
        line.StartsWith("GET ", StringComparison.Ordinal) && line.Contains(Uri.EscapeDataString(fileName), StringComparison.OrdinalIgnoreCase));

    private static bool IsWithin(string path, string root)
    {
        string normalized = Path.GetFullPath(path);
        string prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string HashFile(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private static void Pass(string description)
    {
        _checks++;
        Console.WriteLine($"PASS: {description}");
    }

    private static void True(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
        _checks++;
    }

    private static void Equal<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{message}: expected '{expected}', got '{actual}'.");
        _checks++;
    }

    private sealed class McpProcess(Process process)
    {
        private int _nextId;
        private readonly StreamReader _reader = process.StandardOutput;
        private readonly StreamWriter _writer = new(process.StandardInput.BaseStream, new UTF8Encoding(false), leaveOpen: true)
        {
            AutoFlush = true
        };

        internal async Task<JsonDocument> RequestAsync(string method, object parameters, CancellationToken token)
        {
            int id = Interlocked.Increment(ref _nextId);
            await WriteAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, token).ConfigureAwait(false);
            while (true)
            {
                string line = await _reader.ReadLineAsync(token).ConfigureAwait(false)
                    ?? throw new EndOfStreamException($"MCP server exited before responding to {method} (id {id}).");
                JsonDocument message;
                try { message = JsonDocument.Parse(line); }
                catch (JsonException error)
                {
                    throw new InvalidOperationException($"MCP stdout contained non-JSON text: {line}", error);
                }
                if (message.RootElement.TryGetProperty("id", out JsonElement responseId) && responseId.GetInt32() == id)
                    return message;
                message.Dispose();
            }
        }

        internal Task NotifyAsync(string method, object parameters, CancellationToken token) =>
            WriteAsync(new { jsonrpc = "2.0", method, @params = parameters }, token);

        internal async Task CloseInputAsync()
        {
            await _writer.FlushAsync().ConfigureAwait(false);
            process.StandardInput.Close();
        }

        private async Task WriteAsync(object message, CancellationToken token)
        {
            string line = JsonSerializer.Serialize(message);
            await _writer.WriteLineAsync(line.AsMemory(), token).ConfigureAwait(false);
        }
    }
}

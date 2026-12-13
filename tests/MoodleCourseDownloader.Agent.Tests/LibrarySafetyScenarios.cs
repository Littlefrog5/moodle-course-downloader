using System.Diagnostics;
using System.Text.Json;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader.Agent.Tests;

internal static partial class Program
{
    private static string OriginalFixtureId => $"{FixtureMoodle.CourseId}:{FixtureMoodle.ExistingMaterialId}";
    private static string MissingFixtureId => $"{FixtureMoodle.CourseId}:{FixtureMoodle.MissingMaterialId}";

    private static async Task RunLibrarySafetyScenariosAsync()
    {
        await RunFixtureScenarioAsync("offline", async (protocol, fixture, token) =>
        {
            JsonElement courses = await CallToolAsync(protocol, "list_courses", new { query = "算法", semester = "2026/09" }, token);
            Equal("cache", RequiredString(courses, "source"), "offline course source");
            Equal(FixtureMoodle.CourseId, courses.GetProperty("courses")[0].GetProperty("course_id").GetInt64(), "offline course ID");
            Equal(JsonValueKind.Null, courses.GetProperty("checked_at").ValueKind, "unknown legacy check time is null");
            _ = RequiredString(courses, "cache_saved_at");
            JsonElement files = await CallToolAsync(protocol, "list_materials",
                new { course_id = FixtureMoodle.CourseId, query = "Lecture 1" }, token);
            Equal("cache", RequiredString(files, "source"), "offline file source");
            Equal(MissingFixtureId, RequiredString(files.GetProperty("materials")[0], "material_id"), "offline file ID");
            Equal(0, FixtureMoodle.ReadRequests(fixture.RequestsPath).Count, "cache queries must not attempt network access");
            JsonElement live = await CallToolErrorAsync(protocol, "list_courses", new { refresh = true }, token);
            Equal("network_error", RequiredString(live, "error"), "forced refresh must not silently use stale data");
            var afterFailure = await CallToolAsync(protocol, "list_courses", new { }, token);
            Equal("cache", RequiredString(afterFailure, "source"), "failed refresh preserves offline cache");
            Pass("offline courses and materials use cache; legacy cache cannot claim a live timestamp");
        });

        await RunFixtureScenarioAsync("weak-version", async (protocol, fixture, token) =>
        {
            string before = HashFile(fixture.ExistingOriginalPath);
            var check = await CallToolAsync(protocol, "check_updates",
                new { course_id = FixtureMoodle.CourseId, material_ids = new[] { OriginalFixtureId } }, token);
            Equal("version_unknown", RequiredString(FindJobItem(check, OriginalFixtureId), "status"), "weak version inspection");
            string jobId = await StartFixtureDownloadAsync(protocol, OriginalFixtureId, "new_copy", token);
            var job = await WaitForTerminalJobAsync(protocol, jobId, token);
            Equal("version_unknown", RequiredString(FindJobItem(job, OriginalFixtureId), "status"), "weak version new_copy");
            Equal(0, CountTransfers(FixtureMoodle.ReadRequests(fixture.RequestsPath), FixtureMoodle.ExistingFileName), "weak version does not download bytes");
            Equal(before, HashFile(fixture.ExistingOriginalPath), "weak version original hash");
            Equal(0, CountNewCopies(fixture), "weak version must not create a copy");
            Pass("a weak ETag/newer timestamp without strong evidence remains version_unknown and never downloads");
        });

        await WithSharedFixtureAsync(twoClients: true, async (fixture, gate, clients, token) =>
        {
            string original = fixture.ExistingOriginalPath;
            string before = HashFile(original);
            string directory = Path.GetDirectoryName(original)!;
            var staleDesktop = fixture.OpenDesktopLibrary();
            var liveDesktop = fixture.OpenDesktopLibrary();
            string[] jobIds = [await StartFixtureDownloadAsync(clients[0], OriginalFixtureId, "new_copy", token),
                await StartFixtureDownloadAsync(clients[1], OriginalFixtureId, "new_copy", token)];
            await WaitForTransferAsync(gate, "first", token);
            await WaitForTransferAsync(gate, "second", token);
            string tutorialDir = Path.Combine(fixture.DownloadsRoot, "桌面选定教程目录");
            True(liveDesktop.SetCategoryDirectory(FixtureMoodle.CourseId, "Tutorial", tutorialDir), "desktop can write while two bodies are in flight");
            File.WriteAllText(Path.Combine(gate, "release"), "go");
            var a = FindJobItem(await WaitForTerminalJobAsync(clients[0], jobIds[0], token), OriginalFixtureId);
            var b = FindJobItem(await WaitForTerminalJobAsync(clients[1], jobIds[1], token), OriginalFixtureId);
            string[] statuses = [RequiredString(a, "status"), RequiredString(b, "status")];
            Equal("saved", statuses.Single(status => status == "saved"), "one process commits the separate newer copy");
            Equal("local_conflict", statuses.Single(status => status != "saved"), "the other process must not allocate a new name");
            string saved = RequiredString(statuses[0] == "saved" ? a : b, "path");
            Equal(Path.Combine(directory, "Lecture 2 (Moodle新版).pdf"), saved, "approved newer copy path");
            True(FixtureMoodle.UpdatedBody.SequenceEqual(File.ReadAllBytes(saved)), "new copy matches simulated Moodle bytes");
            Equal(1, CountNewCopies(fixture), "exactly one copy across two processes");
            Equal(before, HashFile(original), "two competing processes preserve the original SHA-256");
            Equal(0, CountPartialFiles(fixture), "both staging files were removed");
            True(staleDesktop.SetOverrides(new Dictionary<string, string?> { [MissingFixtureId] = "Tutorial" }),
                "stale desktop instance can save an unrelated classification");
            var after = fixture.OpenDesktopLibrary().Capture();
            Equal(tutorialDir, after.ResolveDirectory(FixtureMoodle.CourseId, "Tutorial"), "concurrent desktop location survives Agent commit");
            Equal("Tutorial", after.CategoryId(MissingFixtureId, FixtureMoodle.CourseId, CourseMaterialCategory.Lecture),
                "desktop classification survives alongside Agent record");
            Equal(saved, after.FindFile(OriginalFixtureId, directory)?.Path, "stale desktop save keeps Agent path in library");
            Equal(HashFile(saved), after.FindFile(OriginalFixtureId, directory)?.Sha256?.ToUpperInvariant(), "Agent library baseline hash matches saved bytes");
            Pass("two subprocesses produce exactly one newer copy; concurrent/stale desktop edits retain the resulting record");
        });

        await WithSharedFixtureAsync(twoClients: false, async (fixture, gate, clients, token) =>
        {
            string before = HashFile(fixture.ExistingOriginalPath);
            string jobId = await StartFixtureDownloadAsync(clients[0], OriginalFixtureId, "new_copy", token);
            await WaitForTransferAsync(gate, "first", token);
            string target = Path.Combine(fixture.DownloadsRoot, "变更后的讲义目录");
            True(fixture.OpenDesktopLibrary().SetCategoryDirectory(FixtureMoodle.CourseId, "Lecture", target), "desktop saves a changed destination during transfer");
            File.WriteAllText(Path.Combine(gate, "release"), "go");
            var job = await WaitForTerminalJobAsync(clients[0], jobId, token);
            Equal("local_conflict", RequiredString(FindJobItem(job, OriginalFixtureId), "status"), "changed destination conflicts at commit");
            Equal(0, CountNewCopies(fixture), "neither old nor new destination receives a copy");
            True(!Directory.Exists(target), "Agent did not silently switch to the new folder");
            var after = fixture.OpenDesktopLibrary().Capture();
            Equal(target, after.ResolveDirectory(FixtureMoodle.CourseId, "Lecture"), "desktop destination saved");
            Equal(before, after.FindFile(OriginalFixtureId, Path.GetDirectoryName(fixture.ExistingOriginalPath)!)?.Sha256?.ToUpperInvariant(),
                "desktop destination change retained the earlier record");
            Equal(before, HashFile(fixture.ExistingOriginalPath), "conflict preserves original bytes");
            Equal(0, CountPartialFiles(fixture), "conflict removes staging bytes");
            Pass("a desktop destination change during transfer conflicts rather than moving, overwriting or dropping a record");
        });

        await WithSharedFixtureAsync(twoClients: false, async (fixture, gate, clients, token) =>
        {
            string before = HashFile(fixture.ExistingOriginalPath);
            string jobId = await StartFixtureDownloadAsync(clients[0], MissingFixtureId, "missing", token);
            await WaitForTransferAsync(gate, "first", token);
            Equal(1, CountPartialFiles(fixture), "cancellation exercises a transfer with a staging file");
            var cancel = await CallToolAsync(clients[0], "cancel_job", new { job_id = jobId }, token);
            True(cancel.GetProperty("cancel_requested").GetBoolean(), "cancel_job accepted cancellation");
            var job = await WaitForTerminalJobAsync(clients[0], jobId, token);
            Equal("cancelled", RequiredString(job, "status"), "cancelled job terminal status");
            Equal("cancelled", RequiredString(FindJobItem(job, MissingFixtureId), "status"), "cancelled item status");
            Equal(0, Directory.EnumerateFiles(fixture.DownloadsRoot, FixtureMoodle.MissingFileName, SearchOption.AllDirectories).Count(),
                "cancellation must not commit the selected file");
            Equal(0, CountPartialFiles(fixture), "cancellation removes staging file");
            Equal(before, HashFile(fixture.ExistingOriginalPath), "cancellation preserves existing bytes");
            Pass("cancel_job stops an in-flight download, removes its part file and leaves existing files unchanged");
        });
    }

    private static async Task WithSharedFixtureAsync(bool twoClients,
        Func<FixtureMoodle, string, IReadOnlyList<McpProcess>, CancellationToken, Task> test)
    {
        string root = CreateFixtureRoot();
        List<(Process Child, McpProcess Client)> hosts = [];
        try
        {
            var fixture = new FixtureMoodle(root);
            _ = fixture.CreateService(); // Seed exactly once, in the parent; children never replace the baseline.
            string gate = Path.Combine(root, "transfer-gate");
            Directory.CreateDirectory(gate);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            string[] clientNames = twoClients ? ["first", "second"] : ["first"];
            foreach (string id in clientNames)
            {
                var child = StartFixtureProcess(root, FixtureMoodle.DefaultScenario, "--fixture-stdio-shared", sharedClient: id);
                var client = new McpProcess(child);
                hosts.Add((child, client));
                using var handshake = await client.RequestAsync("initialize", new { protocolVersion = ProtocolVersion,
                    capabilities = new { }, clientInfo = new { name = $"fixture-{id}", version = "1.0" } }, deadline.Token);
                Equal(ProtocolVersion, RequiredString(handshake.RootElement.GetProperty("result"), "protocolVersion"), "shared fixture initialization");
                await client.NotifyAsync("notifications/initialized", new { }, deadline.Token);
            }
            await test(fixture, gate, hosts.Select(host => host.Client).ToArray(), deadline.Token);
            foreach (var host in hosts)
            {
                await host.Client.CloseInputAsync();
                await host.Child.WaitForExitAsync(deadline.Token);
                Equal(0, host.Child.ExitCode, "shared fixture subprocess exit code");
            }
        }
        finally
        {
            foreach (var host in hosts)
            {
                if (!host.Child.HasExited)
                {
                    host.Child.Kill(entireProcessTree: true);
                    await host.Child.WaitForExitAsync();
                }
                host.Child.Dispose();
            }
            DeleteFixtureRoot(root);
        }
    }

    private static async Task<string> StartFixtureDownloadAsync(McpProcess protocol, string id, string mode, CancellationToken token)
    {
        var job = await CallToolAsync(protocol, "download_materials",
            new { course_id = FixtureMoodle.CourseId, material_ids = new[] { id }, mode }, token);
        return RequiredString(job, "job_id");
    }

    private static async Task WaitForTransferAsync(string gate, string client, CancellationToken token)
    {
        while (!File.Exists(Path.Combine(gate, client + ".ready"))) await Task.Delay(20, token);
    }

    private static int CountNewCopies(FixtureMoodle fixture) =>
        Directory.EnumerateFiles(fixture.DownloadsRoot, "*Moodle新版*", SearchOption.AllDirectories).Count();

    private static int CountPartialFiles(FixtureMoodle fixture) =>
        Directory.EnumerateFiles(fixture.DownloadsRoot, "*.part", SearchOption.AllDirectories).Count();
}

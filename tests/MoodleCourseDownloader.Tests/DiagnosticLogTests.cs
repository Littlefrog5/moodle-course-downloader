using System.IO.Compression;
using System.Text.Json;
using MoodleCourseDownloader.Core;

internal static partial class Program
{
    private static (string Name, Func<Task> Test)[] DiagnosticLogTests() =>
    [
        ("diagnostic ZIP drains queued entries and excludes private values and unrelated files", DiagnosticPrivacyAsync),
        ("diagnostic rotation keeps the newest five bounded files across two writers", DiagnosticRotationAsync),
        ("diagnostic export ignores an interrupted last line and logging resumes on restart", DiagnosticPartialWriteAsync),
        ("diagnostic export reports empty, existing and inaccessible destinations without overwrite", DiagnosticExportFailuresAsync)
    ];

    private static Task DiagnosticPrivacyAsync() => WithDiagnosticTestDirectory(async root =>
    {
        const string privateName = "private-Tutorial-11.pdf";
        string directory = Directory.CreateDirectory(Path.Combine(root, "Logs")).FullName;
        File.WriteAllText(Path.Combine(directory, "account.dpapi"), FakeSecret);
        File.WriteAllText(Path.Combine(directory, "runtime-private.jsonl"), privateName);
        File.WriteAllText(Path.Combine(directory, "runtime-000000000001.jsonl.bak"), privateName);
        Directory.CreateDirectory(Path.Combine(directory, "nested"));
        File.WriteAllText(Path.Combine(directory, "nested", "runtime-000000000002.jsonl"), privateName);
        using var log = new DiagnosticLog(directory, new(1, 1, 0));
        log.RecordProbe(new MoodleProbeResult(ProbeStatus.Success, new(1234, privateName), [Cookie]));
        log.Record(DiagnosticEvent.Download, DiagnosticState.Failed,
            error: DiagnosticLog.Classify(new UnauthorizedAccessException(Path.Combine(root, privateName))));
        log.RecordBatchErrors(DiagnosticEvent.Download, 1,
            [BatchDownloadError.PermissionDenied, BatchDownloadError.PermissionDenied, BatchDownloadError.LocalConflict]);
        log.RecordAvailability(1, 5, 1, 0, 4, 5, [DownloadBlockReason.NoEligibleSelection, DownloadBlockReason.LibraryChecking]);
        string archive = Path.Combine(root, "logs.zip");
        Equal(DiagnosticExportResult.Saved, await log.ExportAsync(archive));
        var (names, text) = ReadDiagnosticZip(archive);
        Expect(names.SequenceEqual(["runtime-000000000001.jsonl"]), "Only the app's reserved log filenames belong in the archive root.");
        Expect(!text.Contains(privateName) && !text.Contains(FakeSecret) && !text.Contains("MoodleSession") && !text.Contains(root),
            "Do not include cookie, course/file name, exception message or path.");
        var rows = DiagnosticRows(text);
        Equal(5, rows.Length);
        Expect(rows.All(row => row.GetProperty("schema").GetInt32() == 1 && row.GetProperty("version").GetString() == "1.1.0" &&
            row.GetProperty("time").GetDateTimeOffset().Offset == TimeSpan.Zero && row.GetProperty("run").GetGuid() != Guid.Empty),
            "Every row has a schema, version, run ID and UTC time.");
        Equal("Success", rows[0].GetProperty("probeStatus").GetString());
        Equal("AccessDenied", rows[1].GetProperty("error").GetString());
        Equal("PermissionDenied", rows[2].GetProperty("batchError").GetString());
        Equal(2, rows[2].GetProperty("failures").GetInt32());
        Equal("LibraryChecking", rows[4].GetProperty("blockers")[1].GetString());
    });

    private static Task DiagnosticRotationAsync() => WithDiagnosticTestDirectory(async root =>
    {
        Equal(2 * 1024 * 1024, DiagnosticLog.MaxFileBytes);
        Equal(5, DiagnosticLog.MaxFiles);
        const int cap = 1024;
        string directory = Path.Combine(root, "Logs");
        using var first = new DiagnosticLog(directory, new(1, 1), maxBytes: cap);
        using var second = new DiagnosticLog(directory, new(1, 1), maxBytes: cap);
        for (int i = 0; i < 80; ++i)
        {
            first.Record(DiagnosticEvent.Scan, DiagnosticState.Completed, files: i);
            second.Record(DiagnosticEvent.Scan, DiagnosticState.Completed, files: i);
        }
        Equal(DiagnosticExportResult.Saved, await second.ExportAsync(Path.Combine(root, "second.zip")));
        first.Record(DiagnosticEvent.Download, DiagnosticState.Completed, saved: 901);
        string archive = Path.Combine(root, "final.zip");
        Equal(DiagnosticExportResult.Saved, await first.ExportAsync(archive));
        var logs = new DirectoryInfo(directory).EnumerateFiles("runtime-*.jsonl").OrderBy(file => file.Name).ToArray();
        var snapshot = ReadDiagnosticZip(archive);
        Equal(5, logs.Length);
        Expect(logs.All(file => file.Length is > 0 and <= cap) && logs[0].Name != "runtime-000000000001.jsonl",
            "Rotation replaces the oldest segments and never exceeds the byte limit.");
        Expect(snapshot.Names.SequenceEqual(logs.Select(file => file.Name)), "Export includes all five retained segments in order.");
        Equal(901, DiagnosticRows(snapshot.Text)[^1].GetProperty("saved").GetInt32());
    });

    private static Task DiagnosticPartialWriteAsync() => WithDiagnosticTestDirectory(async root =>
    {
        string directory = Path.Combine(root, "Logs");
        using (var first = new DiagnosticLog(directory, new(1, 1)))
        {
            first.Record(DiagnosticEvent.App, DiagnosticState.Started);
            Equal(DiagnosticExportResult.Saved, await first.ExportAsync(Path.Combine(root, "before.zip")));
        }
        File.AppendAllText(Directory.GetFiles(directory, "runtime-*.jsonl").Single(), "truncated record");
        using var next = new DiagnosticLog(directory, new(1, 1));
        next.Record(DiagnosticEvent.App, DiagnosticState.Started);
        string archive = Path.Combine(root, "after.zip");
        Equal(DiagnosticExportResult.Saved, await next.ExportAsync(archive));
        var snapshot = ReadDiagnosticZip(archive);
        var rows = DiagnosticRows(snapshot.Text);
        Equal(2, snapshot.Names.Length);
        Equal(2, rows.Length);
        Expect(rows[0].GetProperty("run").GetGuid() != rows[1].GetProperty("run").GetGuid(), "A restart assigns a fresh run ID.");
    });

    private static Task DiagnosticExportFailuresAsync() => WithDiagnosticTestDirectory(async root =>
    {
        using var log = new DiagnosticLog(Path.Combine(root, "Logs"), new(1, 1));
        string archive = Path.Combine(root, "existing.zip");
        Equal(DiagnosticExportResult.Empty, await log.ExportAsync(archive));
        Expect(!File.Exists(archive), "Do not create a ZIP without logs.");
        log.Record(DiagnosticEvent.App, DiagnosticState.Started);
        File.WriteAllText(archive, "keep this existing ZIP");
        Equal(DiagnosticExportResult.Exists, await log.ExportAsync(archive));
        Equal("keep this existing ZIP", File.ReadAllText(archive));
        Equal(DiagnosticExportResult.Failed, await log.ExportAsync(Path.Combine(root, "missing folder", "logs.zip")));
        Equal(DiagnosticExportResult.Failed, await log.ExportAsync(Path.Combine(root, "account.dpapi")));
        string blocked = Path.Combine(root, "cannot-create-log-directory");
        File.WriteAllText(blocked, "keep this existing file");
        using var brokenLog = new DiagnosticLog(blocked, new(1, 1));
        brokenLog.Record(DiagnosticEvent.App, DiagnosticState.Started);
        Equal(DiagnosticExportResult.Failed, await brokenLog.ExportAsync(Path.Combine(root, "blocked.zip")));
        Equal("keep this existing file", File.ReadAllText(blocked));
        Equal(DiagnosticExportResult.Saved, await log.ExportAsync(Path.Combine(root, "retry.zip")));
        Expect(!Directory.EnumerateFiles(root, "*.tmp").Any(), "No partially written ZIP remains.");
    });

    private static async Task WithDiagnosticTestDirectory(Func<string, Task> test)
    {
        string root = Directory.CreateTempSubdirectory("moodle-diagnostic-test-").FullName;
        try { await test(root); }
        finally
        {
            if (!string.Equals(Path.GetDirectoryName(root), Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(root).StartsWith("moodle-diagnostic-test-", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected diagnostics test path.");
            Directory.Delete(root, recursive: true);
        }
    }

    private static (string[] Names, string Text) ReadDiagnosticZip(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        return (archive.Entries.Select(entry => entry.FullName).ToArray(), string.Concat(archive.Entries.Select(entry =>
        {
            using var reader = new StreamReader(entry.Open());
            return reader.ReadToEnd();
        })));
    }

    private static JsonElement[] DiagnosticRows(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
}

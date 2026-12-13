using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using MoodleCourseDownloader.Core;

internal static partial class Program
{
    private static async Task BatchReviewBeforeDestination()
    {
        using var output = new BatchTestFolder();
        int transfers = 0;
        MoodleClient client = Client((_, request, _) =>
        {
            Equal(11L, FileRequestId(request));
            if (request.Method == HttpMethod.Get) transfers++;
            return Task.FromResult(BatchAttachment("Lecture.pdf", Bytes("unchanged")));
        });
        var batch = CourseBatchDownload.ForReview(client, [new(10, "Java", [new("Week 1", [BatchItem(11)])])]);
        var file = (await batch.PrepareAsync([Cookie])).Files.Single();
        Equal(0, transfers);
        Expect(!Directory.EnumerateFileSystemEntries(output.Path).Any(), "Review must leave the destination untouched.");
        BatchDownloadSelection[] selection = [new(file.Id, CourseMaterialCategory.Lab, true)];
        ExpectThrows<InvalidOperationException>(() => batch.Confirm(selection));
        batch.Confirm(selection, output.Path);
        Equal(0, transfers);
        var result = await batch.RunAsync([Cookie]);
        Equal(1, result.SavedCount);
        Equal(1, transfers);
        Equal("unchanged", await File.ReadAllTextAsync(Path.Combine(output.Path, "Java", "Lab", "Lecture.pdf")));
    }

    private static async Task BatchSelectedFiles()
    {
        using var output = new BatchTestFolder();
        string lesson = Directory.CreateDirectory(Path.Combine(output.Path, "Course_1", "Lecture")).FullName;
        string previous = Path.Combine(lesson, "Lecture.pdf");
        await File.WriteAllTextAsync(previous, "existing file");

        var requests = new List<long>();
        MoodleClient client = Client((_, request, _) =>
        {
            long id = FileRequestId(request);
            if (request.Method == HttpMethod.Get) requests.Add(id);
            return Task.FromResult(BatchAttachment(id == 11 ? "Lecture.pdf" : "NUL.pdf", Bytes($"original-{id}")));
        });
        BatchDownloadCourse course = new(101, "Course/1", [new("Week:1",
            [BatchItem(11), BatchItem(12), BatchItem(44, "folder"), BatchItem(13), BatchItem(11)])],
            new HashSet<long> { 11, 12 });
        var batch = new CourseBatchDownload(client, [course], output.Path);
        await ConfirmSuggestionsAsync(batch);
        BatchDownloadSummary result = await batch.RunAsync([Cookie]);

        Equal("11,12", string.Join(',', requests));
        Equal(2, result.SavedCount);
        Expect(!result.CanRetry && result.ArchivePath is null, "The selected batch should be complete without a ZIP.");
        Equal("existing file", await File.ReadAllTextAsync(previous));
        Equal("original-11", await File.ReadAllTextAsync(Path.Combine(lesson, "Lecture (2).pdf")));
        Equal("original-12", await File.ReadAllTextAsync(Path.Combine(output.Path, "Course_1", "Others", "_NUL.pdf")));
        Equal("_NUL.pdf", result.ClassificationReviews.Single().FileName);
        AssertNoBatchPartials(output.Path);
    }

    private static async Task BatchSemesterArchive()
    {
        using var output = new BatchTestFolder();
        string previousZip = Path.Combine(output.Path, "2026-09.zip");
        await File.WriteAllTextAsync(previousZip, "original archive");
        var directoryRequests = new List<long>();
        var fileRequests = new List<long>();
        MoodleClient client = Client(async (_, request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/my/courses.php")
                return Html(CoursesPage);
            if (request.Method == HttpMethod.Post)
            {
                long course = await CourseRequestId(request, token);
                directoryRequests.Add(course);
                return BatchWireDirectory(course, course + 100, includeActivity: true);
            }
            long file = FileRequestId(request);
            if (request.Method == HttpMethod.Get) fileRequests.Add(file);
            return BatchAttachment("Handout.pdf", Bytes($"source-{file}"));
        });
        var batch = new CourseBatchDownload(client, [new(10, "Math"), new(20, "math"), new(10, "Repeated")],
            output.Path, "2026/09");
        string expectedRoot = Path.Combine(output.Path, "2026-09 (2)");
        var progress = new BatchTestProgress(info =>
        {
            if (info is { Stage: BatchDownloadStage.CreatingArchive, Completed: 0 })
                File.WriteAllText(Path.Combine(expectedRoot, "local-notes.txt"), "not from Moodle");
        });

        await ConfirmSuggestionsAsync(batch);
        BatchDownloadSummary result = await batch.RunAsync([Cookie], progress);
        Equal("10,20", string.Join(',', directoryRequests));
        Equal("110,120", string.Join(',', fileRequests));
        Equal(2, result.SavedCount);
        Equal(2, result.SkippedActivities);
        Equal(expectedRoot, result.OutputDirectory);
        Equal(Path.Combine(output.Path, "2026-09 (2).zip"), result.ArchivePath);
        Equal("original archive", await File.ReadAllTextAsync(previousZip));
        using ZipArchive archive = ZipFile.OpenRead(result.ArchivePath!);
        Equal("Math/Lecture/Handout.pdf|math (2)/Lecture/Handout.pdf", string.Join('|', archive.Entries.Select(entry => entry.FullName)));
        Equal(0, result.ClassificationReviews.Count);
        using var first = new StreamReader(archive.Entries[0].Open());
        using var second = new StreamReader(archive.Entries[1].Open());
        Equal("source-110", await first.ReadToEndAsync());
        Equal("source-120", await second.ReadToEndAsync());
        AssertNoBatchPartials(output.Path);
    }

    private static async Task BatchRetryFailures()
    {
        using var output = new BatchTestFolder();
        var fileRequests = new List<long>();
        int directoryRequests = 0;
        bool restored = false;
        MoodleClient client = Client(async (_, request, token) =>
        {
            if (request.RequestUri!.AbsolutePath == "/my/courses.php")
                return Html(CoursesPage);
            if (request.Method == HttpMethod.Post)
            {
                Equal(40L, await CourseRequestId(request, token));
                directoryRequests++;
                return restored ? BatchWireDirectory(40, 4) : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            long file = FileRequestId(request);
            if (request.Method == HttpMethod.Get) fileRequests.Add(file);
            return file == 2 && !restored && request.Method == HttpMethod.Get
                ? new HttpResponseMessage(HttpStatusCode.Forbidden)
                : BatchAttachment($"{file}.pdf", Bytes($"source-{file}"));
        });
        var batch = new CourseBatchDownload(client,
            [new(30, "Course", [new("Week 1", [BatchItem(1), BatchItem(2), BatchItem(3)])]), new(40, "Remote course")],
            output.Path, "2026/09");

        BatchDownloadPreview preview = await ConfirmSuggestionsAsync(batch);
        Equal(BatchDownloadError.ReadFailed, preview.Failures.Single().Error);
        BatchDownloadSummary incomplete = await batch.RunAsync([Cookie]);
        Equal("1,2,3", string.Join(',', fileRequests));
        Equal(2, incomplete.SavedCount);
        Equal(1, incomplete.RemainingFiles);
        Equal(BatchDownloadError.PermissionDenied, incomplete.Failures.Single().Error);
        Equal(BatchDownloadError.ReadFailed, incomplete.ScanFailures.Single().Error);
        Expect(incomplete.ArchivePath is null && incomplete.CanRetry, "An incomplete semester must be retryable without a ZIP.");
        AssertNoBatchPartials(output.Path);

        restored = true;
        BatchDownloadSummary finished = await batch.RunAsync([Cookie]);
        Equal(1, directoryRequests);
        Equal("1,2,3,2", string.Join(',', fileRequests));
        Equal(3, finished.SavedCount);
        Equal(0, finished.Failures.Count);
        Expect(!finished.CanRetry && File.Exists(finished.ArchivePath), "The completed retry should create an archive.");
        using var archive = ZipFile.OpenRead(finished.ArchivePath!);
        Equal(3, archive.Entries.Count);
    }

    private static async Task BatchLoginRequired()
    {
        using var output = new BatchTestFolder();
        var requests = new List<long>();
        var freshCookie = Cookie with { Value = "fresh-batch-fixture" };
        MoodleClient client = Client((jar, request, _) =>
        {
            long file = FileRequestId(request);
            if (request.Method == HttpMethod.Get) requests.Add(file);
            bool freshSession = jar.GetCookies(request.RequestUri!)["MoodleSession"]?.Value == freshCookie.Value;
            return Task.FromResult(file == 2 && !freshSession && request.Method == HttpMethod.Get ? FileRedirect("/login/index.php") :
                BatchAttachment($"{file}.pdf", Bytes("fixture")));
        });
        var batch = new CourseBatchDownload(client,
            [new(101, "Course", [new("Week", [BatchItem(1), BatchItem(2), BatchItem(3)])])], output.Path);
        await ConfirmSuggestionsAsync(batch);
        BatchDownloadSummary expired = await batch.RunAsync([Cookie]);
        Equal("1,2", string.Join(',', requests));
        Equal(1, expired.SavedCount);
        Equal(2, expired.RemainingFiles);
        Expect(expired.NeedsLogin, "An expired session must stop the queue.");

        BatchDownloadSummary resumed = await batch.RunAsync([freshCookie]);
        Equal("1,2,2,3", string.Join(',', requests));
        Equal(3, resumed.SavedCount);
        Expect(!resumed.NeedsLogin && !resumed.CanRetry, "The fresh session should finish the outstanding files.");
        AssertNoBatchPartials(output.Path);
    }

    private static async Task BatchCancelTransfer()
    {
        using var output = new BatchTestFolder();
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<long>();
        MoodleClient client = Client((_, request, _) =>
        {
            long file = FileRequestId(request);
            if (request.Method == HttpMethod.Get) requests.Add(file);
            return Task.FromResult(file == 2 ? BatchAttachment("2.pdf", new BatchSlowContent(started)) :
                BatchAttachment($"{file}.pdf", Bytes("completed")));
        });
        var batch = new CourseBatchDownload(client,
            [new(10, "Course", [new("Week", [BatchItem(1), BatchItem(2), BatchItem(3)])])], output.Path);
        await ConfirmSuggestionsAsync(batch);
        Expect(!started.Task.IsCompleted, "Preparing the list cannot stream file bytes.");
        Task<BatchDownloadSummary> running = batch.RunAsync([Cookie], cancellationToken: cancellation.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Expect(Directory.EnumerateFiles(output.Path, "*.part", SearchOption.AllDirectories).Any(), "Expected an open partial file.");
        }
        finally { cancellation.Cancel(); }

        BatchDownloadSummary stopped = await running.WaitAsync(TimeSpan.FromSeconds(8));
        Equal("1,2", string.Join(',', requests));
        Equal(1, stopped.SavedCount);
        Equal(2, stopped.RemainingFiles);
        Expect(stopped.Cancelled && stopped.CanRetry, "The stopped transfer should be retryable.");
        Equal("completed", await File.ReadAllTextAsync(Path.Combine(output.Path, "Course", "Others", "1.pdf")));
        Expect(!File.Exists(Path.Combine(output.Path, "Course", "Others", "2.pdf")), "A cancelled file cannot be published.");
        Equal("1.pdf", stopped.ClassificationReviews.Single().FileName);
        AssertNoBatchPartials(output.Path);
    }

    private static async Task BatchCancelArchive()
    {
        using var output = new BatchTestFolder();
        using var cancellation = new CancellationTokenSource();
        int requests = 0;
        MoodleClient client = Client((_, request, _) =>
        {
            long file = FileRequestId(request);
            if (request.Method == HttpMethod.Get) requests++;
            return Task.FromResult(BatchAttachment($"{file}.pdf", Bytes("completed")));
        });
        var batch = new CourseBatchDownload(client,
            [new(10, "Course", [new("Week", [BatchItem(1)])])], output.Path, "2026/09");
        var cancelZip = new BatchTestProgress(info =>
        {
            if (info.Stage == BatchDownloadStage.CreatingArchive)
                cancellation.Cancel();
        });

        await ConfirmSuggestionsAsync(batch);
        BatchDownloadSummary stopped = await batch.RunAsync([Cookie], cancelZip, cancellation.Token);
        Expect(stopped is { Cancelled: true, CanRetry: true, ArchivePending: true, ArchivePath: null },
            "Cancellation during ZIP creation must leave a retryable archive step.");
        Equal(1, stopped.SavedCount);
        Equal(0, stopped.RemainingFiles);
        Expect(!Directory.EnumerateFiles(output.Path, "*.zip").Any(), "Cancellation cannot publish a ZIP.");
        AssertNoBatchPartials(output.Path);

        BatchDownloadSummary resumed = await batch.RunAsync([Cookie]);
        Equal(1, requests);
        Expect(!resumed.CanRetry && File.Exists(resumed.ArchivePath), "Retry should only regenerate the ZIP.");
    }

    private static async Task BatchNoFiles()
    {
        using var output = new BatchTestFolder();
        MoodleClient client = Client((_, _, _) => throw new InvalidOperationException("An activity should never trigger a file request."));
        var batch = new CourseBatchDownload(client,
            [new(101, "Course", [new("Week", [BatchItem(11, "assign"), BatchItem(12, "forum")])])], output.Path, "2026/09");
        BatchDownloadPreview result = await batch.PrepareAsync([Cookie]);
        Equal(0, result.Files.Count);
        Equal(2, result.SkippedActivities);
        try
        {
            batch.Confirm([]);
            throw new InvalidOperationException("An empty preview was confirmed.");
        }
        catch (ArgumentException) { }
        Expect(!Directory.EnumerateFileSystemEntries(output.Path).Any(), "An empty batch cannot create destination files.");
    }

    private static async Task BatchClassifiesAcrossSections()
    {
        using var output = new BatchTestFolder();
        string[] names = ["Notes.pdf", "Notes.pdf", "Notes.pdf", "Tutorial 2.pdf", "Course Syllabus.pdf"];
        MoodleClient client = Client((_, request, _) =>
        {
            long id = FileRequestId(request);
            return Task.FromResult(BatchAttachment(names[id - 1], Bytes($"contents-{id}")));
        });
        var course = new BatchDownloadCourse(13321, "CYS203 Probability and Statistics",
        [
            new("Week 1", [BatchItem(1) with { Name = "Counting techniques class notes" }]),
            new("Week 2", [BatchItem(2) with { Name = "Probability class notes" },
                BatchItem(3) with { Name = "Labs 2" }, BatchItem(4) with { Name = "Lab 2" }, BatchItem(5)])
        ]);
        var batch = new CourseBatchDownload(client, [course], output.Path, "2026/09");
        await ConfirmSuggestionsAsync(batch);
        BatchDownloadSummary result = await batch.RunAsync([Cookie]);

        Equal(5, result.SavedCount);
        Equal(0, result.Failures.Count);
        Expect(!result.CanRetry, "A classification review must not be treated as a download failure.");
        BatchDownloadClassificationReview review = result.ClassificationReviews.Single();
        Equal("Tutorial 2.pdf", review.FileName);
        Equal(CourseMaterialReviewReason.ConflictingEvidence, review.Reason);
        Equal("CYS203 Probability and Statistics / Week 2 / Lab 2", review.Item);

        string[] entries = ["Lecture/Notes.pdf", "Lecture/Notes (2).pdf", "Lab/Notes.pdf", "Others/Tutorial 2.pdf", "Others/Course Syllabus.pdf"];
        using ZipArchive archive = ZipFile.OpenRead(result.ArchivePath!);
        Equal(entries.Length, archive.Entries.Count);
        for (int index = 0; index < entries.Length; index++)
        {
            string relative = course.Name + "/" + entries[index];
            Equal(relative, archive.Entries[index].FullName);
            using var reader = new StreamReader(archive.Entries[index].Open());
            Equal($"contents-{index + 1}", await reader.ReadToEndAsync());
            Equal($"contents-{index + 1}", await File.ReadAllTextAsync(Path.Combine(result.OutputDirectory, relative)));
        }
        AssertNoBatchPartials(output.Path);
    }

    private static MoodleCourseItem BatchItem(long id, string module = "resource") =>
        new(id, $"File {id}", module, new Uri($"https://l.xmu.edu.my/mod/{module}/view.php?id={id}"));

    private static long FileRequestId(HttpRequestMessage request)
    {
        Expect(request.Method == HttpMethod.Get || request.Method == HttpMethod.Head, "Unsupported file lookup method.");
        Equal("/mod/resource/view.php", request.RequestUri!.AbsolutePath);
        string query = request.RequestUri.Query;
        Expect(query.StartsWith("?id=", StringComparison.Ordinal) && query.EndsWith("&redirect=1", StringComparison.Ordinal), "Wrong Moodle file request.");
        return long.Parse(query.AsSpan(4, query.IndexOf('&') - 4), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long> CourseRequestId(HttpRequestMessage request, CancellationToken token)
    {
        Equal("/lib/ajax/service.php", request.RequestUri!.AbsolutePath);
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
        Equal("core_courseformat_get_state", body.RootElement[0].GetProperty("methodname").GetString());
        return body.RootElement[0].GetProperty("args").GetProperty("courseid").GetInt64();
    }

    private static HttpResponseMessage BatchWireDirectory(long course, long file, bool includeActivity = false)
    {
        var items = new List<object>
        {
            new { id = file, name = "Lecture 1", module = "resource", uservisible = true, url = $"/mod/resource/view.php?id={file}" }
        };
        long[] order = includeActivity ? [file, file + 1000] : [file];
        if (includeActivity)
            items.Add(new { id = file + 1000, name = "Activity", module = "assign", uservisible = true, url = $"/mod/assign/view.php?id={file + 1000}" });
        return Json(JsonSerializer.Serialize(new[] { new { error = false, data = new
        {
            course = new { id = course, sectionlist = new[] { 1 } },
            section = new[] { new { id = 1, title = "Week 1", cmlist = order } },
            cm = items
        } } }));
    }

    private static byte[] Bytes(string value) => System.Text.Encoding.UTF8.GetBytes(value);

    private static async Task<BatchDownloadPreview> ConfirmSuggestionsAsync(CourseBatchDownload batch)
    {
        BatchDownloadPreview preview = await batch.PrepareAsync([Cookie]);
        batch.Confirm(preview.Files.Select(file => new BatchDownloadSelection(file.Id, file.Assessment.Classification.Category)).ToArray());
        return preview;
    }

    private static HttpResponseMessage BatchAttachment(string name, byte[] bytes) => BatchAttachment(name, new ByteArrayContent(bytes));

    private static HttpResponseMessage BatchAttachment(string name, HttpContent content)
    {
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = name };
        return new(HttpStatusCode.OK) { Content = content };
    }

    private static void AssertNoBatchPartials(string path) =>
        Expect(!Directory.EnumerateFileSystemEntries(path, ".moodle-*", SearchOption.AllDirectories).Any(), "A batch left a staging file or directory.");

    private sealed class BatchTestProgress(Action<BatchDownloadProgress> report) : IProgress<BatchDownloadProgress>
    {
        public void Report(BatchDownloadProgress value) => report(value);
    }

    private sealed class BatchSlowContent(TaskCompletionSource started) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await stream.WriteAsync("partial data"u8.ToArray(), cancellationToken);
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class BatchTestFolder : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("moodle-batch-test-");

        internal string Path => _directory.FullName;

        public void Dispose() => _directory.Delete(recursive: true);
    }
}

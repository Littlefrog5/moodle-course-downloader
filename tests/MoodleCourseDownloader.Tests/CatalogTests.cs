using System.Net;
using System.Text;
using MoodleCourseDownloader.Core;

internal static partial class Program
{
    private const string CatalogBody = """
        [{"error":false,"data":{"course":{"id":101,"sectionlist":[1]},"section":[{"id":1,"title":"Week 1","cmlist":[11]}],
        "cm":[{"id":11,"name":"Lecture 1","module":"resource","uservisible":true,"url":"/mod/resource/view.php?id=11&sesskey=fixture-sensitive"}]}}]
        """;

    private static async Task CatalogReadCoalescing()
    {
        int calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var client = Client(async (_, request, token) =>
        {
            if (request.Method == HttpMethod.Get)
                return Html(CoursesPage);
            return Interlocked.Increment(ref calls) switch
            {
                1 => await FirstReply(token),
                2 => new(HttpStatusCode.ServiceUnavailable),
                _ => Json(CatalogBody.Replace("Lecture 1", "Tutorial 1", StringComparison.Ordinal))
            };
        });
        var cache = new CourseReviewCache(client, [Cookie]);

        async Task<HttpResponseMessage> FirstReply(CancellationToken token)
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            return Json(CatalogBody);
        }

        var background = cache.GetDirectoryAsync(101, deadline.Token);
        await started.Task.WaitAsync(deadline.Token);
        using var cancelledCaller = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var foreground = cache.GetDirectoryAsync(101, deadline.Token);
        var cancelled = cache.GetDirectoryAsync(101, cancelledCaller.Token);
        cancelledCaller.Cancel();
        try { await cancelled; throw new InvalidOperationException("A cancelled waiter returned a result."); }
        catch (OperationCanceledException) when (cancelledCaller.IsCancellationRequested) { }
        release.TrySetResult();
        Equal(ProbeStatus.Success, (await background).Status);
        Equal(ProbeStatus.Success, (await foreground).Status);
        Equal(1, calls);
        var saved = cache.FindDirectory(101);
        Equal(ProbeStatus.NetworkError, (await cache.GetDirectoryAsync(101, deadline.Token, revalidate: true)).Status);
        Expect(ReferenceEquals(saved, cache.FindDirectory(101)), "A recoverable error replaced the last good directory.");
        await cache.GetDirectoryAsync(101, deadline.Token);
        Equal(2, calls);
        await cache.GetDirectoryAsync(101, deadline.Token, revalidate: true);
        Equal("Tutorial 1", cache.FindDirectory(101)!.Single().Items.Single().Name);
        Equal(3, calls);
    }

    private static async Task CatalogStorageIsolation()
    {
        string root = Directory.CreateTempSubdirectory("moodle-catalog-store-test-").FullName;
        var account = new SavedMoodleAccount(Guid.NewGuid(), Guid.NewGuid(), "fixture-user");
        var revised = account with { Revision = Guid.NewGuid() };
        var other = account with { Id = Guid.NewGuid(), Username = "fixture-other" };
        string FirstPath(SavedMoodleAccount value) => Path.Combine(root, $"{value.Id:N}-{value.Revision:N}.dpapi");
        try
        {
            var online = Client((_, request, _) => Task.FromResult(request.Method switch
            {
                var method when method == HttpMethod.Head => FilePayload("fixture"u8.ToArray()),
                var method when method == HttpMethod.Get => Html(CoursesPage),
                _ => Json(CatalogBody)
            }));
            const string label = "2026/09 算法测试课程";
            BatchDownloadCourse[] courses = [new(101, label)];
            var memory = new CourseReviewCache(online, [Cookie]);
            var ready = await CourseBatchDownload.ForReview(online, courses).PrepareWithCacheAsync(memory);
            Equal(1, ready.Files.Count);
            var store = new CourseCatalogStore(root);
            Expect(store.Load(account) is null, "An empty store returned a snapshot.");
            var snapshot = memory.Capture([new(101, label)], new Dictionary<string, CourseMaterialCategory> { ["101:11"] = CourseMaterialCategory.Assignment });
            Equal("?id=11", snapshot.Catalogs.Single().Sections.Single().Items.Single().Url.Query);
            Expect(snapshot.Catalogs.Single().Assessments.Count > 0, "Assessment did not enter the snapshot.");
            Expect(store.Save(account, snapshot), "Could not save the isolated snapshot.");
            var bytes = File.ReadAllBytes(FirstPath(account));
            Expect(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes("101:11")) == -1, "Catalog key was stored in plaintext.");
            File.Copy(FirstPath(account), FirstPath(revised));
            File.Copy(FirstPath(account), FirstPath(other));
            Expect(store.Load(revised) is null && store.Load(other) is null, "Copying ciphertext across account versions bypassed isolation.");
            Expect(store.Save(other, new([new(101, "other account course")], [], new Dictionary<string, CourseMaterialCategory>())), "Second account did not save.");
            Equal("other account course", store.Load(other)!.Courses.Single().Name);

            var restored = store.Load(account) ?? throw new InvalidOperationException("Could not restore own snapshot.");
            Equal(CourseMaterialCategory.Assignment, restored.Overrides["101:11"]);
            var offline = Client((_, _, _) => throw new InvalidOperationException("Cache-only review attempted network access."));
            var reopened = new CourseReviewCache(offline, []);
            reopened.Restore(restored);
            var rows = await CourseBatchDownload.ForReview(offline, courses).PrepareCachedAsync(reopened);
            Equal(ready.Files.Single().Assessment, rows.Files.Single().Assessment);
            Equal(ready.Files.Single().FileName, rows.Files.Single().FileName);
            Equal(0, rows.ProvisionalFiles.Count);

            File.WriteAllBytes(FirstPath(account), [1, 2, 3, 4]);
            Expect(store.Load(account) is null, "A corrupt, unreadable snapshot must not block normal reads.");
            Equal("other account course", store.Load(other)!.Courses.Single().Name);
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(root)) File.Delete(file);
            Directory.Delete(root);
        }
    }
}

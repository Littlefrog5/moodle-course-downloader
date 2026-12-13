using System.Diagnostics;
using MoodleCourseDownloader.Core;

internal static partial class Program
{
    private sealed class SnapshotCount(Action<BatchDownloadPreview>? onReport = null) : IProgress<BatchDownloadPreview>
    {
        internal int Count;
        internal long Rows;
        public void Report(BatchDownloadPreview preview)
        {
            Count++;
            Rows += preview.Files.Count + preview.ProvisionalFiles.Count;
            onReport?.Invoke(preview);
        }
    }

    private static async Task SlowMetadataPreviewAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new MoodleClient(_ => new FakeHandler(async (request, ct) =>
        {
            var id = FileRequestId(request);
            if (id == 9) await gate.Task.WaitAsync(ct);
            return BatchAttachment($"File-{id}.pdf", Bytes("x"));
        }));
        var items = Enumerable.Range(1, 9).Select(i => BatchItem(i)).ToArray();
        var batch = CourseBatchDownload.ForReview(client, [new(101, "Slow", [new("Week", items)])]);
        var cache = new CourseReviewCache(client, [Cookie]);
        var partial = new SnapshotCount(p => { if (p.Files.Count == 8) ready.TrySetResult(); });
        var pending = batch.PrepareWithCacheAsync(cache, cancellationToken: stop.Token, partial: partial);
        await ready.Task.WaitAsync(stop.Token);
        Expect(!pending.IsCompleted, "blocked request must not complete");
        stop.Cancel();
        try { await pending; throw new Exception("cancellation ignored"); } catch (OperationCanceledException) { }
        gate.SetResult();
        Equal(9, (await batch.PrepareWithCacheAsync(cache)).Files.Count);
    }

    private static async Task<int> MeasurePerformanceAsync()
    {
        // In-memory HTTP fixture. Count request handlers, not TCP connections.
        foreach (int n in new[] { 12, 100, 500, 1000, 5000 })
        {
            int handlers = 0, requests = 0;
            var client = new MoodleClient(_ =>
            {
                Interlocked.Increment(ref handlers);
                return new FakeHandler((request, _) =>
                {
                    Interlocked.Increment(ref requests);
                    return Task.FromResult(BatchAttachment($"File-{FileRequestId(request)}.pdf", Bytes("x")));
                });
            });
            var items = Enumerable.Range(1, n).Select(i => BatchItem(i)).ToArray();
            var batch = CourseBatchDownload.ForReview(client, [new(101, "Perf", [new("Week 1", items)])]);
            var cache = new CourseReviewCache(client, [Cookie]);
            var partial = new SnapshotCount();
            var allocated = GC.GetTotalAllocatedBytes(true);
            var clock = Stopwatch.StartNew();
            var preview = await batch.PrepareWithCacheAsync(cache, partial: partial);
            clock.Stop();
            Equal(n, preview.Files.Count);
            Equal(n, preview.Files.Select(f => f.SelectionKey).Distinct().Count());
            Equal(n, requests);
            Console.WriteLine($"scan n={n} ms={clock.Elapsed.TotalMilliseconds:F2} allocatedMiB={(GC.GetTotalAllocatedBytes(true)-allocated)/1048576.0:F2} partial={partial.Count} rows={partial.Rows} requests={requests} handlers={handlers}");
        }
        string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "moodle-perf-fixture"));
        foreach (int n in new[] { 100, 10000, 50000, 100000 })
        {
            var records = Enumerable.Range(1, n).Select(i => new CourseLibraryFileRecord($"101:{i}", root,
                Path.Combine(root, $"{i}.pdf"), null, null)).ToArray();
            var library = new CourseLibraryState(CourseLibrarySnapshot.Empty with { Files = records });
            var frozen = library.Capture();
            var clock = Stopwatch.StartNew();
            for (int i = 0; i < 1000; i++)
            {
                var row = records[n - 1 - i % Math.Min(n, 1000)];
                Equal(row, frozen.FindFile(row.Key, root));
            }
            double lookup = clock.Elapsed.TotalMilliseconds;
            var observations = records.TakeLast(Math.Min(n, 500)).Select(r => r with { Version = new(StrongETag: "\"v2\"") }).ToArray();
            clock.Restart();
            Expect(library.RecordObservations(observations), "Observation batch rejected");
            clock.Stop();
            Equal(observations.Length, library.Capture().Files.Count(f => f.Version is not null));
            Console.WriteLine($"library n={n} lookup1000ms={lookup:F2} observe{observations.Length}ms={clock.Elapsed.TotalMilliseconds:F2}");
        }
        return 0;
    }
}

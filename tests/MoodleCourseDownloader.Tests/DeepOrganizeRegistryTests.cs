using System.Text;
using System.Text.Json;
using MoodleCourseDownloader.Core;

internal static partial class Program
{
    private static DeepOrganizeJob DeepTestJob(DeepOrganizeScope scope, DeepOrganizeManifest? manifest = null)
    {
        manifest ??= DeepTestManifest();
        return new DeepOrganizeJob(scope, 101, manifest, manifest.Items.Select((item, index) => (item, index)).ToDictionary(
            pair => pair.item.ItemId, pair => new DeepOrganizeSourceStamp(101, $"101:{pair.index + 1}", pair.index + 1, 1,
                pair.item.FileName, pair.item.ActivityTitle, pair.item.SectionName, null, null, null, null, null, default)));
    }

    private static Task DeepProgressFlow()
    {
        var job = DeepTestJob(new(Guid.NewGuid(), Guid.NewGuid(), true));
        var manifest = job.Manifest;
        var start = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        DeepOrganizeStatus Status(long seq, string phase, int count) => DeepOrganizeProtocol.ParseStatus(
            Encoding.UTF8.GetBytes(DeepTestStatus(manifest, seq, phase, count)), manifest);
        DeepOrganizeResult Result(long seq) => DeepOrganizeProtocol.ParseResult(Encoding.UTF8.GetBytes(DeepTestResult(manifest, seq)), manifest);
        var run = DeepOrganizeProgress.Advance(job, Status(1, "running", 1), null, start);
        Equal(DeepOrganizeTaskPhase.Running, run.Phase);
        Equal(false, DeepOrganizeProgress.IsStale(run, start.AddMinutes(5).AddSeconds(-1)));
        Equal(true, DeepOrganizeProgress.IsStale(run, start.AddMinutes(5)));
        Equal(run, DeepOrganizeProgress.Advance(run, Status(1, "running", 2), null, start.AddMinutes(6)));
        Equal(run, DeepOrganizeProgress.Advance(run, Status(2, "running", 0), null, start.AddMinutes(6)));
        Equal(run, DeepOrganizeProgress.Advance(run, Status(2, "submitted", 2), null, start));
        Equal(run, DeepOrganizeProgress.Advance(run, Status(2, "submitted", 2), Result(3), start));
        var review = DeepOrganizeProgress.Advance(run, Status(2, "submitted", 2), Result(2), start.AddMinutes(7));
        Equal(DeepOrganizeTaskPhase.Review, review.Phase);
        Equal(2L, review.LastSequence);
        Equal(review, DeepOrganizeProgress.Advance(review, Status(3, "failed", 2), null, start));
        Equal(review, DeepOrganizeProgress.AcceptImportedResult(review, Result(4), start));
        Equal(DeepOrganizeTaskPhase.Review, DeepOrganizeProgress.Advance(job, Status(2, "submitted", 2), Result(2), start).Phase);
        var cancelled = job with { Phase = DeepOrganizeTaskPhase.Cancelled };
        Equal(cancelled, DeepOrganizeProgress.Advance(cancelled, Status(2, "submitted", 2), Result(2), start));
        Equal(cancelled, DeepOrganizeProgress.AcceptImportedResult(cancelled, Result(2), start));
        Equal(DeepOrganizeTaskPhase.Review, DeepOrganizeProgress.AcceptImportedResult(job, Result(2), start).Phase);
        Equal(DeepOrganizeTaskPhase.Failed, DeepOrganizeProgress.Advance(job, Status(3, "failed", 0), null, start).Phase);
        return Task.CompletedTask;
    }

    private static Task DeepRegistryFlow()
    {
        using var temp = new DeepTestDirectory();
        var first = new DeepOrganizeRegistry(temp.Path);
        var second = new DeepOrganizeRegistry(temp.Path);
        var scope = new DeepOrganizeScope(Guid.NewGuid(), Guid.NewGuid(), true);
        var job = DeepTestJob(scope);
        Equal(DeepOrganizeCreateStatus.Ready, first.PreflightCreate(job));
        Equal(DeepOrganizeCreateStatus.Created, first.TryCreateWithStatus(job));
        Equal(false, second.TryCreate(DeepTestJob(scope)));
        Equal(1, second.ReadJobs(scope).Count);
        Equal(0, second.ReadJobs(scope with { AccountRevision = Guid.NewGuid() }).Count);
        Equal(0, second.ReadJobs(scope with { AccountId = Guid.NewGuid() }).Count);
        string manifestPath = Path.Combine(first.JobDirectory(job.Manifest.TaskId), "task.json");
        string originalManifest = File.ReadAllText(manifestPath);
        Equal(false, originalManifest.Contains(scope.AccountId.ToString("D"), StringComparison.Ordinal));
        Equal(false, originalManifest.Contains(job.Sources["item-a"].Key, StringComparison.Ordinal));
        File.WriteAllText(manifestPath, "{}");
        Equal(job.Manifest.TaskId, second.ReadJobs(scope).Single().Manifest.TaskId);
        var expected = second.ReadJobs(scope).Single();
        var status = DeepOrganizeProtocol.ParseStatus(Encoding.UTF8.GetBytes(DeepTestStatus(job.Manifest)), job.Manifest);
        var advanced = DeepOrganizeProgress.Advance(expected, status, null, DateTimeOffset.UtcNow);
        string ledger = Directory.GetFiles(Path.Combine(temp.Path, "private"), "*.dpapi").Single();
        using (File.Open(ledger, FileMode.Open, FileAccess.Read, FileShare.Read))
            Equal(false, second.TryUpdate(expected, advanced));
        Equal(DeepOrganizeTaskPhase.Pending, first.ReadJobs(scope).Single().Phase);
        Equal(true, second.TryUpdate(expected, advanced));
        Equal(false, first.TryUpdate(expected, advanced));
        Equal(DeepOrganizeTaskPhase.Running, first.ReadJobs(scope).Single().Phase);

        var other = DeepTestJob(scope);
        var failedJob = other with { CourseId = 102, Sources = other.Sources.ToDictionary(pair => pair.Key,
            pair => pair.Value with { CourseId = 102 }, StringComparer.Ordinal) };
        Equal(DeepOrganizeCreateStatus.Ready, second.PreflightCreate(failedJob));
        using (File.Open(ledger, FileMode.Open, FileAccess.Read, FileShare.Read))
            Equal(DeepOrganizeCreateStatus.Unavailable, second.TryCreateWithStatus(failedJob));
        Equal(false, Directory.Exists(second.JobDirectory(failedJob.Manifest.TaskId)));
        Equal(1, second.ReadJobs(scope).Count);

        var memoryJob = DeepTestJob(new(Guid.NewGuid(), Guid.NewGuid(), false));
        Equal(DeepOrganizeCreateStatus.Ready, first.PreflightCreate(memoryJob));
        string temporaryJobDirectory = first.JobDirectory(memoryJob.Manifest.TaskId);
        string temporaryAttachmentDirectory = Path.Combine(temporaryJobDirectory, "attachments");
        Directory.CreateDirectory(temporaryAttachmentDirectory);
        string stagedAttachment = Path.Combine(temporaryAttachmentDirectory, "item-a.pdf");
        File.WriteAllText(stagedAttachment, "staged attachment fixture");
        Equal(DeepOrganizeCreateStatus.TaskDirectoryExists, first.PreflightCreate(memoryJob));
        Equal(false, File.Exists(Path.Combine(temporaryJobDirectory, "task.json")));
        Equal(DeepOrganizeCreateStatus.Created, first.TryCreateStaged(memoryJob));
        Equal(1, first.ReadJobs(memoryJob.Scope).Count);
        Equal(0, second.ReadJobs(memoryJob.Scope).Count);
        string temporaryManifestPath = Path.Combine(temporaryJobDirectory, "task.json");
        var temporaryManifest = JsonSerializer.Deserialize<DeepOrganizeManifest>(File.ReadAllBytes(temporaryManifestPath), JsonSerializerOptions.Web);
        Equal(memoryJob.Manifest.TaskId, temporaryManifest?.TaskId);
        Equal(true, File.Exists(stagedAttachment));
        Guid abandoned = Guid.NewGuid();
        string unused = Directory.CreateDirectory(Path.Combine(first.JobDirectory(abandoned), "attachments")).FullName;
        string changed = Path.Combine(unused, "item-a.pdf"), owned = Path.Combine(unused, "item-b.pdf");
        File.WriteAllText(changed, "edit");
        File.WriteAllText(owned, "data");
        string expectedHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("data"u8));
        first.DiscardStagedAttachments(abandoned, [("attachments/item-a.pdf", expectedHash, 4),
            ("attachments/item-b.pdf", expectedHash, 4)], false, false);
        Equal(false, File.Exists(owned));
        Equal("edit", File.ReadAllText(changed));
        File.WriteAllText(ledger, "not a DPAPI file");
        Equal(false, first.TryReadJobs(scope, out _));
        Equal(false, first.TryCreate(DeepTestJob(scope)));
        Equal("not a DPAPI file", File.ReadAllText(ledger));

        using var jobCapacityTemp = new DeepTestDirectory();
        var jobCapacityRegistry = new DeepOrganizeRegistry(jobCapacityTemp.Path);
        var jobCapacityScope = new DeepOrganizeScope(Guid.NewGuid(), Guid.NewGuid(), true);
        Guid firstCapacityTask = Guid.Empty;
        for (int index = 0; index < 192; index++)
        {
            long courseId = index + 1;
            var capacityManifest = DeepTestManifest() with { TaskId = Guid.NewGuid() };
            var baseJob = DeepTestJob(jobCapacityScope, capacityManifest);
            var capacityJob = baseJob with
            {
                CourseId = courseId,
                Sources = baseJob.Sources.ToDictionary(pair => pair.Key, pair => pair.Value with { CourseId = courseId }, StringComparer.Ordinal)
            };
            if (index == 0) firstCapacityTask = capacityManifest.TaskId;
            Equal(DeepOrganizeCreateStatus.Created, jobCapacityRegistry.TryCreateWithStatus(capacityJob));
        }
        var overJobCapacity = DeepTestJob(jobCapacityScope, DeepTestManifest() with { TaskId = Guid.NewGuid() }) with
        {
            CourseId = 1000,
            Sources = DeepTestJob(jobCapacityScope).Sources.ToDictionary(pair => pair.Key,
                pair => pair.Value with { CourseId = 1000 }, StringComparer.Ordinal)
        };
        Equal(DeepOrganizeCreateStatus.JobCapacity, jobCapacityRegistry.PreflightCreate(overJobCapacity));
        Equal(DeepOrganizeCreateStatus.JobCapacity, jobCapacityRegistry.TryCreateWithStatus(overJobCapacity));
        Equal(192, jobCapacityRegistry.ReadJobs(jobCapacityScope).Count);
        Equal(true, File.Exists(Path.Combine(jobCapacityRegistry.JobDirectory(firstCapacityTask), "task.json")));
        Equal(false, Directory.Exists(jobCapacityRegistry.JobDirectory(overJobCapacity.Manifest.TaskId)));

        using var byteCapacityTemp = new DeepTestDirectory();
        var byteCapacityRegistry = new DeepOrganizeRegistry(byteCapacityTemp.Path);
        var byteCapacityScope = new DeepOrganizeScope(Guid.NewGuid(), Guid.NewGuid(), true);
        var oversizedManifest = DeepTestManifest() with
        {
            TaskId = Guid.NewGuid(),
            CourseName = new string('x', 8 * 1024 * 1024)
        };
        var overByteCapacity = DeepTestJob(byteCapacityScope, oversizedManifest);
        Equal(DeepOrganizeCreateStatus.LedgerCapacity, byteCapacityRegistry.PreflightCreate(overByteCapacity));
        Equal(DeepOrganizeCreateStatus.LedgerCapacity, byteCapacityRegistry.TryCreateWithStatus(overByteCapacity));
        Equal(0, byteCapacityRegistry.ReadJobs(byteCapacityScope).Count);
        Equal(false, Directory.Exists(byteCapacityRegistry.JobDirectory(oversizedManifest.TaskId)));
        return Task.CompletedTask;
    }

    private static Task DeepMarkLedgerFlow()
    {
        using var temp = new DeepTestDirectory();
        var first = new DeepOrganizeRegistry(temp.Path);
        var reopened = new DeepOrganizeRegistry(temp.Path);
        var scope = new DeepOrganizeScope(Guid.NewGuid(), Guid.NewGuid(), true);
        var file = DeepSampleFile();
        var folder = file with { FolderMember = new(new("https://example.invalid/a"), file.FileName, ["Part A"]) };
        var zip = file with { ZipMember = new("Fixture.zip", "Part A/资料 A.pdf", "资料 A.pdf", 8, new string('A', 64)) };
        static string Sig(BatchDownloadPreviewItem item) => DeepOrganizeSources.MarkSignature(item);
        Equal(Sig(file), Sig(file with { Id = 42 }));
        Equal(false, Sig(file) == Sig(file with { ActivityRevision = 2 }));
        Equal(false, Sig(file) == Sig(file with { FileName = "Replacement.pdf" }));
        Equal(false, Sig(folder) == Sig(folder with { FolderMember = folder.FolderMember! with { Url = new("https://example.invalid/b") } }));
        Equal(false, Sig(zip) == Sig(zip with { ZipMember = zip.ZipMember! with { Sha256 = new string('B', 64) } }));
        var mark = new DeepOrganizeMark(file.SelectionKey, Sig(file), "private note fixture");
        var second = new DeepOrganizeMark("102:21", Sig(file with { CourseId = 102, SelectionKey = "102:21" }), "");
        Equal(true, first.TryWriteMark(scope, mark.Key, mark, out _));
        Equal(true, reopened.TryWriteMark(scope, second.Key, second, out _));
        Equal(true, first.TryReadMarks(scope, out var saved) && saved.ToHashSet().SetEquals([mark, second]));
        Equal(true, reopened.TryReadMarks(scope with { AccountRevision = Guid.NewGuid() }, out var otherRevision) && otherRevision.Length == 0);
        Equal(true, reopened.TryReadMarks(scope with { AccountId = Guid.NewGuid() }, out var otherAccount) && otherAccount.Length == 0);
        Equal(false, first.TryWriteMark(scope with { Persistent = false }, mark.Key, mark, out _));
        Equal(false, first.TryWriteMark(scope, mark.Key, mark with { SourceSignature = "invalid" }, out _));

        string ledger = Directory.GetFiles(Path.Combine(temp.Path, "private"), "marks-*.dpapi").Single();
        byte[] original = File.ReadAllBytes(ledger);
        Equal(false, Encoding.UTF8.GetString(original).Contains(mark.Note, StringComparison.Ordinal));
        using (File.Open(ledger, FileMode.Open, FileAccess.Read, FileShare.Read))
            Equal(false, reopened.TryWriteMark(scope, mark.Key, null, out _));
        Equal(true, File.ReadAllBytes(ledger).SequenceEqual(original));
        Equal(true, reopened.TryWriteMark(scope, mark.Key, null, out var remaining) && remaining.SequenceEqual([second]));
        File.WriteAllText(ledger, "invalid marks file");
        Equal(false, reopened.TryReadMarks(scope, out _));
        Equal(false, reopened.TryWriteMark(scope, mark.Key, mark, out _));
        Equal("invalid marks file", File.ReadAllText(ledger));
        return Task.CompletedTask;
    }
}

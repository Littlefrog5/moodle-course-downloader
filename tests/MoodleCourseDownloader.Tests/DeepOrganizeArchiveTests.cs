using System.Text;
using MoodleCourseDownloader.Core;

internal static partial class Program
{
    private static DeepOrganizeJob DeepWithCourse(DeepOrganizeJob job, long courseId) => job with
    {
        CourseId = courseId,
        Sources = job.Sources.ToDictionary(pair => pair.Key,
            pair => pair.Value with { CourseId = courseId }, StringComparer.Ordinal)
    };

    private static DeepOrganizeJob DeepFinishedJob(DeepOrganizeJob job, DeepOrganizeTaskPhase phase,
        DeepOrganizeApplyIntent? intent = null)
    {
        DeepOrganizeResult? result = phase is DeepOrganizeTaskPhase.Applied or DeepOrganizeTaskPhase.Closed
            ? DeepOrganizeProtocol.ParseResult(Encoding.UTF8.GetBytes(DeepTestResult(job.Manifest)), job.Manifest)
            : null;
        return job with
        {
            JournalVersion = job.JournalVersion + 1,
            Phase = phase,
            Result = result,
            ApplyIntent = intent,
            AppliedItemIds = phase == DeepOrganizeTaskPhase.Applied ? ["item-a"] : []
        };
    }

    private static Task DeepArchiveFlow()
    {
        using var temp = new DeepTestDirectory();
        var registry = new DeepOrganizeRegistry(temp.Path);
        var reopened = new DeepOrganizeRegistry(temp.Path);
        var scope = new DeepOrganizeScope(Guid.NewGuid(), Guid.NewGuid(), true);

        long courseId = 500;
        foreach (DeepOrganizeTaskPhase phase in new[]
            { DeepOrganizeTaskPhase.Pending, DeepOrganizeTaskPhase.Running, DeepOrganizeTaskPhase.Review, DeepOrganizeTaskPhase.Failed })
        {
            var created = DeepWithCourse(DeepTestJob(scope, DeepTestManifest() with { TaskId = Guid.NewGuid() }), courseId++);
            Equal(DeepOrganizeCreateStatus.Created, registry.TryCreateWithStatus(created));
            var job = created with
            {
                JournalVersion = created.JournalVersion + (phase == DeepOrganizeTaskPhase.Pending ? 0 : 1),
                Phase = phase
            };
            if (phase == DeepOrganizeTaskPhase.Review)
                job = job with { Result = DeepOrganizeProtocol.ParseResult(Encoding.UTF8.GetBytes(DeepTestResult(job.Manifest)), job.Manifest) };
            if (phase != DeepOrganizeTaskPhase.Pending)
                Equal(true, registry.TryUpdate(created, job));
            Equal(false, registry.TryArchive(scope, job.Manifest.TaskId, job.JournalVersion));
        }

        var uncertain = DeepWithCourse(DeepTestJob(scope, DeepTestManifest() with { TaskId = Guid.NewGuid() }), courseId);
        Equal(DeepOrganizeCreateStatus.Created, registry.TryCreateWithStatus(uncertain));
        var uncertainFinished = DeepFinishedJob(uncertain, DeepOrganizeTaskPhase.Applied,
            new DeepOrganizeApplyIntent(Guid.NewGuid(), ["item-a"]));
        Equal(true, registry.TryUpdate(uncertain, uncertainFinished));
        Equal(false, registry.TryArchive(scope, uncertainFinished.Manifest.TaskId, uncertainFinished.JournalVersion));

        foreach (DeepOrganizeTaskPhase phase in new[]
            { DeepOrganizeTaskPhase.Applied, DeepOrganizeTaskPhase.Closed, DeepOrganizeTaskPhase.Cancelled })
        {
            var job = DeepTestJob(scope, DeepTestManifest() with { TaskId = Guid.NewGuid() });
            Equal(DeepOrganizeCreateStatus.Created, registry.TryCreateWithStatus(job));
            string attachmentDirectory = Path.Combine(registry.JobDirectory(job.Manifest.TaskId), "attachments");
            Directory.CreateDirectory(attachmentDirectory);
            string attachment = Path.Combine(attachmentDirectory, "retained fixture.pdf");
            File.WriteAllText(attachment, "attachment retained through archive");

            DeepOrganizeJob finished = DeepFinishedJob(job, phase);
            Equal(true, registry.TryUpdate(job, finished));
            Equal(false, registry.TryArchive(scope with { AccountRevision = Guid.NewGuid() }, job.Manifest.TaskId, finished.JournalVersion));
            Equal(true, registry.TryArchive(scope, job.Manifest.TaskId, finished.JournalVersion));
            Equal(false, reopened.TryUpdate(finished, finished with { JournalVersion = finished.JournalVersion + 1 }));
            Equal(true, reopened.TryReadJobs(scope, out var active) && active.All(item => item.Manifest.TaskId != job.Manifest.TaskId));
            Equal(true, reopened.TryReadArchivedJobs(scope, out var archivedJobs));
            DeepOrganizeJob archived = archivedJobs.Single(item => item.Manifest.TaskId == job.Manifest.TaskId);
            Equal(phase, archived.Phase);
            Equal(finished.JournalVersion, archived.JournalVersion);
            Equal(finished.Manifest.TaskId, archived.Manifest.TaskId);
            Equal(true, File.Exists(attachment));
            string archivePath = Path.Combine(temp.Path, "private", $"archive-{scope.AccountId:N}-{scope.AccountRevision:N}",
                $"{job.Manifest.TaskId:N}.dpapi");
            Equal(false, Encoding.UTF8.GetString(File.ReadAllBytes(archivePath))
                .Contains(job.Sources["item-a"].Key, StringComparison.Ordinal));
            Equal(true, reopened.TryReadArchivedJobs(scope with { AccountRevision = Guid.NewGuid() }, out var otherRevision) && otherRevision.Count == 0);
            Equal(true, reopened.TryReadArchivedJobs(scope with { AccountId = Guid.NewGuid() }, out var otherAccount) && otherAccount.Count == 0);
            Equal(DeepOrganizeCreateStatus.TaskDirectoryExists,
                reopened.TryCreateWithStatus(DeepTestJob(scope, DeepTestManifest() with { TaskId = job.Manifest.TaskId })));

            Equal(true, reopened.TryRestore(scope, job.Manifest.TaskId, archived.JournalVersion));
            Equal(true, reopened.TryReadArchivedJobs(scope, out archivedJobs) && archivedJobs.All(item => item.Manifest.TaskId != job.Manifest.TaskId));
            DeepOrganizeJob restored = reopened.ReadJobs(scope).Single(item => item.Manifest.TaskId == job.Manifest.TaskId);
            Equal(phase, restored.Phase);
            Equal(archived.JournalVersion, restored.JournalVersion);
            Equal(true, File.Exists(attachment));
            Equal(false, reopened.TryRestore(scope, job.Manifest.TaskId, archived.JournalVersion));
            Equal(true, reopened.TryArchive(scope, job.Manifest.TaskId, archived.JournalVersion));
            Equal(true, reopened.TryReadArchivedJobs(scope, out archivedJobs) && archivedJobs.Any(item => item.Manifest.TaskId == job.Manifest.TaskId));
            Equal(true, reopened.TryRestore(scope, job.Manifest.TaskId, archived.JournalVersion));
        }

        var temporaryScope = new DeepOrganizeScope(Guid.NewGuid(), Guid.NewGuid(), false);
        var temporaryJob = DeepTestJob(temporaryScope);
        Equal(DeepOrganizeCreateStatus.Created, registry.TryCreateWithStatus(temporaryJob));
        Equal(false, registry.TryArchive(temporaryScope, temporaryJob.Manifest.TaskId, temporaryJob.JournalVersion));
        Equal(true, registry.TryReadArchivedJobs(temporaryScope, out var temporaryArchived) && temporaryArchived.Count == 0);

        return Task.CompletedTask;
    }

    private static Task DeepArchiveFailureRecovery()
    {
        using var temp = new DeepTestDirectory();
        var registry = new DeepOrganizeRegistry(temp.Path);
        var reopened = new DeepOrganizeRegistry(temp.Path);
        var scope = new DeepOrganizeScope(Guid.NewGuid(), Guid.NewGuid(), true);
        var job = DeepTestJob(scope);
        Equal(DeepOrganizeCreateStatus.Created, registry.TryCreateWithStatus(job));
        var finished = DeepFinishedJob(job, DeepOrganizeTaskPhase.Cancelled);
        Equal(true, registry.TryUpdate(job, finished));

        string ledgerPath = Directory.GetFiles(Path.Combine(temp.Path, "private"), $"jobs-{scope.AccountId:N}-{scope.AccountRevision:N}.dpapi").Single();
        using (File.Open(ledgerPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Equal(false, registry.TryArchive(scope, job.Manifest.TaskId, finished.JournalVersion));
            Equal(true, reopened.TryReadJobs(scope, out var active) && active.Single().Manifest.TaskId == job.Manifest.TaskId);
            Equal(true, reopened.TryReadArchivedJobs(scope, out var archived) && archived.Count == 0);
        }

        Equal(true, registry.TryArchive(scope, job.Manifest.TaskId, finished.JournalVersion));
        Equal(true, reopened.TryReadArchivedJobs(scope, out var saved) && saved.Single().Manifest.TaskId == job.Manifest.TaskId);
        string archivePath = Path.Combine(temp.Path, "private", $"archive-{scope.AccountId:N}-{scope.AccountRevision:N}",
            $"{job.Manifest.TaskId:N}.dpapi");
        byte[] archiveCopy = File.ReadAllBytes(archivePath);
        Equal(true, registry.TryRestore(scope, job.Manifest.TaskId, finished.JournalVersion));
        File.WriteAllBytes(archivePath, archiveCopy);
        Equal(true, reopened.TryReadArchivedJobs(scope, out saved) && saved.Count == 0);
        Equal(true, registry.TryArchive(scope, job.Manifest.TaskId, finished.JournalVersion));
        Equal(true, reopened.TryReadArchivedJobs(scope, out saved) && saved.Single().Manifest.TaskId == job.Manifest.TaskId);
        using (File.Open(ledgerPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Equal(false, registry.TryRestore(scope, job.Manifest.TaskId, finished.JournalVersion));
            Equal(true, reopened.TryReadArchivedJobs(scope, out saved) && saved.Single().Manifest.TaskId == job.Manifest.TaskId);
            Equal(true, reopened.TryReadJobs(scope, out var active) && active.All(item => item.Manifest.TaskId != job.Manifest.TaskId));
        }

        Equal(true, registry.TryRestore(scope, job.Manifest.TaskId, finished.JournalVersion));
        Equal(true, reopened.ReadJobs(scope).Any(item => item.Manifest.TaskId == job.Manifest.TaskId));
        Equal(false, reopened.TryReadArchivedJobs(scope, out saved) && saved.Any(item => item.Manifest.TaskId == job.Manifest.TaskId));
        return Task.CompletedTask;
    }

    private static Task DeepArchiveCapacityFlow()
    {
        using var jobTemp = new DeepTestDirectory();
        var jobRegistry = new DeepOrganizeRegistry(jobTemp.Path);
        var jobScope = new DeepOrganizeScope(Guid.NewGuid(), Guid.NewGuid(), true);
        DeepOrganizeJob first = DeepTestJob(jobScope, DeepTestManifest() with { TaskId = Guid.NewGuid() });
        Guid firstId = first.Manifest.TaskId;
        for (int index = 0; index < 192; index++)
        {
            long courseId = index + 1;
            var manifest = index == 0 ? first.Manifest : DeepTestManifest() with { TaskId = Guid.NewGuid() };
            var baseJob = DeepTestJob(jobScope, manifest);
            var job = baseJob with
            {
                CourseId = courseId,
                Sources = baseJob.Sources.ToDictionary(pair => pair.Key,
                    pair => pair.Value with { CourseId = courseId }, StringComparer.Ordinal)
            };
            Equal(DeepOrganizeCreateStatus.Created, jobRegistry.TryCreateWithStatus(job));
            if (index == 0)
            {
                var cancelled = DeepFinishedJob(job, DeepOrganizeTaskPhase.Cancelled);
                Equal(true, jobRegistry.TryUpdate(job, cancelled));
                first = cancelled;
            }
        }
        Equal(192, jobRegistry.ReadJobs(jobScope).Count);
        Equal(true, jobRegistry.TryArchive(jobScope, firstId, first.JournalVersion));
        Equal(191, jobRegistry.ReadJobs(jobScope).Count);
        var replacement = DeepTestJob(jobScope, DeepTestManifest() with { TaskId = Guid.NewGuid() }) with
        {
            CourseId = 1000,
            Sources = first.Sources.ToDictionary(pair => pair.Key,
                pair => pair.Value with { CourseId = 1000 }, StringComparer.Ordinal)
        };
        Equal(DeepOrganizeCreateStatus.Created, jobRegistry.TryCreateWithStatus(replacement));
        Equal(192, jobRegistry.ReadJobs(jobScope).Count);
        Equal(false, jobRegistry.TryRestore(jobScope, firstId, first.JournalVersion));
        var replacementCancelled = DeepFinishedJob(replacement, DeepOrganizeTaskPhase.Cancelled);
        Equal(true, jobRegistry.TryUpdate(replacement, replacementCancelled));
        Equal(true, jobRegistry.TryArchive(jobScope, replacement.Manifest.TaskId, replacementCancelled.JournalVersion));
        Equal(true, jobRegistry.TryRestore(jobScope, firstId, first.JournalVersion));
        Equal(true, jobRegistry.ReadJobs(jobScope).Any(item => item.Manifest.TaskId == firstId));

        using var byteTemp = new DeepTestDirectory();
        var byteRegistry = new DeepOrganizeRegistry(byteTemp.Path);
        var byteScope = new DeepOrganizeScope(Guid.NewGuid(), Guid.NewGuid(), true);
        var largeManifest = DeepTestManifest() with { TaskId = Guid.NewGuid(), CourseName = new string('x', 7_500_000) };
        var large = DeepTestJob(byteScope, largeManifest);
        Equal(DeepOrganizeCreateStatus.Created, byteRegistry.TryCreateWithStatus(large));
        var largeCancelled = DeepFinishedJob(large, DeepOrganizeTaskPhase.Cancelled);
        Equal(true, byteRegistry.TryUpdate(large, largeCancelled));
        var secondManifest = DeepTestManifest() with { TaskId = Guid.NewGuid(), CourseName = new string('y', 1_000_000) };
        var second = DeepTestJob(byteScope, secondManifest) with
        {
            CourseId = 102,
            Sources = large.Sources.ToDictionary(pair => pair.Key,
                pair => pair.Value with { CourseId = 102 }, StringComparer.Ordinal)
        };
        Equal(DeepOrganizeCreateStatus.LedgerCapacity, byteRegistry.PreflightCreate(second));
        Equal(true, byteRegistry.TryArchive(byteScope, large.Manifest.TaskId, largeCancelled.JournalVersion));
        Equal(DeepOrganizeCreateStatus.Created, byteRegistry.TryCreateWithStatus(second));
        Equal(1, byteRegistry.ReadJobs(byteScope).Count);
        Equal(true, byteRegistry.TryReadArchivedJobs(byteScope, out var archived));
        Equal(large.Manifest.TaskId, archived.Single().Manifest.TaskId);
        Equal(true, byteRegistry.TryReadArchiveIndex(byteScope, out var indexRows));
        Equal(large.Manifest.TaskId, indexRows.Single().TaskId);
        Equal(160, indexRows.Single().Course.Length);
        Equal(false, byteRegistry.TryRestore(byteScope, large.Manifest.TaskId, largeCancelled.JournalVersion));
        Equal(true, byteRegistry.TryReadArchiveIndex(byteScope, out indexRows) && indexRows.Count == 1);
        return Task.CompletedTask;
    }
}

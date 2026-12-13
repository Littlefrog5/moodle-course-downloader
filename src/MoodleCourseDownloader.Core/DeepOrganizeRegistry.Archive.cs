using System.Text.Json;

namespace MoodleCourseDownloader.Core;

public sealed record DeepArchiveEntry(Guid TaskId, DateTimeOffset CreatedAt, string Course, int Count,
    DeepOrganizeTaskPhase Phase, long JournalVersion);

public sealed partial class DeepOrganizeRegistry
{
    private const int ArchiveFileVersion = 1;

    private sealed record ArchiveFile(int Version, string Site, DeepOrganizeScope Scope, DeepOrganizeJob Job);

    private string ArchiveDirectory(DeepOrganizeScope scope) =>
        Path.Combine(PrivateDirectory, $"archive-{scope.AccountId:N}-{scope.AccountRevision:N}");

    private string ArchivePath(DeepOrganizeScope scope, Guid taskId) =>
        Path.Combine(ArchiveDirectory(scope), $"{taskId:N}.dpapi");

    /// <summary>Reads archived tasks for the exact persistent account revision.</summary>
    public bool TryReadArchivedJobs(DeepOrganizeScope scope, out IReadOnlyList<DeepOrganizeJob> jobs) =>
        TryReadArchive(scope, static job => job, out jobs, CancellationToken.None);

    // Keep only short labels, not every result, source and attachment record, while browsing history.
    public bool TryReadArchiveIndex(DeepOrganizeScope scope, out IReadOnlyList<DeepArchiveEntry> entries, CancellationToken token = default) =>
        TryReadArchive(scope, static job => new DeepArchiveEntry(job.Manifest.TaskId, job.CreatedAt,
            job.Manifest.CourseName is { Length: > 160 } name ? name[..159] + "…" : job.Manifest.CourseName,
            job.Manifest.Items.Length, job.Phase, job.JournalVersion), out entries, token);

    private bool TryReadArchive<T>(DeepOrganizeScope scope, Func<DeepOrganizeJob, T> project, out IReadOnlyList<T> jobs,
        CancellationToken token)
    {
        jobs = [];
        if (!scope.Valid) return false;
        try
        {
            if (!scope.Persistent) return true;

            CourseLibraryFileSystem.CheckDirectory(PrivateDirectory, create: false);
            if (!CourseLibraryFileSystem.Exists(PrivateDirectory)) return true;
            string lockPath = Path.Combine(PrivateDirectory, ScopeFile(scope) + ".lock");
            if (!CourseLibraryFileSystem.Exists(lockPath)) return true;
            CourseLibraryFileSystem.EnsureRegularFile(lockPath);
            using var held = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            string directory = ArchiveDirectory(scope);
            if (!CourseLibraryFileSystem.Exists(directory)) return true;
            CourseLibraryFileSystem.CheckDirectory(directory, create: false);
            // A durable active entry wins if power was lost between the two atomic commits.
            var activeIds = Load(scope).Select(job => job.Manifest.TaskId).ToHashSet();
            var entries = new List<(DateTimeOffset Created, Guid Id, T Entry)>();
            foreach (string path in Directory.EnumerateFiles(directory, "*.dpapi", SearchOption.TopDirectoryOnly))
            {
                token.ThrowIfCancellationRequested();
                var job = ReadArchiveFile(path, scope);
                if (!activeIds.Contains(job.Manifest.TaskId)) entries.Add((job.CreatedAt, job.Manifest.TaskId, project(job)));
            }
            jobs = Array.AsReadOnly(entries.OrderBy(row => row.Created).ThenBy(row => row.Id).Select(row => row.Entry).ToArray());
            return true;
        }
        catch (Exception error) when (IsArchiveError(error)) { return false; }
    }

    /// <summary>Moves a completed, certain task out of the bounded active ledger.</summary>
    public bool TryArchive(DeepOrganizeScope scope, Guid taskId, long journalVersion) =>
        MutateArchive(scope, taskId, journalVersion, archive: true);

    /// <summary>Restores a task only when both its archive identity and active capacity are valid.</summary>
    public bool TryRestore(DeepOrganizeScope scope, Guid taskId, long journalVersion) =>
        MutateArchive(scope, taskId, journalVersion, archive: false);

    private bool MutateArchive(DeepOrganizeScope scope, Guid taskId, long journalVersion, bool archive)
    {
        if (!scope.Valid || !scope.Persistent || taskId == Guid.Empty || journalVersion < 1) return false;
        try
        {
            CourseLibraryFileSystem.CheckDirectory(PrivateDirectory, create: true);
            string lockPath = Path.Combine(PrivateDirectory, ScopeFile(scope) + ".lock");
            if (CourseLibraryFileSystem.Exists(lockPath)) CourseLibraryFileSystem.EnsureRegularFile(lockPath);
            using var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);

            DeepOrganizeJob[] active = Load(scope);
            string archivePath = ArchivePath(scope, taskId);
            if (archive)
            {
                int index = Array.FindIndex(active, job => job.Manifest.TaskId == taskId && job.JournalVersion == journalVersion);
                if (index < 0)
                {
                    if (active.Any(job => job.Manifest.TaskId == taskId) || !ArchiveExists(scope, taskId)) return false;
                    DeepOrganizeJob alreadyArchived = ReadArchiveFile(archivePath, scope);
                    return alreadyArchived.Manifest.TaskId == taskId && alreadyArchived.JournalVersion == journalVersion && Archivable(alreadyArchived);
                }
                if (!Archivable(active[index])) return false;

                DeepOrganizeJob job = active[index];
                if (ArchiveExists(scope, taskId))
                {
                    if (!SameJob(ReadArchiveFile(archivePath, scope), job)) return false;
                }
                else
                {
                    byte[] archiveBytes = ProtectArchive(scope, job);
                    string directory = ArchiveDirectory(scope);
                    CourseLibraryFileSystem.CheckDirectory(directory, create: true);
                    WriteAtomic(archivePath, archiveBytes, replace: false);
                }

                var remaining = active.Where((_, itemIndex) => itemIndex != index).ToArray();
                if (TryWriteJobs(scope, remaining)) return true;

                // Preserve the active source when its removal did not commit. If the result is
                // ambiguous, keep both durable copies; archive reads suppress the duplicate.
                if (ArchiveMatches(archivePath, scope, job))
                {
                    try
                    {
                        if (Load(scope).Any(existing => existing.Manifest.TaskId == taskId))
                            TryDeleteArchiveFile(archivePath, scope, job);
                    }
                    catch (Exception error) when (IsArchiveError(error)) { }
                }
                return false;
            }

            if (!ArchiveExists(scope, taskId)) return false;
            DeepOrganizeJob archived = ReadArchiveFile(archivePath, scope);
            if (archived.Manifest.TaskId != taskId || archived.JournalVersion != journalVersion || !Archivable(archived))
                return false;

            int alreadyRestored = Array.FindIndex(active, existing => existing.Manifest.TaskId == taskId);
            if (alreadyRestored >= 0)
                return SameJob(active[alreadyRestored], archived) && TryDeleteArchiveFile(archivePath, scope, archived);
            if (active.Length >= MaxJobs) return false;

            DeepOrganizeJob[] updated = [.. active, archived];
            if (!TryWriteJobs(scope, updated)) return false;

            // The active ledger is now authoritative. A leftover archive file is hidden by reads
            // and blocks duplicate creation until cleanup succeeds on a later restore attempt.
            TryDeleteArchiveFile(archivePath, scope, archived);
            return true;
        }
        catch (Exception error) when (IsArchiveError(error)) { return false; }
    }

    private bool TryWriteJobs(DeepOrganizeScope scope, DeepOrganizeJob[] jobs)
    {
        try
        {
            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(
                new Ledger(1, MoodleClient.Origin.AbsoluteUri, scope, jobs), DeepOrganizeProtocol.Json);
            if (plain.Length > MaxLedgerBytes) return false;
            byte[] encrypted = Dpapi.Protect(plain);
            if (encrypted.Length > MaxLedgerBytes) return false;
            WriteAtomic(LedgerPath(scope), encrypted, replace: true);
            return true;
        }
        catch (Exception error) when (IsLedgerError(error)) { return false; }
    }

    private static bool Archivable(DeepOrganizeJob job) => job.ApplyIntent is null &&
        job.Phase is DeepOrganizeTaskPhase.Applied or DeepOrganizeTaskPhase.Closed or DeepOrganizeTaskPhase.Cancelled;

    private bool ArchiveExists(DeepOrganizeScope scope, Guid taskId)
    {
        string directory = ArchiveDirectory(scope);
        CourseLibraryFileSystem.CheckDirectory(directory, create: false);
        string path = ArchivePath(scope, taskId);
        if (!CourseLibraryFileSystem.Exists(path)) return false;
        CourseLibraryFileSystem.EnsureRegularFile(path);
        return true;
    }

    private static byte[] ProtectArchive(DeepOrganizeScope scope, DeepOrganizeJob job)
    {
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(
            new ArchiveFile(ArchiveFileVersion, MoodleClient.Origin.AbsoluteUri, scope, job), DeepOrganizeProtocol.Json);
        if (plain.Length > MaxLedgerBytes) throw new InvalidDataException();
        byte[] encrypted = Dpapi.Protect(plain);
        if (encrypted.Length is <= 0 or > MaxLedgerBytes) throw new InvalidDataException();
        return encrypted;
    }

    private static DeepOrganizeJob ReadArchiveFile(string path, DeepOrganizeScope scope)
    {
        CourseLibraryFileSystem.EnsureRegularFile(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length is <= 0 or > MaxLedgerBytes) throw new InvalidDataException();
        var encrypted = new byte[(int)stream.Length];
        stream.ReadExactly(encrypted);
        byte[] plain = Dpapi.Unprotect(encrypted);
        if (plain.Length is <= 0 or > MaxLedgerBytes) throw new InvalidDataException();
        ArchiveFile? record = JsonSerializer.Deserialize<ArchiveFile>(plain, DeepOrganizeProtocol.Json);
        if (record is not { Version: ArchiveFileVersion, Job: { } job } || record.Scope != scope ||
            record.Site != MoodleClient.Origin.AbsoluteUri || !Valid(job, scope) || !Archivable(job) ||
            !string.Equals(Path.GetFileName(path), $"{job.Manifest.TaskId:N}.dpapi", StringComparison.Ordinal))
            throw new InvalidDataException();
        return job;
    }

    private static bool ArchiveMatches(string path, DeepOrganizeScope scope, DeepOrganizeJob expected)
    {
        try { return SameJob(ReadArchiveFile(path, scope), expected); }
        catch (Exception error) when (IsArchiveError(error)) { return false; }
    }

    private static bool SameJob(DeepOrganizeJob left, DeepOrganizeJob right) =>
        JsonSerializer.SerializeToUtf8Bytes(left, DeepOrganizeProtocol.Json)
            .AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(right, DeepOrganizeProtocol.Json));

    private static bool TryDeleteArchiveFile(string path, DeepOrganizeScope scope, DeepOrganizeJob expected)
    {
        try
        {
            string directory = Path.GetDirectoryName(path)!;
            CourseLibraryFileSystem.CheckDirectory(directory, create: false);
            if (!ArchiveMatches(path, scope, expected)) return false;
            CourseLibraryFileSystem.EnsureRegularFile(path);
            File.Delete(path);
            return !CourseLibraryFileSystem.Exists(path);
        }
        catch (Exception error) when (IsArchiveError(error)) { return false; }
    }

    private static bool IsArchiveError(Exception error) => IsLedgerError(error) || error is System.Security.SecurityException;
}

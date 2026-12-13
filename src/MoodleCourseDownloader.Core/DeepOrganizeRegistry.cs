using System.Security.Cryptography;
using System.Text.Json;

namespace MoodleCourseDownloader.Core;

public readonly record struct DeepOrganizeScope(Guid AccountId, Guid AccountRevision, bool Persistent)
{
    internal bool Valid => AccountId != Guid.Empty && AccountRevision != Guid.Empty;
}

public enum DeepOrganizeTaskPhase { Pending, Running, Review, Applied, Closed, Failed, Cancelled }
public enum DeepOrganizeCreateStatus
{
    Ready,
    Created,
    JobCapacity,
    LedgerCapacity,
    CourseAlreadyOpen,
    TaskDirectoryExists,
    Invalid,
    Unavailable
}
public sealed record DeepOrganizeApplyIntent(Guid Id, string[] ItemIds);

public sealed record DeepOrganizeJob(DeepOrganizeScope Scope, long CourseId, DeepOrganizeManifest Manifest,
    Dictionary<string, DeepOrganizeSourceStamp> Sources)
{
    public DeepOrganizeTaskPhase Phase { get; init; }
    public long JournalVersion { get; init; } = 1;
    public long LastSequence { get; init; }
    public int ProcessedCount { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastProgressAt { get; init; }
    public string? StatusMessage { get; init; }
    public DeepOrganizeResult? Result { get; init; }
    public Dictionary<string, string>? EvidenceChecks { get; init; }
    public string[] AppliedItemIds { get; init; } = [];
    public DeepOrganizeApplyIntent? ApplyIntent { get; init; }
    public Dictionary<string, string> AttachmentIssues { get; init; } = new(StringComparer.Ordinal);
    public bool WaitsForAgent => Phase is DeepOrganizeTaskPhase.Pending or DeepOrganizeTaskPhase.Running;
    public bool IsOpen => WaitsForAgent || Phase == DeepOrganizeTaskPhase.Review;
}

// Exchange files carry no authority. Only a registered, account-bound ledger can create or advance a job.
public sealed partial class DeepOrganizeRegistry(string root)
{
    private const int MaxLedgerBytes = 8 * 1024 * 1024;
    private const int MaxJobs = 192;
    private readonly string _root = Path.GetFullPath(root);
    private readonly object _memoryLock = new();
    private readonly Dictionary<DeepOrganizeScope, DeepOrganizeJob[]> _temporary = [];

    private sealed record Ledger(int Version, string Site, DeepOrganizeScope Scope, DeepOrganizeJob[] Jobs);
    private string PrivateDirectory => Path.Combine(_root, "private");
    private string ScopeFile(DeepOrganizeScope scope) => $"jobs-{scope.AccountId:N}-{scope.AccountRevision:N}";
    private string LedgerPath(DeepOrganizeScope scope) => Path.Combine(PrivateDirectory, ScopeFile(scope) + ".dpapi");
    public string JobDirectory(Guid taskId) => Path.Combine(_root, "jobs", taskId.ToString("N"));

    public string? ExistingJobDirectory(Guid taskId)
    {
        string path = JobDirectory(taskId);
        try
        {
            CourseLibraryFileSystem.CheckDirectory(path, create: false);
            return Directory.Exists(path) ? path : null;
        }
        catch (Exception error) when (DeepOrganizeExchange.IsFileError(error)) { return null; }
    }

    public IReadOnlyList<DeepOrganizeJob> ReadJobs(DeepOrganizeScope scope) => TryReadJobs(scope, out var jobs) ? jobs : [];

    public bool TryReadJobs(DeepOrganizeScope scope, out IReadOnlyList<DeepOrganizeJob> jobs)
    {
        jobs = [];
        if (!scope.Valid) return false;
        try
        {
            if (scope.Persistent) jobs = Array.AsReadOnly(Load(scope));
            else lock (_memoryLock) jobs = Array.AsReadOnly(_temporary.GetValueOrDefault(scope) ?? []);
            return true;
        }
        catch (Exception error) when (IsLedgerError(error)) { return false; }
    }

    public void ForgetTemporary(DeepOrganizeScope scope)
    {
        if (!scope.Persistent) lock (_memoryLock) _temporary.Remove(scope);
    }

    public DeepOrganizeCreateStatus PreflightCreate(DeepOrganizeJob job) => CreateOrCheck(job, commit: false, allowStagedDirectory: false);

    public DeepOrganizeCreateStatus TryCreateWithStatus(DeepOrganizeJob job) => CreateOrCheck(job, commit: true, allowStagedDirectory: false);

    // The caller has staged only newly created attachments under this task's fresh directory.
    public DeepOrganizeCreateStatus TryCreateStaged(DeepOrganizeJob job)
    {
        var status = CreateOrCheck(job, commit: true, allowStagedDirectory: true);
        if (status == DeepOrganizeCreateStatus.Created && job.Manifest.ReviewMode == "content")
        {
            // The optional index is outside the ledger lease. Never replace a pre-existing file.
            try { DeepOrganizeReading.WriteGuide(job, JobDirectory(job.Manifest.TaskId)); }
            catch (Exception ex) when (IsLedgerError(ex)) { /* Prompt covers missing guides. */ }
        }
        return status;
    }

    public bool TryCreate(DeepOrganizeJob job) => TryCreateWithStatus(job) == DeepOrganizeCreateStatus.Created;

    private DeepOrganizeCreateStatus CreateOrCheck(DeepOrganizeJob job, bool commit, bool allowStagedDirectory)
    {
        if (job is null || !job.Scope.Valid || job.Phase != DeepOrganizeTaskPhase.Pending || job.JournalVersion != 1 ||
            !Valid(job, job.Scope) || job.Manifest.ReviewMode is not (null or "content" or "metadata")) return DeepOrganizeCreateStatus.Invalid;

        DeepOrganizeScope scope = job.Scope;
        try
        {
            if (!scope.Persistent)
            {
                lock (_memoryLock)
                    return PrepareOrCommit(_temporary.GetValueOrDefault(scope) ?? []);
            }
            if (!commit) return PrepareOrCommit(Load(scope));

            CourseLibraryFileSystem.CheckDirectory(PrivateDirectory, create: true);
            string lockPath = Path.Combine(PrivateDirectory, ScopeFile(scope) + ".lock");
            if (CourseLibraryFileSystem.Exists(lockPath)) CourseLibraryFileSystem.EnsureRegularFile(lockPath);
            using var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            return PrepareOrCommit(Load(scope));
        }
        catch (Exception error) when (IsLedgerError(error)) { return DeepOrganizeCreateStatus.Unavailable; }

        DeepOrganizeCreateStatus PrepareOrCommit(DeepOrganizeJob[] current)
        {
            if (scope.Persistent && ArchiveExists(scope, job.Manifest.TaskId)) return DeepOrganizeCreateStatus.TaskDirectoryExists;
            var status = EvaluateCreate(scope, job, current, allowStagedDirectory, out var encrypted);
            if (status != DeepOrganizeCreateStatus.Ready || !commit) return status;
            string directory = JobDirectory(job.Manifest.TaskId);
            if (job.Manifest.ReviewMode == "content" && !DeepOrganizeSources.CheckContent(job, directory))
                return DeepOrganizeCreateStatus.Invalid;
            string manifest = Path.Combine(directory, "task.json");
            bool directoryExisted = CourseLibraryFileSystem.Exists(directory);
            byte[] template = JsonSerializer.SerializeToUtf8Bytes(job.Manifest, DeepOrganizeProtocol.Json);
            bool manifestCreated = false;
            try
            {
                CourseLibraryFileSystem.CheckDirectory(directory, create: true);
                WriteAtomic(manifest, template, replace: false);
                manifestCreated = true;
                if (scope.Persistent) WriteAtomic(LedgerPath(scope), encrypted!, replace: true);
                else _temporary[scope] = [.. current, job];
                return DeepOrganizeCreateStatus.Created;
            }
            catch (Exception error) when (IsLedgerError(error))
            {
                // Check the durable outcome under the same writer lease before rolling back.
                if (manifestCreated && scope.Persistent && Load(scope).Any(existing => existing.Manifest.TaskId == job.Manifest.TaskId))
                    return DeepOrganizeCreateStatus.Created;
                if (manifestCreated) TryDeleteOwnedFile(manifest, template);
                if (!directoryExisted) TryDeleteEmptyDirectory(directory);
                return DeepOrganizeCreateStatus.Unavailable;
            }
        }
    }

    private DeepOrganizeCreateStatus EvaluateCreate(DeepOrganizeScope scope, DeepOrganizeJob job, DeepOrganizeJob[] jobs,
        bool allowStagedDirectory, out byte[]? encrypted)
    {
        encrypted = null;
        if (jobs.Length >= MaxJobs) return DeepOrganizeCreateStatus.JobCapacity;
        if (jobs.Any(existing => existing.Manifest.TaskId == job.Manifest.TaskId)) return DeepOrganizeCreateStatus.TaskDirectoryExists;
        if (jobs.Any(existing => existing.CourseId == job.CourseId && existing.IsOpen)) return DeepOrganizeCreateStatus.CourseAlreadyOpen;

        string directory = JobDirectory(job.Manifest.TaskId);
        if (CourseLibraryFileSystem.Exists(Path.Combine(directory, "task.json")) ||
            !allowStagedDirectory && CourseLibraryFileSystem.Exists(directory))
            return DeepOrganizeCreateStatus.TaskDirectoryExists;

        if (scope.Persistent)
        {
            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(
                new Ledger(1, MoodleClient.Origin.AbsoluteUri, scope, [.. jobs, job]), DeepOrganizeProtocol.Json);
            if (plain.Length > MaxLedgerBytes) return DeepOrganizeCreateStatus.LedgerCapacity;
            encrypted = Dpapi.Protect(plain);
            if (encrypted.Length > MaxLedgerBytes) return DeepOrganizeCreateStatus.LedgerCapacity;
        }
        return DeepOrganizeCreateStatus.Ready;
    }

    private static bool TryDeleteOwnedFile(string path, byte[] expected)
    {
        try
        {
            string directory = Path.GetDirectoryName(path)!;
            CourseLibraryFileSystem.CheckDirectory(directory, create: false);
            if (!File.Exists(path) || (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return false;
            var info = new FileInfo(path);
            if (info.Length != expected.Length || !File.ReadAllBytes(path).AsSpan().SequenceEqual(expected)) return false;
            CourseLibraryFileSystem.CheckDirectory(directory, create: false);
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
            File.Delete(path);
            return !File.Exists(path);
        }
        catch (Exception error) when (IsLedgerError(error)) { return false; }
    }

    public void DiscardStagedAttachments(Guid taskId, IEnumerable<(string RelativePath, string Sha256, long Length)> staged,
        bool taskDirectoryExisted, bool attachmentDirectoryExisted)
    {
        string task = JobDirectory(taskId);
        string directory = Path.Combine(task, "attachments");
        // An ambiguous manifest write or another owner takes precedence over cleanup.
        if (File.Exists(Path.Combine(task, "task.json"))) return;
        foreach (var (relative, hash, length) in staged)
        {
            try
            {
                string leaf = Path.GetFileName(relative);
                if (leaf is "" or "." or ".." || relative != "attachments/" + leaf || leaf.Contains(':')) continue;
                string path = Path.Combine(directory, leaf);
                CourseLibraryFileSystem.CheckDirectory(directory, create: false);
                CourseLibraryFileSystem.EnsureRegularFile(path);
                if (new FileInfo(path).Length != length || !string.Equals(CourseLibraryFileSystem.HashFile(path, CancellationToken.None),
                    hash, StringComparison.OrdinalIgnoreCase)) continue;
                CourseLibraryFileSystem.CheckDirectory(directory, create: false);
                CourseLibraryFileSystem.EnsureRegularFile(path);
                File.Delete(path);
            }
            catch (Exception error) when (IsLedgerError(error)) { }
        }
        if (!attachmentDirectoryExisted) TryDeleteEmptyDirectory(directory);
        if (!taskDirectoryExisted) TryDeleteEmptyDirectory(task);
    }

    private static void TryDeleteEmptyDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return;
            CourseLibraryFileSystem.CheckDirectory(path, create: false);
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory) return;
            Directory.Delete(path, recursive: false);
        }
        catch (Exception error) when (IsLedgerError(error)) { }
    }

    public bool TryUpdate(DeepOrganizeJob expected, DeepOrganizeJob next) => Mutate(expected.Scope, jobs =>
    {
        if (expected.JournalVersion == long.MaxValue || next.JournalVersion != expected.JournalVersion + 1 ||
            next.Manifest != expected.Manifest || next.CourseId != expected.CourseId || !Valid(next, expected.Scope)) return null;
        int index = Array.FindIndex(jobs, job => job.Manifest.TaskId == expected.Manifest.TaskId && job.JournalVersion == expected.JournalVersion);
        if (index < 0) return null;
        var updated = (DeepOrganizeJob[])jobs.Clone();
        updated[index] = next;
        return updated;
    });

    private bool Mutate(DeepOrganizeScope scope, Func<DeepOrganizeJob[], DeepOrganizeJob[]?> change)
    {
        if (!scope.Valid) return false;
        try
        {
            if (!scope.Persistent)
            {
                lock (_memoryLock)
                {
                    if (change(_temporary.GetValueOrDefault(scope) ?? []) is not { } memory) return false;
                    _temporary[scope] = memory;
                    return true;
                }
            }
            CourseLibraryFileSystem.CheckDirectory(PrivateDirectory, create: true);
            string lockPath = Path.Combine(PrivateDirectory, ScopeFile(scope) + ".lock");
            if (CourseLibraryFileSystem.Exists(lockPath)) CourseLibraryFileSystem.EnsureRegularFile(lockPath);
            using var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            if (change(Load(scope)) is not { } updated) return false;
            return TryWriteJobs(scope, updated);
        }
        catch (Exception error) when (IsLedgerError(error)) { return false; }
    }

    private DeepOrganizeJob[] Load(DeepOrganizeScope scope)
    {
        CourseLibraryFileSystem.CheckDirectory(PrivateDirectory, create: false);
        string target = LedgerPath(scope);
        if (!CourseLibraryFileSystem.Exists(target)) return [];
        CourseLibraryFileSystem.EnsureRegularFile(target);
        using var stream = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length is <= 0 or > MaxLedgerBytes) throw new InvalidDataException();
        var encrypted = new byte[(int)stream.Length];
        stream.ReadExactly(encrypted);
        byte[] plain = Dpapi.Unprotect(encrypted);
        if (plain.Length is <= 0 or > MaxLedgerBytes) throw new InvalidDataException();
        var record = JsonSerializer.Deserialize<Ledger>(plain, DeepOrganizeProtocol.Json);
        if (record is not { Version: 1, Jobs: { Length: <= MaxJobs } jobs } || record.Scope != scope ||
            record.Site != MoodleClient.Origin.AbsoluteUri || jobs.Any(job => !Valid(job, scope)) ||
            jobs.Select(job => job.Manifest.TaskId).Distinct().Count() != jobs.Length ||
            jobs.Where(job => job.IsOpen).GroupBy(job => job.CourseId).Any(group => group.Count() != 1))
            throw new InvalidDataException();
        return jobs;
    }

    private static bool Valid(DeepOrganizeJob? job, DeepOrganizeScope scope)
    {
        if (job is null || job.Scope != scope || job.CourseId <= 0 || job.JournalVersion < 1 || job.LastSequence < 0 ||
            !Enum.IsDefined(job.Phase) || job.Manifest is not { SchemaVersion: 1, Items: { Length: >= 1 and <= DeepOrganizeProtocol.MaxItems } items,
                Categories.Length: >= 1, References.Length: <= DeepOrganizeProtocol.MaxReferences } manifest ||
            job.Sources is null || job.Sources.Count != items.Length || manifest.TaskId == Guid.Empty || job.AppliedItemIds is null ||
            job.AttachmentIssues is null || job.ProcessedCount < 0 || job.ProcessedCount > items.Length ||
            items.Any(item => item is null || string.IsNullOrEmpty(item.ItemId) || !job.Sources.TryGetValue(item.ItemId, out var source) ||
                source is null || source.CourseId != job.CourseId || string.IsNullOrEmpty(source.Key)) ||
            items.Select(item => item.ItemId).Distinct(StringComparer.Ordinal).Count() != items.Length)
            return false;
        if (job.Phase is (DeepOrganizeTaskPhase.Review or DeepOrganizeTaskPhase.Applied or DeepOrganizeTaskPhase.Closed) &&
            (job.Result?.Items is not { } decisions || decisions.Length != items.Length || job.Result.TaskId != manifest.TaskId ||
             decisions.Any(item => item is null || item.ItemId is null || !job.Sources.ContainsKey(item.ItemId))))
            return false;
        return job.AppliedItemIds.All(id => id is not null && job.Sources.ContainsKey(id)) &&
            (job.ApplyIntent is null || job.ApplyIntent.ItemIds is { Length: > 0 } picks &&
                picks.All(id => id is not null && job.Sources.ContainsKey(id)));
    }

    internal static void WriteAtomic(string path, byte[] bytes, bool replace)
    {
        string directory = Path.GetDirectoryName(path)!;
        CourseLibraryFileSystem.CheckDirectory(directory, create: false);
        string temporary = Path.Combine(directory, $".deep-{Guid.NewGuid():N}.tmp");
        bool created = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            if (replace && CourseLibraryFileSystem.Exists(path))
            {
                CourseLibraryFileSystem.EnsureRegularFile(path);
                File.Replace(temporary, path, null, ignoreMetadataErrors: true);
            }
            else File.Move(temporary, path);
            created = false;
        }
        finally
        {
            if (created) try { File.Delete(temporary); } catch (Exception error) when (DeepOrganizeExchange.IsFileError(error)) { }
        }
    }

    private static bool IsLedgerError(Exception error) => DeepOrganizeExchange.IsFileError(error) ||
        error is InvalidDataException or JsonException or CryptographicException or InvalidOperationException or FormatException;
}

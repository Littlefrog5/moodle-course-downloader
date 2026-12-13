namespace MoodleCourseDownloader.Core;

public sealed partial class CourseBatchDownload
{
    private Func<CourseLibraryFileRecord, bool>? _recordLibraryFile;
    private (CourseLibraryState Library, CourseLibrarySnapshot Reviewed)? _sharedLibrary;

    private async Task SaveLibraryFileAsync(FileJob job, IReadOnlyList<MoodleCookie> cookies, CancellationToken token)
    {
        var plan = job.Library!;
        string? ownedPartial = null;
        job.Failure = null;
        try
        {
            bool agent = plan.Mode is CourseLibraryTransferMode.AgentMissing or CourseLibraryTransferMode.AgentNewCopy;
            bool missing = plan.Mode is CourseLibraryTransferMode.Missing or CourseLibraryTransferMode.AgentMissing;
            if (_sharedLibrary is { } shared)
            {
                bool stillApproved = false;
                if (!shared.Library.TryCommitSharedTransfer(token, (latest, _, _, _) =>
                    stillApproved = TargetStillApproved(job, plan, shared.Reviewed, latest)) || !stillApproved)
                {
                    Defer(job, BatchDownloadError.LocalConflict);
                    return;
                }
            }
            CourseLibraryFileSystem.CheckDirectory(plan.Directory, create: true);
            if (missing && CourseLibraryFileSystem.Exists(plan.Path))
            {
                // The target may have appeared since confirmation. Do not download a duplicate or adopt a hash.
                Defer(job, BatchDownloadError.LocalConflict);
                return;
            }
            if ((plan.Mode is CourseLibraryTransferMode.Replace or CourseLibraryTransferMode.AgentNewCopy) && !LocalMatches(plan, token))
            {
                Defer(job, BatchDownloadError.LocalConflict);
                return;
            }

            string partial = Path.Combine(plan.Directory, $".moodle-{Guid.NewGuid():N}.part");
            MoodleCourseFileResult file;
            await using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                ownedPartial = partial;
                file = await ReadPreparedSourceAsync(job.Source, cookies, stream, token).ConfigureAwait(false);
                if (file.Status == ProbeStatus.Success)
                    await stream.FlushAsync(token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            if (file.Status != ProbeStatus.Success)
            {
                job.Failure = new(job.DisplayPath, FromProbe(file.Status));
                return;
            }
            var actualVersion = CourseLibraryInspector.WithActivity(file.Version, job.Source.Activity.Item.ContentRevision);
            if (actualVersion?.ContentLength is { } length && new FileInfo(partial).Length != length)
            {
                job.Failure = new(job.DisplayPath, BatchDownloadError.ReadFailed);
                return;
            }
            if (plan.Mode != CourseLibraryTransferMode.Missing && !MatchesApprovedVersion(plan.ExpectedVersion, actualVersion))
            {
                // The confirmed remote version itself changed again while the user was deciding.
                Defer(job, BatchDownloadError.RemoteChanged);
                return;
            }

            string hash = CourseLibraryFileSystem.HashFile(partial, token).ToLowerInvariant();
            if (agent && plan.ExpectedVersion is { } expected &&
                (expected.StrongETag is not null || expected.ContentLength is not null ||
                    expected.ResourceRevision is not null || expected.LastModified is not null))
            {
                var source = job.Source.Preview;
                var latest = source.FolderMember is { } folderFile
                    ? await _client.GetFolderFileVersionAsync(folderFile, cookies, token).ConfigureAwait(false)
                    : await _client.GetCourseFileVersionAsync(source.ActivityId, cookies, token).ConfigureAwait(false);
                if (latest.Status == ProbeStatus.AuthenticationRequired)
                {
                    job.Failure = new(job.DisplayPath, BatchDownloadError.LoginRequired);
                    return;
                }
                if (latest.Status != ProbeStatus.Success || !MatchesApprovedVersion(expected,
                    CourseLibraryInspector.WithActivity(latest.Version, source.ActivityRevision)))
                {
                    Defer(job, BatchDownloadError.RemoteChanged);
                    return;
                }
            }

            void Commit(CourseLibrarySnapshot? latest, Func<CourseLibraryFileRecord, bool>? record,
                Func<CourseLibraryPendingRegistration, bool>? writePending,
                Func<Guid, bool>? clearPending)
            {
                token.ThrowIfCancellationRequested();
                CourseLibraryFileSystem.CheckDirectory(plan.Directory, create: false);

                string target = plan.Mode switch
                {
                    CourseLibraryTransferMode.KeepBoth => FindUnusedLibraryPath(plan.Directory,
                        LibraryCopyName(job), latest, token),
                    CourseLibraryTransferMode.AgentNewCopy => AgentCopyPath(job, plan),
                    _ => plan.Path
                };
                if (latest is not null && HasConflictingLibraryOwner(latest, plan, target))
                {
                    Defer(job, BatchDownloadError.LocalConflict);
                    return;
                }

                bool unchanged = false;
                string? backupPath = null;
                CourseLibraryFileIdentity? previousIdentity = null;
                FileStream? previousGuard = null;
                FileStream? stagedGuard = null;
                FileStream? installedGuard = null;
                CourseLibraryPendingRegistration? pending = null;
                CourseLibraryFileIdentity stagedIdentity = default;
                try
                {
                    if (plan.Mode is CourseLibraryTransferMode.Replace or CourseLibraryTransferMode.AgentNewCopy)
                    {
                        FileShare previousShare = plan.Mode == CourseLibraryTransferMode.Replace
                            ? FileShare.Read | FileShare.Delete
                            : FileShare.Read;
                        previousGuard = OpenVerifiedFile(plan.Path, plan.BaselineSha256!, token,
                            previousShare, out CourseLibraryFileIdentity identity);
                        if (previousGuard is null)
                        {
                            Defer(job, BatchDownloadError.LocalConflict);
                            return;
                        }

                        if (plan.Mode == CourseLibraryTransferMode.Replace &&
                            !string.Equals(hash, plan.BaselineSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            previousIdentity = identity;
                            backupPath = NewBackupPath(plan.Path, plan.Directory);
                        }
                        else if (plan.Mode == CourseLibraryTransferMode.AgentNewCopy)
                            previousIdentity = identity;

                        if (string.Equals(hash, plan.BaselineSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            job.SavedPath = plan.Path;
                            job.Deferred = job.LibraryUnchanged = true;
                            unchanged = true;
                        }
                    }

                    if (!unchanged)
                    {
                        stagedGuard = OpenVerifiedFile(partial, hash, token,
                            FileShare.Read | FileShare.Delete, out stagedIdentity);
                        if (stagedGuard is null)
                        {
                            Defer(job, BatchDownloadError.LocalConflict);
                            return;
                        }

                        CourseLibraryFileRecord intended = new(plan.Key, plan.Directory, target, actualVersion, hash);
                        if (latest is not null)
                        {
                            pending = CreatePendingRegistration(job, plan, latest, intended, target,
                                backupPath, partial, stagedIdentity,
                                plan.Mode == CourseLibraryTransferMode.Replace ? previousIdentity : null);
                            if (writePending?.Invoke(pending) != true)
                            {
                                job.Failure = new(job.DisplayPath, BatchDownloadError.SaveFailed);
                                return;
                            }
                        }

                        bool moved = false;
                        try
                        {
                            moved = plan.Mode == CourseLibraryTransferMode.Replace
                                ? TryReplaceLibraryFile(job, plan, partial, backupPath!, previousIdentity!.Value, token)
                                : TryMoveToApprovedName(job, partial, target, token);
                        }
                        finally
                        {
                            if (!moved && pending is not null)
                                _ = clearPending?.Invoke(pending.Id);
                        }
                        if (!moved)
                        {
                            if (job.Failure is null)
                                Defer(job, BatchDownloadError.LocalConflict);
                            return;
                        }

                        // Keep the installed name stable through the manifest write. A temporary
                        // sharing failure must leave the intent available for a later reopen.
                        installedGuard = OpenVerifiedFile(target, hash, token, FileShare.Read, out var installedIdentity);
                        if (installedGuard is null || installedIdentity != stagedIdentity)
                        {
                            Defer(job, BatchDownloadError.LocalConflict);
                            return;
                        }
                    }

                    // Once bytes are committed, record the actual path before releasing the shared writer.
                    if (job.SavedPath is { } saved && record?.Invoke(new(plan.Key, plan.Directory, saved, actualVersion, hash)) == false)
                    {
                        job.Failure = new(job.DisplayPath, BatchDownloadError.LibraryRecordFailed);
                        return;
                    }

                    if (pending is not null)
                        _ = clearPending?.Invoke(pending.Id);
                }
                finally
                {
                    installedGuard?.Dispose();
                    stagedGuard?.Dispose();
                    previousGuard?.Dispose();
                }
            }

            if (_sharedLibrary is { } coordinated)
            {
                if (!coordinated.Library.TryCommitSharedTransfer(token, (latest, record, writePending, clearPending) =>
                {
                    if (!TargetStillApproved(job, plan, coordinated.Reviewed, latest))
                        Defer(job, BatchDownloadError.LocalConflict);
                    else Commit(latest, record, writePending, clearPending);
                })) Defer(job, BatchDownloadError.LocalConflict);
            }
            else Commit(null, _recordLibraryFile, null, null);
        }
        catch (Exception error) when (CourseLibraryFileSystem.IsPathError(error))
        {
            job.Failure = new(job.DisplayPath, BatchDownloadError.SaveFailed);
        }
        finally { DeletePartial(ownedPartial); }
    }

    private static bool TargetStillApproved(FileJob job, CourseLibraryTransferPlan plan,
        CourseLibrarySnapshot reviewed, CourseLibrarySnapshot latest)
    {
        var file = job.Source.Preview;
        var category = latest.CategoryId(plan.Key, file.CourseId, file.Assessment.Classification.Category);
        if (category != reviewed.CategoryId(plan.Key, file.CourseId, file.Assessment.Classification.Category) ||
            !string.Equals(latest.ResolveDirectory(file.CourseId, category), plan.Directory, StringComparison.OrdinalIgnoreCase) ||
            latest.GetCourse(file.CourseId).PrefixDownloadWeek != reviewed.GetCourse(file.CourseId).PrefixDownloadWeek ||
            latest.FindFile(plan.Key, plan.Directory) != reviewed.FindFile(plan.Key, plan.Directory) ||
            latest.TemporaryDownloads.FirstOrDefault(entry => entry.Key == plan.Key) !=
                reviewed.TemporaryDownloads.FirstOrDefault(entry => entry.Key == plan.Key)) return false;

        var target = plan.Mode == CourseLibraryTransferMode.AgentNewCopy ? AgentCopyPath(job, plan) : plan.Path;
        return !latest.Files.Any(entry => entry.Key != plan.Key && string.Equals(entry.Path, target, StringComparison.OrdinalIgnoreCase)) &&
            !latest.TemporaryDownloads.Any(entry => entry.Key != plan.Key && string.Equals(entry.Path, target, StringComparison.OrdinalIgnoreCase));
    }

    private static string LibraryCopyName(FileJob job)
    {
        string filename = SafeName(job.Name, $"Moodle-{job.Source.Activity.Item.Id}", 135, keepExtension: true);
        string extension = Path.GetExtension(filename);
        return filename[..(filename.Length - extension.Length)] + " (Moodle新版)" + extension;
    }

    private static string AgentCopyPath(FileJob job, CourseLibraryTransferPlan plan)
    {
        string name = LibraryCopyName(job), previous = Path.GetFileName(plan.Path);
        int number = 1;
        if (string.Equals(previous, name, StringComparison.OrdinalIgnoreCase)) number = 2;
        else
        {
            string previousStem = Path.GetFileNameWithoutExtension(previous);
            string prefix = Path.GetFileNameWithoutExtension(name) + " (";
            if (previousStem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && previousStem.EndsWith(')') &&
                string.Equals(Path.GetExtension(previous), Path.GetExtension(name), StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(previousStem.AsSpan(prefix.Length, previousStem.Length - prefix.Length - 1), out int index) &&
                index is >= 2 and < int.MaxValue) number = index + 1;
        }
        // An unexpected/colliding filename is a conflict, not permission to mint another name.
        return Path.Combine(plan.Directory, NumberedName(name, number, keepExtension: true));
    }

    private static bool TryMoveToApprovedName(FileJob job, string partial, string target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            File.Move(partial, target, overwrite: false);
            job.SavedPath = target;
            return true;
        }
        catch (IOException) when (CourseLibraryFileSystem.Exists(target))
        {
            Defer(job, BatchDownloadError.LocalConflict);
            return false;
        }
    }

    private static void Defer(FileJob job, BatchDownloadError error)
    {
        job.Deferred = true;
        job.Failure = new(job.DisplayPath, error);
    }

    private static bool LocalMatches(CourseLibraryTransferPlan plan, CancellationToken token)
    {
        try
        {
            return CourseLibraryFileSystem.Exists(plan.Path) && string.Equals(
                CourseLibraryFileSystem.HashFile(plan.Path, token), plan.BaselineSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (CourseLibraryFileSystem.IsPathError(error)) { return false; }
    }

    private static bool MatchesApprovedVersion(MoodleFileVersion? expected, MoodleFileVersion? actual)
    {
        if (expected is null)
            return true; // Explicit save-as of an unverified remote version is non-destructive.
        if (CourseLibraryInspector.Compare(expected, actual) is MoodleVersionComparison.Changed or MoodleVersionComparison.PossibleChange)
            return false;
        if (expected.StrongETag is not null)
            return expected.StrongETag == actual?.StrongETag;
        // When the approval used weaker validators, do not silently install a response that lost them.
        return (expected.LastModified is null || expected.LastModified == actual?.LastModified) &&
            (expected.ResourceRevision is null || expected.ResourceRevision == actual?.ResourceRevision) &&
            (expected.ContentLength is null || expected.ContentLength == actual?.ContentLength) &&
            (expected.ActivityRevision is null || expected.ActivityRevision == actual?.ActivityRevision);
    }

    private static bool TryReplaceLibraryFile(FileJob job, CourseLibraryTransferPlan plan, string partial,
        string backup, CourseLibraryFileIdentity previousIdentity,
        CancellationToken token)
    {
        if (!CourseLibraryFileSystem.Exists(plan.Path))
            return false;
        bool moved = false, committed = false;
        try
        {
            CourseLibraryFileSystem.EnsureRegularFile(plan.Path);
            using var original = OpenVerifiedFile(plan.Path, plan.BaselineSha256!, token,
                FileShare.Read | FileShare.Delete, out CourseLibraryFileIdentity actualIdentity);
            if (original is null || actualIdentity != previousIdentity)
                return false;
            CourseLibraryFileSystem.CheckDirectory(Path.GetDirectoryName(backup)!, create: true);
            CourseLibraryFileSystem.CheckDirectory(plan.Directory, create: false);
            CourseLibraryFileSystem.EnsureRegularFile(plan.Path);
            token.ThrowIfCancellationRequested();
            File.Move(plan.Path, backup, overwrite: false);
            moved = true;
            job.BackupPath = backup;
            if (!InstalledFileMatches(backup, plan.BaselineSha256!, previousIdentity, token))
                return false;

            // A recreated target is a conflict; the displaced file remains in its backup path.
            CourseLibraryFileSystem.CheckDirectory(plan.Directory, create: false);
            token.ThrowIfCancellationRequested();
            File.Move(partial, plan.Path, overwrite: false);
            committed = true;
            job.SavedPath = plan.Path;
            return true;
        }
        catch (Exception error) when (CourseLibraryFileSystem.IsPathError(error))
        {
            return false;
        }
        finally
        {
            if (moved && !committed)
            {
                try
                {
                    // Rollback must work even after cancellation, and must never overwrite a recreated name.
                    CourseLibraryFileSystem.CheckDirectory(plan.Directory, create: false);
                    CourseLibraryFileSystem.CheckDirectory(Path.GetDirectoryName(backup)!, create: false);
                    using var displaced = OpenVerifiedFile(backup, plan.BaselineSha256!, CancellationToken.None,
                        FileShare.Read | FileShare.Delete, out var identity);
                    if (displaced is not null && identity == previousIdentity)
                    {
                        File.Move(backup, plan.Path, overwrite: false);
                        job.BackupPath = null;
                    }
                }
                catch (Exception error) when (CourseLibraryFileSystem.IsPathError(error)) { }
            }
        }
    }

    private static string NewBackupPath(string target, string directory)
    {
        string backupDirectory = Path.Combine(directory, ".moodle-versions");
        string name = SafeName(Path.GetFileNameWithoutExtension(target), "Moodle", 120);
        return Path.Combine(backupDirectory,
            $"{name}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}{Path.GetExtension(target)}");
    }

    private static string FindUnusedLibraryPath(string directory, string filename,
        CourseLibrarySnapshot? snapshot, CancellationToken token)
    {
        for (int number = 1; ; number++)
        {
            token.ThrowIfCancellationRequested();
            string path = Path.Combine(directory, NumberedName(filename, number, keepExtension: true));
            bool claimed = snapshot is not null &&
                (snapshot.Files.Any(file => string.Equals(file.Path, path, StringComparison.OrdinalIgnoreCase)) ||
                 snapshot.TemporaryDownloads.Any(file => string.Equals(file.Path, path, StringComparison.OrdinalIgnoreCase)));
            if (!claimed && !CourseLibraryFileSystem.Exists(path))
                return path;
        }
    }

    private static bool HasConflictingLibraryOwner(CourseLibrarySnapshot snapshot,
        CourseLibraryTransferPlan plan, string target) =>
        snapshot.Files.Any(file => string.Equals(file.Path, target, StringComparison.OrdinalIgnoreCase) &&
            !(plan.Mode is (CourseLibraryTransferMode.Replace or CourseLibraryTransferMode.Missing or CourseLibraryTransferMode.AgentMissing) &&
                file.Key == plan.Key &&
                string.Equals(file.Directory, plan.Directory, StringComparison.OrdinalIgnoreCase))) ||
        snapshot.TemporaryDownloads.Any(file => file.Key != plan.Key &&
            string.Equals(file.Path, target, StringComparison.OrdinalIgnoreCase));

    private static CourseLibraryPendingRegistration CreatePendingRegistration(FileJob job,
        CourseLibraryTransferPlan plan, CourseLibrarySnapshot latest, CourseLibraryFileRecord intended,
        string target, string? backupPath, string stagedPath, CourseLibraryFileIdentity stagedIdentity,
        CourseLibraryFileIdentity? previousIdentity)
    {
        BatchDownloadPreviewItem source = job.Source.Preview;
        CourseMaterialCategory automatic = source.Assessment.Classification.Category;
        return new(Guid.NewGuid(), plan.Key, source.CourseId, automatic,
            latest.CategoryId(plan.Key, source.CourseId, automatic), plan.Directory, target, plan.Mode,
            latest.GetCourse(source.CourseId).PrefixDownloadWeek,
            latest.FindFile(plan.Key, plan.Directory),
            latest.TemporaryDownloads.FirstOrDefault(item => item.Key == plan.Key),
            plan.Mode is CourseLibraryTransferMode.Replace or CourseLibraryTransferMode.AgentNewCopy
                ? plan.BaselineSha256
                : null,
            intended, stagedPath, stagedIdentity, previousIdentity, backupPath);
    }

    private static FileStream? OpenVerifiedFile(string path, string expectedHash, CancellationToken token,
        FileShare share, out CourseLibraryFileIdentity identity)
    {
        identity = default;
        FileStream? stream = null;
        try
        {
            CourseLibraryFileSystem.EnsureRegularFile(path);
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, share);
            if (!CourseLibraryFileIdentity.TryRead(stream, out identity) ||
                !string.Equals(CourseLibraryFileSystem.HashStream(stream, token), expectedHash,
                    StringComparison.OrdinalIgnoreCase))
            {
                stream.Dispose();
                return null;
            }
            stream.Position = 0;
            FileStream verified = stream;
            stream = null;
            return verified;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (CourseLibraryFileSystem.IsPathError(error))
        {
            return null;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    private static bool InstalledFileMatches(string path, string expectedHash,
        CourseLibraryFileIdentity expectedIdentity, CancellationToken token)
    {
        using FileStream? stream = OpenVerifiedFile(path, expectedHash, token, FileShare.Read,
            out CourseLibraryFileIdentity actualIdentity);
        return stream is not null && actualIdentity == expectedIdentity;
    }
}

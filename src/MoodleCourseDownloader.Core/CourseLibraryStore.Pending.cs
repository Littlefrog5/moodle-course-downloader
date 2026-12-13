using System.Security;
using System.Security.Cryptography;
using System.Text.Json;

namespace MoodleCourseDownloader.Core;

public sealed partial class CourseLibraryStore
{
    private const int PendingFormatVersion = 1;
    private const int MaxPendingRegistrations = 128;
    private const int MaxPendingPlaintextBytes = 512 * 1024;
    private const int MaxPendingEncryptedBytes = MaxPendingPlaintextBytes + 16 * 1024;

    private enum PendingFileCheck { Valid, Invalid, Unavailable }

    private sealed record StoredPendingRegistrations(
        int Format,
        string Site,
        Guid AccountId,
        Guid AccountRevision,
        CourseLibraryPendingRegistration[] Registrations);

    private CourseLibrarySnapshot RecoverPendingRegistrations(SavedMoodleAccount account,
        CourseLibrarySnapshot? fallback, AccountStore accounts, CancellationToken token)
    {
        CourseLibrarySnapshot recovered = fallback ?? CourseLibrarySnapshot.Empty;
        if (!IsValidAccount(account) || token.IsCancellationRequested)
            return recovered;
        if (!PendingFileMayExist(account))
            return fallback ?? Load(account) ?? CourseLibrarySnapshot.Empty;

        try
        {
            using var writer = TryAcquireWriter(account, token);
            if (writer is null)
                return recovered;
            using var identity = accounts.TryLeaseDefault(account);
            if (identity is null || token.IsCancellationRequested)
                return recovered;

            var (valid, snapshot) = ReadForWrite(account);
            if (!valid)
                return recovered;
            recovered = snapshot;
            if (!TryReadPendingRegistrationsLocked(account, out var registrations) || registrations.Count == 0)
                return recovered;

            var remaining = registrations.ToList();
            foreach (CourseLibraryPendingRegistration registration in registrations)
            {
                token.ThrowIfCancellationRequested();
                if (!IsValidPendingRegistration(registration))
                {
                    remaining.Remove(registration);
                    continue;
                }

                bool alreadyRegistered = recovered.FindFile(registration.Key, registration.Directory) ==
                    registration.IntendedRecord;
                if (!alreadyRegistered && !MatchesPendingApproval(recovered, registration))
                {
                    remaining.Remove(registration);
                    continue;
                }

                PendingFileCheck check = TryOpenPendingFiles(registration, token,
                    out FileStream? target, out FileStream? backup);
                if (check == PendingFileCheck.Unavailable)
                    continue;
                if (check == PendingFileCheck.Invalid)
                {
                    remaining.Remove(registration);
                    continue;
                }

                using (target)
                using (backup)
                {
                    if (alreadyRegistered)
                    {
                        remaining.Remove(registration);
                        continue;
                    }

                    CourseLibrarySnapshot? candidate = AddPendingRecord(recovered, registration);
                    if (candidate is null || !SaveLocked(account, candidate, token))
                    {
                        token.ThrowIfCancellationRequested();
                        continue;
                    }

                    recovered = CourseLibrarySnapshot.Freeze(candidate);
                    remaining.Remove(registration);
                }
            }

            if (remaining.Count != registrations.Count)
                _ = WritePendingRegistrationsLocked(account, remaining);
            return recovered;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (IsStoreError(error))
        {
            return recovered;
        }
    }

    private bool PendingFileMayExist(SavedMoodleAccount account)
    {
        try
        {
            _ = File.GetAttributes(PendingFilePath(account));
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (Exception error) when (IsStoreError(error)) { return true; }
    }

    private bool WritePendingRegistrationLocked(SavedMoodleAccount account,
        CourseLibraryPendingRegistration registration)
    {
        if (!IsValidAccount(account) || !IsValidPendingRegistration(registration) ||
            !TryReadPendingRegistrationsLocked(account, out var registrations))
            return false;

        CourseLibraryPendingRegistration? sameId = registrations.FirstOrDefault(item => item.Id == registration.Id);
        if (sameId is not null)
            return sameId == registration;
        if (registrations.Count >= MaxPendingRegistrations || registrations.Any(item =>
            string.Equals(item.Key, registration.Key, StringComparison.Ordinal) ||
            string.Equals(item.TargetPath, registration.TargetPath, StringComparison.OrdinalIgnoreCase)))
            return false;

        registrations.Add(registration);
        return WritePendingRegistrationsLocked(account, registrations);
    }

    private bool ClearPendingRegistrationLocked(SavedMoodleAccount account, Guid id)
    {
        if (!IsValidAccount(account) || id == Guid.Empty ||
            !TryReadPendingRegistrationsLocked(account, out var registrations))
            return false;
        int removed = registrations.RemoveAll(registration => registration.Id == id);
        return removed == 0 || WritePendingRegistrationsLocked(account, registrations);
    }

    private bool TryReadPendingRegistrationsLocked(SavedMoodleAccount account,
        out List<CourseLibraryPendingRegistration> registrations)
    {
        registrations = [];
        if (!IsValidAccount(account))
            return false;

        byte[]? plaintext = null;
        try
        {
            string path = PendingFilePath(account);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is <= 0 or > MaxPendingEncryptedBytes)
                return false;
            byte[] encrypted = new byte[(int)stream.Length];
            stream.ReadExactly(encrypted);
            plaintext = Dpapi.Unprotect(encrypted);
            if (plaintext.Length is <= 0 or > MaxPendingPlaintextBytes)
                return false;

            StoredPendingRegistrations? stored = JsonSerializer.Deserialize<StoredPendingRegistrations>(plaintext);
            if (stored is not
                {
                    Format: PendingFormatVersion,
                    Site: { } site,
                    AccountId: { } accountId,
                    AccountRevision: { } revision,
                    Registrations: { Length: <= MaxPendingRegistrations } items
                } ||
                !string.Equals(site, MoodleClient.Origin.AbsoluteUri, StringComparison.Ordinal) ||
                accountId != account.Id || revision != account.Revision ||
                items.Any(item => !IsValidPendingRegistration(item)) ||
                items.Select(item => item.Id).Distinct().Count() != items.Length ||
                items.Select(item => item.Key).Distinct(StringComparer.Ordinal).Count() != items.Length ||
                items.Select(item => item.TargetPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Length)
                return false;

            registrations = items.ToList();
            return true;
        }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception error) when (IsStoreError(error)) { return false; }
        finally
        {
            if (plaintext is not null)
                CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private bool WritePendingRegistrationsLocked(SavedMoodleAccount account,
        IReadOnlyList<CourseLibraryPendingRegistration> registrations)
    {
        if (!IsValidAccount(account) || registrations.Count > MaxPendingRegistrations ||
            registrations.Any(item => !IsValidPendingRegistration(item)) ||
            registrations.Select(item => item.Id).Distinct().Count() != registrations.Count ||
            registrations.Select(item => item.Key).Distinct(StringComparer.Ordinal).Count() != registrations.Count ||
            registrations.Select(item => item.TargetPath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != registrations.Count)
            return false;

        string target = PendingFilePath(account);
        if (registrations.Count == 0)
        {
            try
            {
                if (!File.Exists(target)) return true;
                CourseLibraryFileSystem.EnsureRegularFile(target);
                File.Delete(target);
                return true;
            }
            catch (Exception error) when (IsStoreError(error)) { return false; }
        }

        string? temporary = null;
        byte[]? plaintext = null;
        try
        {
            plaintext = JsonSerializer.SerializeToUtf8Bytes(new StoredPendingRegistrations(
                PendingFormatVersion, MoodleClient.Origin.AbsoluteUri, account.Id, account.Revision,
                registrations.ToArray()));
            if (plaintext.Length is <= 0 or > MaxPendingPlaintextBytes)
                return false;

            byte[] encrypted = Dpapi.Protect(plaintext);
            if (encrypted.Length is <= 0 or > MaxPendingEncryptedBytes)
                return false;

            Directory.CreateDirectory(_directory);
            temporary = Path.Combine(_directory, $"pending-{Guid.NewGuid():N}.tmp");
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(encrypted);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(target))
            {
                CourseLibraryFileSystem.EnsureRegularFile(target);
                File.Replace(temporary, target, destinationBackupFileName: null, ignoreMetadataErrors: true);
            }
            else
                File.Move(temporary, target);
            temporary = null;
            return true;
        }
        catch (Exception error) when (IsStoreError(error)) { return false; }
        finally
        {
            if (plaintext is not null)
                CryptographicOperations.ZeroMemory(plaintext);
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (IsStoreError(error)) { }
            }
        }
    }

    private static bool IsValidPendingRegistration(CourseLibraryPendingRegistration? registration)
    {
        if (registration is not
            {
                Id: var id,
                Key: { Length: > 0 and <= CourseLibrarySnapshot.MaxKeyLength } key,
                CourseId: > 0,
                CategoryId: { } categoryId,
                Directory: { Length: > 0 and <= CourseLibrarySnapshot.MaxPathLength } directory,
                TargetPath: { Length: > 0 and <= CourseLibrarySnapshot.MaxPathLength } target,
                Mode: var mode,
                IntendedRecord: { } intended,
                StagedPath: { Length: > 0 and <= CourseLibrarySnapshot.MaxPathLength } stagedPath,
                StagedIdentity: { } stagedIdentity
            } || id == Guid.Empty || !Enum.IsDefined(registration.AutomaticCategory) ||
            !Enum.IsDefined(mode) || !CourseLibrarySnapshot.IsValidCategoryId(categoryId) ||
            !CourseLibrarySnapshot.TryParseOverrideKey(key, out long parsedCourseId) || parsedCourseId != registration.CourseId ||
            !CourseLibrarySnapshot.IsValidFileRecord(intended) || intended.Key != key || intended.Directory != directory ||
            intended.Path != target || intended.Sha256 is null ||
            !CourseLibrarySnapshot.IsCanonicalDirectory(directory) ||
            !string.Equals(CourseLibraryPaths.NormalizeFilePath(target), target, StringComparison.Ordinal) ||
            !CourseLibraryPaths.IsInDirectory(target, directory) ||
            !IsOwnedStagingPath(stagedPath, directory) || !stagedIdentity.IsValid ||
            (registration.PreviousFile is { } previous &&
                (!CourseLibrarySnapshot.IsValidFileRecord(previous) || previous.Key != key ||
                 !string.Equals(previous.Directory, directory, StringComparison.OrdinalIgnoreCase))) ||
            (registration.PreviousTemporary is { } temporary &&
                (!CourseLibrarySnapshot.IsValidDownloadedPath(temporary) || temporary.Key != key)) ||
            (registration.BaselineSha256 is not null && !CourseLibrarySnapshot.IsSha256(registration.BaselineSha256)))
            return false;

        bool hasBackup = registration.BackupPath is not null;
        switch (mode)
        {
            case CourseLibraryTransferMode.Replace:
                if (registration.PreviousFile is not { } oldFile || oldFile.Path != target ||
                    registration.BaselineSha256 is not { } replaceHash || !string.Equals(oldFile.Sha256, replaceHash, StringComparison.OrdinalIgnoreCase) ||
                    hasBackup != !string.Equals(intended.Sha256, replaceHash, StringComparison.OrdinalIgnoreCase) ||
                    hasBackup != registration.PreviousFileIdentity.HasValue ||
                    registration.PreviousFileIdentity is { IsValid: false })
                    return false;
                break;
            case CourseLibraryTransferMode.AgentNewCopy:
                if (registration.PreviousFile is not { } agentFile || agentFile.Path == target ||
                    registration.BaselineSha256 is not { } agentHash || !string.Equals(agentFile.Sha256, agentHash, StringComparison.OrdinalIgnoreCase) || hasBackup ||
                    registration.PreviousFileIdentity is not null)
                    return false;
                break;
            case CourseLibraryTransferMode.KeepBoth:
                if (hasBackup || registration.PreviousFile?.Path == target || registration.PreviousFileIdentity is not null)
                    return false;
                break;
            case CourseLibraryTransferMode.Missing:
            case CourseLibraryTransferMode.AgentMissing:
                // A missing file can still have an index entry. Its exact old record is checked again on recovery.
                if (registration.BaselineSha256 is not null || hasBackup ||
                    registration.PreviousFileIdentity is not null)
                    return false;
                break;
            default:
                return false;
        }

        if (!hasBackup)
            return true;
        try
        {
            string backupDirectory = CourseLibraryPaths.NormalizeDirectory(Path.Combine(directory, ".moodle-versions"));
            string backupPath = registration.BackupPath!;
            return string.Equals(CourseLibraryPaths.NormalizeFilePath(backupPath), backupPath, StringComparison.Ordinal) &&
                CourseLibraryPaths.IsInDirectory(backupPath, backupDirectory) &&
                !string.Equals(backupPath, target, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (CourseLibraryPaths.IsPathError(error)) { return false; }
    }

    private static bool MatchesPendingApproval(CourseLibrarySnapshot snapshot,
        CourseLibraryPendingRegistration registration)
    {
        string? resolved = snapshot.ResolveDirectory(registration.CourseId, registration.CategoryId);
        if (snapshot.CategoryId(registration.Key, registration.CourseId, registration.AutomaticCategory) != registration.CategoryId ||
            !string.Equals(resolved, registration.Directory, StringComparison.OrdinalIgnoreCase) ||
            snapshot.GetCourse(registration.CourseId).PrefixDownloadWeek != registration.PrefixDownloadWeek ||
            snapshot.FindFile(registration.Key, registration.Directory) != registration.PreviousFile ||
            snapshot.TemporaryDownloads.FirstOrDefault(item => item.Key == registration.Key) != registration.PreviousTemporary)
            return false;

        return HasNoOtherOwner(snapshot, registration);
    }

    private static bool HasNoOtherOwner(CourseLibrarySnapshot snapshot,
        CourseLibraryPendingRegistration registration) =>
        !snapshot.Files.Any(item => string.Equals(item.Path, registration.TargetPath, StringComparison.OrdinalIgnoreCase) &&
            !(item.Key == registration.Key && string.Equals(item.Directory, registration.Directory, StringComparison.OrdinalIgnoreCase))) &&
        !snapshot.TemporaryDownloads.Any(item => item.Key != registration.Key &&
            string.Equals(item.Path, registration.TargetPath, StringComparison.OrdinalIgnoreCase));

    private static CourseLibrarySnapshot? AddPendingRecord(CourseLibrarySnapshot snapshot,
        CourseLibraryPendingRegistration registration)
    {
        if (!HasNoOtherOwner(snapshot, registration))
            return null;
        var files = snapshot.Files.ToList();
        int index = files.FindIndex(item => item.Key == registration.Key &&
            string.Equals(item.Directory, registration.Directory, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
        {
            if (files[index] != registration.PreviousFile)
                return null;
            files[index] = registration.IntendedRecord;
        }
        else
        {
            if (registration.PreviousFile is not null || files.Count >= CourseLibrarySnapshot.MaxFiles)
                return null;
            files.Add(registration.IntendedRecord);
        }

        CourseLibrarySnapshot candidate = snapshot with { Files = Array.AsReadOnly(files.ToArray()) };
        return CourseLibrarySnapshot.IsValid(candidate) ? candidate : null;
    }

    private static PendingFileCheck TryOpenPendingFiles(CourseLibraryPendingRegistration registration,
        CancellationToken token, out FileStream? target, out FileStream? backup)
    {
        target = null;
        backup = null;
        FileStream? openedTarget = null;
        FileStream? openedBackup = null;
        try
        {
            PendingFileCheck targetCheck = TryOpenExactFile(registration.TargetPath,
                registration.IntendedRecord.Sha256!, registration.StagedIdentity, token, out openedTarget);
            if (targetCheck != PendingFileCheck.Valid)
                return targetCheck;

            if (registration.BackupPath is not null)
            {
                string expectedBackupHash = registration.BaselineSha256!;
                PendingFileCheck backupCheck = TryOpenExactFile(registration.BackupPath,
                    expectedBackupHash, registration.PreviousFileIdentity!.Value, token, out openedBackup);
                if (backupCheck != PendingFileCheck.Valid)
                    return backupCheck;
            }

            target = openedTarget;
            openedTarget = null;
            backup = openedBackup;
            openedBackup = null;
            return PendingFileCheck.Valid;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (IsStoreError(error))
        {
            return PendingFileCheck.Unavailable;
        }
        finally
        {
            try { openedTarget?.Dispose(); }
            finally
            {
                try { openedBackup?.Dispose(); }
                finally
                {
                    if (target is null)
                        backup?.Dispose();
                }
            }
        }
    }

    private static PendingFileCheck TryOpenExactFile(string path, string expectedHash,
        CourseLibraryFileIdentity expectedIdentity, CancellationToken token, out FileStream? verified)
    {
        verified = null;
        FileStream? stream = null;
        try
        {
            PendingFileCheck ancestorCheck = CheckFileAncestors(path);
            if (ancestorCheck != PendingFileCheck.Valid)
                return ancestorCheck;

            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return PendingFileCheck.Invalid;

            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!CourseLibraryFileIdentity.TryRead(stream, out CourseLibraryFileIdentity actualIdentity) ||
                actualIdentity != expectedIdentity ||
                !string.Equals(CourseLibraryFileSystem.HashStream(stream, token), expectedHash, StringComparison.OrdinalIgnoreCase) ||
                CheckFileAncestors(path) != PendingFileCheck.Valid ||
                (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return PendingFileCheck.Invalid;

            stream.Position = 0;
            verified = stream;
            stream = null;
            return PendingFileCheck.Valid;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (FileNotFoundException) { return PendingFileCheck.Invalid; }
        catch (DirectoryNotFoundException) { return PendingFileCheck.Invalid; }
        catch (Exception error) when (IsStoreError(error)) { return PendingFileCheck.Unavailable; }
        finally { stream?.Dispose(); }
    }

    private static PendingFileCheck CheckFileAncestors(string path)
    {
        string? current;
        try { current = Path.GetDirectoryName(CourseLibraryPaths.NormalizeFilePath(path)); }
        catch (Exception error) when (CourseLibraryPaths.IsPathError(error)) { return PendingFileCheck.Invalid; }

        while (current is not null)
        {
            try
            {
                FileAttributes attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.Directory) == 0 ||
                    (attributes & FileAttributes.ReparsePoint) != 0)
                    return PendingFileCheck.Invalid;
                string? parent = Path.GetDirectoryName(current);
                if (parent is null || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                    return PendingFileCheck.Valid;
                current = parent;
            }
            catch (FileNotFoundException) { return PendingFileCheck.Invalid; }
            catch (DirectoryNotFoundException) { return PendingFileCheck.Invalid; }
            catch (Exception error) when (IsStoreError(error)) { return PendingFileCheck.Unavailable; }
        }

        return PendingFileCheck.Invalid;
    }

    private static bool IsOwnedStagingPath(string stagedPath, string directory)
    {
        try
        {
            if (!string.Equals(CourseLibraryPaths.NormalizeFilePath(stagedPath), stagedPath, StringComparison.Ordinal) ||
                !CourseLibraryPaths.IsInDirectory(stagedPath, directory))
                return false;
            string name = Path.GetFileName(stagedPath);
            return name.Length == 45 && name.StartsWith(".moodle-", StringComparison.Ordinal) &&
                name.EndsWith(".part", StringComparison.Ordinal) &&
                Guid.TryParseExact(name.AsSpan(8, 32), "N", out _);
        }
        catch (Exception error) when (CourseLibraryPaths.IsPathError(error)) { return false; }
    }

    private string PendingFilePath(SavedMoodleAccount account) => FilePath(account) + ".pending";
}

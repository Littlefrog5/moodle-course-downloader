using System.Security;
using System.Security.Cryptography;
using System.Text.Json;

namespace MoodleCourseDownloader.Core;

public sealed partial class CourseLibraryStore
{
    private const int FormatVersion = 1;
    private const int MaxSnapshotBytes = 16 * 1024 * 1024;
    private const int MaxEncryptedBytes = MaxSnapshotBytes + 16 * 1024;
    private readonly string _directory;

    public CourseLibraryStore() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MoodleCourseDownloader", "CourseLibrary")) { }

    public CourseLibraryStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = CourseLibraryPaths.NormalizeDirectory(Path.GetFullPath(directory));
    }

    public CourseLibrarySnapshot? Load(SavedMoodleAccount account)
    {
        if (!IsValidAccount(account))
            return null;

        try
        {
            using var stream = new FileStream(
                FilePath(account), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is <= 0 or > MaxEncryptedBytes)
                return null;

            byte[] encrypted = new byte[(int)stream.Length];
            stream.ReadExactly(encrypted);
            byte[] plaintext = Dpapi.Unprotect(encrypted);
            try
            {
                if (plaintext.Length is <= 0 or > MaxSnapshotBytes)
                    return null;

                StoredLibrary? stored = JsonSerializer.Deserialize<StoredLibrary>(plaintext);
                if (stored is not
                    {
                        Format: FormatVersion,
                        Site: { } site,
                        AccountId: { } accountId,
                        AccountRevision: { } revision,
                        Snapshot: { } snapshot
                    } ||
                    !string.Equals(site, MoodleClient.Origin.AbsoluteUri, StringComparison.Ordinal) ||
                    accountId != account.Id ||
                    revision != account.Revision ||
                    !CourseLibrarySnapshot.IsValid(snapshot))
                    return null;

                return CourseLibrarySnapshot.Freeze(snapshot);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        catch (Exception ex) when (IsStoreError(ex))
        {
            return null;
        }
    }

    public bool Save(
        SavedMoodleAccount account,
        CourseLibrarySnapshot snapshot,
        CancellationToken token = default)
    {
        try
        {
            using var lease = TryAcquireWriter(account, token);
            return lease is not null && SaveLocked(account, snapshot, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
    }

    public CourseLibraryState OpenShared(SavedMoodleAccount account, CourseLibrarySnapshot? snapshot,
        AccountStore accounts, CancellationToken identityToken = default)
    {
        CourseLibrarySnapshot? initial = RecoverPendingRegistrations(account, snapshot, accounts, identityToken);
        return new(initial, value => !identityToken.IsCancellationRequested && SaveLocked(account, value, CancellationToken.None), token =>
        {
            if (identityToken.IsCancellationRequested) return null;
            var lease = TryAcquireWriter(account, token);
            if (lease is null) return null;
            try
            {
                if (!identityToken.IsCancellationRequested && accounts.TryLeaseDefault(account) is { } identity)
                    return new SharedLease(lease, identity);
            }
            catch
            {
                lease.Dispose();
                throw;
            }
            lease.Dispose();
            return null;
        }, () => ReadForWrite(account),
            registration => WritePendingRegistrationLocked(account, registration),
            id => ClearPendingRegistrationLocked(account, id),
            () => TryReadPendingRegistrationsLocked(account, out var entries) ? entries : null);
    }

    private sealed class SharedLease(FileStream library, IDisposable identity) : IDisposable
    {
        public void Dispose()
        {
            try { identity.Dispose(); }
            finally { library.Dispose(); }
        }
    }

    private (bool Valid, CourseLibrarySnapshot Snapshot) ReadForWrite(SavedMoodleAccount account)
    {
        if (Load(account) is { } snapshot) return (true, snapshot);
        try { _ = File.GetAttributes(FilePath(account)); }
        catch (FileNotFoundException) { return (true, CourseLibrarySnapshot.Empty); }
        catch (DirectoryNotFoundException) { return (true, CourseLibrarySnapshot.Empty); }
        catch (Exception ex) when (IsStoreError(ex)) { }
        return (false, CourseLibrarySnapshot.Empty); // Never replace an unreadable existing snapshot.
    }

    private FileStream? TryAcquireWriter(SavedMoodleAccount account, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsValidAccount(account)) return null;
        try
        {
            Directory.CreateDirectory(_directory);
            string path = FilePath(account) + ".lock";
            long start = Environment.TickCount64;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 && Environment.TickCount64 - start < 500)
                {
                    if (token.WaitHandle.WaitOne(25)) token.ThrowIfCancellationRequested();
                }
            }
        }
        catch (Exception ex) when (IsStoreError(ex)) { return null; }
    }

    private bool SaveLocked(SavedMoodleAccount account, CourseLibrarySnapshot snapshot, CancellationToken token)
    {
        string? temporary = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!IsValidAccount(account) || !CourseLibrarySnapshot.IsValid(snapshot))
                return false;

            byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(new StoredLibrary(
                FormatVersion,
                MoodleClient.Origin.AbsoluteUri,
                account.Id,
                account.Revision,
                snapshot));
            byte[] encrypted;
            try
            {
                if (plaintext.Length is <= 0 or > MaxSnapshotBytes)
                    return false;
                encrypted = Dpapi.Protect(plaintext);
                if (encrypted.Length is <= 0 or > MaxEncryptedBytes)
                    return false;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }

            Directory.CreateDirectory(_directory);
            string target = FilePath(account);
            temporary = Path.Combine(_directory, $"library-{Guid.NewGuid():N}.tmp");
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(encrypted);
                stream.Flush(flushToDisk: true);
            }

            token.ThrowIfCancellationRequested();
            if (File.Exists(target))
                File.Replace(temporary, target, destinationBackupFileName: null, ignoreMetadataErrors: true);
            else
                File.Move(temporary, target);
            temporary = null;
            return true;
        }
        catch (Exception ex) when (IsStoreError(ex))
        {
            return false;
        }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (IsStoreError(ex)) { }
            }
        }
    }

    private string FilePath(SavedMoodleAccount account) =>
        Path.Combine(_directory, $"library-{account.Id:N}-{account.Revision:N}.dpapi");

    private static bool IsValidAccount(SavedMoodleAccount? account) =>
        account is not null && account.Id != Guid.Empty && account.Revision != Guid.Empty;

    private static bool IsStoreError(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or SecurityException or CryptographicException or JsonException or
            InvalidOperationException or OverflowException or FormatException or OperationCanceledException or
            TypeLoadException;

    private sealed record StoredLibrary(
        int Format,
        string Site,
        Guid AccountId,
        Guid AccountRevision,
        CourseLibrarySnapshot Snapshot);
}

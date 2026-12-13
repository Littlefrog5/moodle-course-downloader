using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MoodleCourseDownloader.Core;

public sealed record SavedMoodleAccount(Guid Id, Guid Revision, string Username)
{
    public override string ToString() => "SavedMoodleAccount { [protected] }";
}

public sealed record AccountLoadResult(
    SessionLoadStatus Status,
    IReadOnlyList<SavedMoodleAccount> Accounts,
    SavedMoodleAccount? DefaultAccount);

public sealed class AccountStore
{
    private static T DisplayError<T>(string key, Func<string, T> create) where T : Exception
    {
        var message = UiMessage.L(key);
        return message.WithDisplayMessage(create(UiStrings.Render(message)));
    }

    internal const int MaxUsernameLength = 254;
    internal const int MaxPasswordLength = 1024;
    private const int FormatVersion = 1;
    private const int MaxAccounts = 20;
    private const int MaxFileBytes = 1024 * 1024;
    private const int MaxEncryptedPasswordBytes = 8192;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string _filePath;
    private readonly string _mutexName;

    public AccountStore() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MoodleCourseDownloader", "accounts.dpapi")) { }

    public AccountStore(string filePath)
    {
        _filePath = Path.GetFullPath(filePath);
        byte[] key = SHA256.HashData(Encoding.UTF8.GetBytes(_filePath.ToUpperInvariant()));
        _mutexName = $@"Global\MoodleCourseDownloader.AccountStore.{Convert.ToHexString(key)}";
    }

    public AccountLoadResult Load()
    {
        var (status, vault) = ReadVault();
        return new(status, Array.AsReadOnly(vault.Accounts.Select(account => account.Profile).ToArray()),
            FindDefault(vault)?.Profile);
    }

    // A short synchronous lease: callers must dispose on the acquiring thread.
    // This orders a file/library commit against a concurrent default-account change.
    internal IDisposable? TryLeaseDefault(SavedMoodleAccount account)
    {
        var mutex = new Mutex(initiallyOwned: false, _mutexName);
        bool acquired = false, leased = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromMilliseconds(500)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired || FindDefault(ReadVault().Item2)?.Profile != account) return null;
            var lease = new DefaultLease(mutex);
            leased = true;
            return lease;
        }
        finally
        {
            if (!leased)
            {
                if (acquired) mutex.ReleaseMutex();
                mutex.Dispose();
            }
        }
    }

    private sealed class DefaultLease(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            try { mutex.ReleaseMutex(); }
            finally { mutex.Dispose(); }
        }
    }

    public SavedMoodleAccount Add(string username, string password) => Mutate(vault => AddAccount(vault, username, password));

    // Do not change which account is used for automatic sign-in if another process has changed the vault.
    public SavedMoodleAccount SaveSetupCredentials(SavedMoodleAccount? expected, string username, string password) => Mutate(vault =>
    {
        if (expected is null && vault.Accounts.Length == 0)
            return AddAccount(vault, username, password);
        if (expected is not null && FindDefault(vault)?.Profile == expected)
            return UpdateAccount(vault, expected, expected.Username, password);
        throw DisplayError("account.changedReopen", message => new InvalidOperationException(message));
    });

    private static (Vault, SavedMoodleAccount) AddAccount(Vault vault, string username, string password)
    {
        username = NormalizeUsername(username);
        CheckDuplicate(vault, username, exceptId: null);
        if (vault.Accounts.Length >= MaxAccounts)
            throw DisplayError("account.limit", message => new InvalidOperationException(message));

        var profile = new SavedMoodleAccount(Guid.NewGuid(), Guid.NewGuid(), username);
        var stored = new StoredAccount(profile, EncryptPassword(password), []);
        Guid? defaultId = vault.Accounts.Length == 0 ? profile.Id : vault.DefaultId;
        return (vault with { Accounts = [..vault.Accounts, stored], DefaultId = defaultId }, profile);
    }

    public SavedMoodleAccount Update(SavedMoodleAccount expected, string username, string? newPassword) =>
        Mutate(vault => UpdateAccount(vault, expected, username, newPassword));

    private static (Vault, SavedMoodleAccount) UpdateAccount(Vault vault, SavedMoodleAccount expected, string username, string? newPassword)
    {
        StoredAccount current = FindExpected(vault, expected);
        username = NormalizeUsername(username);
        bool usernameChanged = !string.Equals(username, current.Profile.Username, StringComparison.Ordinal);
        if (newPassword is null)
        {
            if (usernameChanged)
                throw DisplayError("account.passwordForRename", message => new ArgumentException(message));
            return (vault, current.Profile);
        }

        CheckDuplicate(vault, username, expected.Id);
        var profile = expected with { Username = username, Revision = Guid.NewGuid() };
        var updated = new StoredAccount(profile, EncryptPassword(newPassword), []);
        return (ReplaceAccount(vault, updated), profile);
    }

    public void Delete(SavedMoodleAccount expected) => Mutate(vault =>
    {
        FindExpected(vault, expected);
        Guid? defaultId = vault.DefaultId == expected.Id ? null : vault.DefaultId;
        // Keep the empty vault so deleting the last account cannot revive a legacy session.
        var updated = vault with
        {
            Accounts = vault.Accounts.Where(account => account.Profile.Id != expected.Id).ToArray(),
            DefaultId = defaultId
        };
        return (updated, true);
    });

    public void SetDefault(SavedMoodleAccount? expected) => Mutate(vault =>
    {
        if (expected is not null)
            FindExpected(vault, expected);
        return (vault.DefaultId == expected?.Id ? vault : vault with { DefaultId = expected?.Id }, true);
    });

    public IReadOnlyList<MoodleCookie> ReadDefaultSession(SavedMoodleAccount expected)
    {
        var (_, vault) = ReadVault();
        StoredAccount? account = FindDefault(vault);
        return account?.Profile == expected ? Array.AsReadOnly(account.Cookies) : [];
    }

    public string? ReadDefaultPassword(SavedMoodleAccount expected)
    {
        var (status, vault) = ReadVault();
        if (status is SessionLoadStatus.Invalid or SessionLoadStatus.Unavailable)
            throw DisplayError("account.cannotReadStore", message => new InvalidOperationException(message));

        StoredAccount? account = FindDefault(vault);
        if (account?.Profile != expected)
            return null;

        byte[] plaintext = Dpapi.Unprotect(account.EncryptedPassword);
        try
        {
            string password = Utf8.GetString(plaintext);
            return IsValidPassword(password) ? password : null;
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    public bool SaveDefaultSession(SavedMoodleAccount expected, IReadOnlyList<MoodleCookie> cookies)
    {
        MoodleCookie[] snapshot = cookies.ToArray();
        if (snapshot.Length == 0 || !AreValidCookies(snapshot))
            throw new ArgumentException("Invalid Moodle session cookies.", nameof(cookies));

        return Mutate(vault =>
        {
            StoredAccount? account = FindDefault(vault);
            if (account?.Profile != expected)
                return (vault, false);
            var updated = account.Cookies.SequenceEqual(snapshot)
                ? vault
                : ReplaceAccount(vault, account with { Cookies = snapshot });
            return (updated, true);
        });
    }

    private T Mutate<T>(Func<Vault, (Vault State, T Result)> change)
    {
        using var mutex = new Mutex(initiallyOwned: false, _mutexName);
        bool acquired = false;
        try
        {
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(2)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
                throw new IOException("The account store is busy.");

            var (status, existing) = ReadVault();
            if (status is SessionLoadStatus.Invalid or SessionLoadStatus.Unavailable)
                throw DisplayError("account.cannotReadStore", message => new InvalidOperationException(message));

            var (updated, result) = change(existing);
            if (!ReferenceEquals(updated, existing))
                WriteVault(updated);
            return result;
        }
        finally
        {
            if (acquired)
                mutex.ReleaseMutex();
        }
    }

    private (SessionLoadStatus, Vault) ReadVault()
    {
        try
        {
            using var file = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= 0 or > MaxFileBytes)
                return (SessionLoadStatus.Invalid, Vault.Empty);

            var ciphertext = new byte[(int)file.Length];
            file.ReadExactly(ciphertext);
            byte[] plaintext = Dpapi.Unprotect(ciphertext);
            try
            {
                Vault? vault = JsonSerializer.Deserialize<Vault>(plaintext);
                return IsValidVault(vault)
                    ? (SessionLoadStatus.Loaded, vault!)
                    : (SessionLoadStatus.Invalid, Vault.Empty);
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return (SessionLoadStatus.Missing, Vault.Empty);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or EndOfStreamException)
        {
            return (SessionLoadStatus.Invalid, Vault.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (SessionLoadStatus.Unavailable, Vault.Empty);
        }
    }

    private void WriteVault(Vault vault)
    {
        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(vault);
        byte[] ciphertext;
        try
        {
            if (plaintext.Length > MaxFileBytes - 4096)
                throw new IOException("The account store exceeds its size limit.");
            ciphertext = Dpapi.Protect(plaintext);
            if (ciphertext.Length > MaxFileBytes)
                throw new IOException("The account store exceeds its size limit.");
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }

        string directory = Path.GetDirectoryName(_filePath)!;
        Directory.CreateDirectory(directory);
        string tempPath = Path.Combine(directory, $"accounts-{Guid.NewGuid():N}.tmp");
        bool ownsTempFile = false;
        try
        {
            using (var file = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTempFile = true;
                file.Write(ciphertext);
                file.Flush(flushToDisk: true);
            }
            File.Move(tempPath, _filePath, overwrite: true);
            ownsTempFile = false;
        }
        finally
        {
            if (ownsTempFile)
            {
                try { File.Delete(tempPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static byte[] EncryptPassword(string password)
    {
        if (!IsValidPassword(password))
            throw DisplayError("account.invalidPassword", message => new ArgumentException(message));

        byte[] plaintext = Utf8.GetBytes(password);
        try { return Dpapi.Protect(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private static string NormalizeUsername(string username)
    {
        username = username.Trim();
        if (!IsValidUsername(username))
            throw DisplayError("account.invalidUsername", message => new ArgumentException(message));
        return username;
    }

    internal static bool IsValidUsername(string? username) =>
        username is { Length: > 0 and <= MaxUsernameLength } &&
        !string.IsNullOrWhiteSpace(username) && !username.Any(char.IsControl);

    internal static bool IsValidPassword(string? password) =>
        password is { Length: > 0 and <= MaxPasswordLength } && !password.Contains('\0');

    private static bool IsValidVault(Vault? vault)
    {
        if (vault is not { Version: FormatVersion, Accounts.Length: <= MaxAccounts } ||
            !string.Equals(vault.Origin, MoodleClient.Origin.AbsoluteUri, StringComparison.Ordinal))
            return false;

        var ids = new HashSet<Guid>();
        var usernames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (StoredAccount? account in vault.Accounts)
        {
            if (account?.Profile is not { } profile || profile.Id == Guid.Empty || profile.Revision == Guid.Empty ||
                !IsValidUsername(profile.Username) || !ids.Add(profile.Id) || !usernames.Add(profile.Username) ||
                account.EncryptedPassword is not { Length: > 0 and <= MaxEncryptedPasswordBytes } ||
                !AreValidCookies(account.Cookies))
                return false;
        }
        return vault.DefaultId is null || ids.Contains(vault.DefaultId.Value);
    }

    private static bool AreValidCookies(MoodleCookie[]? cookies) =>
        cookies is { Length: <= 8 } && cookies.All(MoodleCookieRules.IsValid);

    private static StoredAccount? FindDefault(Vault vault) =>
        vault.Accounts.FirstOrDefault(account => account.Profile.Id == vault.DefaultId);

    private static StoredAccount FindExpected(Vault vault, SavedMoodleAccount expected) =>
        vault.Accounts.FirstOrDefault(account => account.Profile == expected) ??
        throw DisplayError("account.changedReopen", message => new InvalidOperationException(message));

    private static Vault ReplaceAccount(Vault vault, StoredAccount updated) => vault with
    {
        Accounts = vault.Accounts.Select(account => account.Profile.Id == updated.Profile.Id ? updated : account).ToArray()
    };

    private static void CheckDuplicate(Vault vault, string username, Guid? exceptId)
    {
        if (vault.Accounts.Any(account => account.Profile.Id != exceptId &&
                string.Equals(account.Profile.Username, username, StringComparison.OrdinalIgnoreCase)))
            throw DisplayError("account.duplicate", message => new ArgumentException(message));
    }

    private sealed record StoredAccount(SavedMoodleAccount Profile, byte[] EncryptedPassword, MoodleCookie[] Cookies);

    private sealed record Vault(int Version, string Origin, Guid? DefaultId, StoredAccount[] Accounts)
    {
        public static Vault Empty { get; } = new(FormatVersion, MoodleClient.Origin.AbsoluteUri, null, []);
    }
}

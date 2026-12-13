using System.Security.Cryptography;
using System.Text.Json;

namespace MoodleCourseDownloader.Core;

public enum SessionLoadStatus { Missing, Loaded, Invalid, Unavailable }

public sealed record SessionLoadResult(SessionLoadStatus Status, IReadOnlyList<MoodleCookie>? Cookies = null);

public sealed class SessionStore
{
    private const int FormatVersion = 1;
    private const int MaxFileBytes = 64 * 1024;
    private const int MaxCookies = 8;

    public SessionStore() : this(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MoodleCourseDownloader", "session.dpapi")) { }

    public SessionStore(string filePath) => FilePath = Path.GetFullPath(filePath);

    public string FilePath { get; }

    public SessionLoadResult Load()
    {
        try
        {
            using var file = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= 0 or > MaxFileBytes)
                return new(SessionLoadStatus.Invalid);

            var encrypted = new byte[(int)file.Length];
            file.ReadExactly(encrypted);
            byte[] plaintext = Dpapi.Unprotect(encrypted);
            try
            {
                var session = JsonSerializer.Deserialize<StoredSession>(plaintext);
                if (session is null || session.Version != FormatVersion ||
                    !string.Equals(session.Origin, MoodleClient.Origin.AbsoluteUri, StringComparison.Ordinal) ||
                    !HasValidCookies(session.Cookies))
                    return new(SessionLoadStatus.Invalid);

                return new(SessionLoadStatus.Loaded, session.Cookies);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(SessionLoadStatus.Missing);
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or EndOfStreamException)
        {
            return new(SessionLoadStatus.Invalid);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(SessionLoadStatus.Unavailable);
        }
    }

    public void Save(IReadOnlyList<MoodleCookie> cookies)
    {
        var snapshot = cookies.ToArray();
        if (!HasValidCookies(snapshot))
            throw new ArgumentException("Invalid Moodle session cookies.", nameof(cookies));

        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(
            new StoredSession(FormatVersion, MoodleClient.Origin.AbsoluteUri, snapshot));
        byte[] encrypted;
        try
        {
            if (plaintext.Length > MaxFileBytes / 2)
                throw new ArgumentException("Moodle session exceeds the storage limit.", nameof(cookies));
            encrypted = Dpapi.Protect(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        string directory = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(directory);
        string tempFile = Path.Combine(directory, $"session-{Guid.NewGuid():N}.tmp");
        bool ownsTempFile = false;
        try
        {
            using (var file = new FileStream(tempFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTempFile = true;
                file.Write(encrypted);
                file.Flush(flushToDisk: true);
            }
            File.Move(tempFile, FilePath, overwrite: true);
            ownsTempFile = false;
        }
        finally
        {
            if (ownsTempFile)
            {
                try { File.Delete(tempFile); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static bool HasValidCookies(MoodleCookie[]? cookies) =>
        cookies is { Length: > 0 and <= MaxCookies } && cookies.All(MoodleCookieRules.IsValid);

    private sealed record StoredSession(int Version, string Origin, MoodleCookie[] Cookies);
}

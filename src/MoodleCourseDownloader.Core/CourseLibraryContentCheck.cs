using System.Security.Cryptography;

namespace MoodleCourseDownloader.Core;

public sealed record CourseLibraryLocalStamp(long Length, DateTime LastWriteUtc, DateTime CreationUtc)
{
    internal static CourseLibraryLocalStamp Read(string directory, string path)
    {
        if (!CourseLibraryPaths.IsInDirectory(path, directory)) throw new IOException("Invalid local candidate path.");
        CourseLibraryFileSystem.CheckDirectory(directory, create: false);
        CourseLibraryFileSystem.EnsureRegularFile(path);
        var file = new FileInfo(path);
        return new(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
    }
}

public enum CourseLibraryContentStatus { Same, Different, TooLarge, TimedOut, Unavailable, Changed, Cancelled }

public sealed record CourseLibraryContentCheckResult(CourseLibraryContentStatus Status, MoodleFileVersion? Version = null);

public static class CourseLibraryContentCheck
{
    public const int MaxBytes = 32 * 1024 * 1024;
    internal static readonly TimeSpan Deadline = TimeSpan.FromSeconds(20);

    public static bool LocalStampIsCurrent(CourseLibraryFileState state)
    {
        if (state is not { Directory: { } directory, Path: { } path, NameVariantStamp: { } stamp }) return false;
        try { return CourseLibraryLocalStamp.Read(directory, path) == stamp; }
        catch (Exception error) when (CourseLibraryFileSystem.IsPathError(error)) { return false; }
    }

    public static async Task<CourseLibraryContentCheckResult> CompareAsync(MoodleClient client,
        BatchDownloadPreviewItem item, CourseLibraryFileState state, IReadOnlyList<MoodleCookie> cookies,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (item.PendingMetadata || item.SelectionKey != state.Key || item.ActivityId <= 0 ||
            state is not { Status: CourseLibraryFileStatus.NameVariant, Path: { } path, NameVariantStamp: { } stamp })
            return new(CourseLibraryContentStatus.Unavailable);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(Deadline);
        var reading = timeout.Token;
        try
        {
            if (!LocalStampIsCurrent(state)) return new(CourseLibraryContentStatus.Changed);
            if (stamp.Length > MaxBytes || state.RemoteVersion?.ContentLength > MaxBytes)
                return new(CourseLibraryContentStatus.TooLarge);

            string? local;
            await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
                local = await ReadHashAsync(stream, stream.Length, reading).ConfigureAwait(false);
            if (local is null) return new(CourseLibraryContentStatus.TooLarge);
            if (!LocalStampIsCurrent(state)) return new(CourseLibraryContentStatus.Changed);

            var remote = await client.FingerprintCourseFileAsync(item, cookies, reading).ConfigureAwait(false);
            reading.ThrowIfCancellationRequested();
            if (remote.ContentTooLarge) return new(CourseLibraryContentStatus.TooLarge);
            if (remote.Status != ProbeStatus.Success || remote.ContentSha256 is null)
                return new(CourseLibraryContentStatus.Unavailable);
            var observed = CourseLibraryInspector.WithActivity(remote.Version, item.ActivityRevision);
            if (!LocalStampIsCurrent(state) || !string.Equals(remote.FileName, item.FileName, StringComparison.OrdinalIgnoreCase) ||
                SignalsChanged(state.RemoteVersion, observed))
                return new(CourseLibraryContentStatus.Changed);

            return new(local == remote.ContentSha256 ? CourseLibraryContentStatus.Same : CourseLibraryContentStatus.Different, observed);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            return new(CourseLibraryContentStatus.TimedOut);
        }
        catch (Exception error) when (CourseLibraryFileSystem.IsPathError(error))
        {
            return new(CourseLibraryContentStatus.Unavailable);
        }
    }

    private static bool SignalsChanged(MoodleFileVersion? expected, MoodleFileVersion? observed) => expected is not null &&
        (expected.StrongETag is { } tag && observed?.StrongETag != tag ||
         Differs(expected.ContentLength, observed?.ContentLength) ||
         Differs(expected.ResourceRevision, observed?.ResourceRevision) ||
         Differs(expected.LastModified, observed?.LastModified));

    private static bool Differs<T>(T? first, T? second) where T : struct =>
        first is { } a && second is { } b && !EqualityComparer<T>.Default.Equals(a, b);

    internal static async Task<string?> ReadHashAsync(Stream stream, long? length, CancellationToken token)
    {
        if (length > MaxBytes) return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[81920];
        int total = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            // If size was not declared, do not read a byte past the budget just to test EOF.
            if (total == MaxBytes && length is null) return null;
            if (total == MaxBytes) break;
            int count = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, MaxBytes - total)), token)
                .ConfigureAwait(false);
            if (count == 0) break;
            total += count;
            hash.AppendData(buffer.AsSpan(0, count));
        }
        if (length is not null && length != total) throw new IOException("Incomplete file content.");
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}

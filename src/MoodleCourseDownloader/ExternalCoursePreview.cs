using System.ComponentModel;
using System.Diagnostics;
using MoodleCourseDownloader.Core;
using static MoodleCourseDownloader.Core.UiMessage;

namespace MoodleCourseDownloader;

internal sealed class ExternalCoursePreview
{
    private const string Prefix = "mcd-preview-";
    private const string OwnerStream = ":MoodleCourseDownloaderPreview";
    private const string OwnerMark = "MoodleCourseDownloader preview v1";
    private readonly string _directory;
    private readonly Action<ProcessStartInfo> _start;
    private int _cleaned;

    internal ExternalCoursePreview(string? directory = null, Action<ProcessStartInfo>? start = null)
    {
        _directory = Path.GetFullPath(directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MoodleCourseDownloader", "ExternalPreviews"));
        _start = start ?? (info => Process.Start(info)?.Dispose());
    }

    internal async Task<UiMessage?> OpenAsync(MoodleCourseFileResult file, CoursePreviewApplication application,
        Func<bool> isCurrent, CancellationToken token)
    {
        if (file.PreviewTooLarge)
            return L("preview.externalLimit");
        if (file is not { Status: ProbeStatus.Success, PreviewBytes: { Length: > 0 and <= 32 * 1024 * 1024 } bytes,
                         PreviewExtension: { } extension } || extension != CoursePreviewApplication.ExtensionFor(file.FileName))
            return L("preview.externalUnsupported");

        bool custom = application.Mode == CoursePreviewMode.Custom;
        if (custom && (!CoursePreviewApplication.IsExecutablePath(application.ExecutablePath) ||
            !File.Exists(application.ExecutablePath)))
            return L("preview.externalAppMissing");

        bool ownsCopy = false;
        bool delivered = false;
        string outputExtension = Path.GetExtension(file.FileName)!.ToLowerInvariant(); // Preserve .jpeg for Windows association.
        string path = Path.Combine(_directory, $"{Prefix}{Guid.NewGuid():N}{outputExtension}");
        try
        {
            await Task.Run(async () =>
            {
                CheckDirectoryTree(_directory);
                Directory.CreateDirectory(_directory);
                CheckDirectoryTree(_directory);
                if (Interlocked.Exchange(ref _cleaned, 1) == 0)
                    CleanExpiredCopies();
                token.ThrowIfCancellationRequested();
                await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    81920, FileOptions.Asynchronous))
                {
                    ownsCopy = true;
                    await stream.WriteAsync(bytes, token).ConfigureAwait(false);
                }
                // Keep Protected View available, without attaching a source URL or other session data.
                await File.WriteAllTextAsync(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", token)
                    .ConfigureAwait(false);
                await File.WriteAllTextAsync(path + OwnerStream, OwnerMark, token).ConfigureAwait(false);
            }, token);

            var start = custom
                ? new ProcessStartInfo(application.ExecutablePath!)
                    { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(application.ExecutablePath!)! }
                : new ProcessStartInfo(path) { UseShellExecute = true, Verb = "open", ErrorDialog = false };
            if (custom) start.ArgumentList.Add(path);
            token.ThrowIfCancellationRequested();
            if (!isCurrent()) return null;
            _start(start);
            delivered = true;
            return custom ? L("preview.openedCustom") : L("preview.openedDefault");
        }
        catch (Win32Exception ex) when (!custom && ex.NativeErrorCode == 1155)
        {
            return L("preview.noWindowsAssociation");
        }
        catch (Win32Exception ex)
        {
            return L("preview.externalWindowsError", ex.NativeErrorCode);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return L("preview.externalCopyError");
        }
        finally
        {
            if (ownsCopy && !delivered)
            {
                try { File.Delete(path); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static void CheckDirectoryTree(string directory)
    {
        for (string? part = directory; part is not null; part = Path.GetDirectoryName(part))
        {
            try
            {
                if ((File.GetAttributes(part) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw new IOException("The preview store must be a normal local directory.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private void CleanExpiredCopies()
    {
        DateTime cutoff = DateTime.UtcNow.AddDays(-7);
        try
        {
            foreach (string path in Directory.EnumerateFiles(_directory, Prefix + "*"))
            {
                string name = Path.GetFileNameWithoutExtension(path);
                if (!name.StartsWith(Prefix, StringComparison.Ordinal) || name.Length != Prefix.Length + 32 ||
                    !Guid.TryParseExact(name.AsSpan(Prefix.Length), "N", out _) || CoursePreviewApplication.ExtensionFor(path) is null)
                    continue;
                try
                {
                    var info = new FileInfo(path);
                    if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 || info.LastWriteTimeUtc >= cutoff)
                        continue;
                    using (var marker = new FileStream(path + OwnerStream, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        if (marker.Length != OwnerMark.Length) continue;
                        using var reader = new StreamReader(marker);
                        if (reader.ReadToEnd() != OwnerMark) continue;
                    }
                    // An exclusive delete-on-close handle also checks whether the file is locked.
                    using var unused = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 4096, FileOptions.DeleteOnClose);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

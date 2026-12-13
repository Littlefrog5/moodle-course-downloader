using System.Security;

namespace MoodleCourseDownloader.Core;

public enum DeepOrganizeReadState { Missing, Busy, Unsafe, Invalid, Ready }
public sealed record DeepOrganizeRead<T>(DeepOrganizeReadState State, T? Value = null, string? Issue = null) where T : class;

public static class DeepOrganizeExchange
{
    public static DeepOrganizeRead<DeepOrganizeStatus> ReadStatus(string jobDirectory, DeepOrganizeManifest manifest) =>
        Read(jobDirectory, "status.json", DeepOrganizeProtocol.MaxStatusBytes, bytes => DeepOrganizeProtocol.ParseStatus(bytes, manifest));

    public static DeepOrganizeRead<DeepOrganizeResult> ReadResult(string jobDirectory, DeepOrganizeManifest manifest) =>
        Read(jobDirectory, "result.json", DeepOrganizeProtocol.MaxResultBytes, bytes => DeepOrganizeProtocol.ParseResult(bytes, manifest));

    public static DeepOrganizeRead<DeepOrganizeResult> ImportResult(string path, DeepOrganizeManifest manifest)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase))
                return new(DeepOrganizeReadState.Unsafe);
            string full = Path.GetFullPath(path);
            return Read(Path.GetDirectoryName(full)!, Path.GetFileName(full), DeepOrganizeProtocol.MaxResultBytes,
                bytes => DeepOrganizeProtocol.ParseResult(bytes, manifest));
        }
        catch (Exception error) when (IsFileError(error)) { return new(DeepOrganizeReadState.Unsafe); }
    }

    internal static bool IsFileError(Exception error) => CourseLibraryFileSystem.IsPathError(error) || error is SecurityException;

    private static DeepOrganizeRead<T> Read<T>(string directory, string leaf, int maximum, Func<ReadOnlyMemory<byte>, T> parse) where T : class
    {
        string path;
        try
        {
            if (string.IsNullOrEmpty(leaf) || leaf.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return new(DeepOrganizeReadState.Unsafe);
            CourseLibraryFileSystem.CheckDirectory(directory, create: false);
            path = Path.Combine(directory, leaf);
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.Device)) != 0)
                return new(DeepOrganizeReadState.Unsafe);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return new(DeepOrganizeReadState.Missing); }
        catch (Exception error) when (IsFileError(error)) { return new(DeepOrganizeReadState.Unsafe); }

        try
        {
            // Read one handle, even if the agent atomically replaces the directory entry during this read.
            // Deny in-place writers while open; do not concatenate a newer snapshot to a partial read.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, FileOptions.SequentialScan);
            if (stream.Length > maximum) return new(DeepOrganizeReadState.Invalid, Issue: "deep.protocol.size");
            byte[] buffer = new byte[maximum + 1];
            int count = stream.ReadAtLeast(buffer, buffer.Length, false);
            if (count > maximum) return new(DeepOrganizeReadState.Invalid, Issue: "deep.protocol.size");
            return new(DeepOrganizeReadState.Ready, parse(buffer.AsMemory(0, count)));
        }
        catch (InvalidDataException error) { return new(DeepOrganizeReadState.Invalid, Issue: error.Message); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return new(DeepOrganizeReadState.Missing); }
        catch (IOException) { return new(DeepOrganizeReadState.Busy); }
        catch (Exception error) when (IsFileError(error)) { return new(DeepOrganizeReadState.Unsafe); }
    }
}

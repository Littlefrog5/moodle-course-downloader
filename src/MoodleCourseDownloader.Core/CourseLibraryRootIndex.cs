namespace MoodleCourseDownloader.Core;

// Per inspection, not persistent. Include only names the course catalog could use.
internal sealed class CourseLibraryRootIndex
{
    private const int MaxEntries = 100_000;
    private static readonly EnumerationOptions Entries = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = false
    };
    private readonly Dictionary<string, List<string>> _files = new(StringComparer.OrdinalIgnoreCase);
    internal bool Complete { get; private set; } = true;

    internal IEnumerable<string> Paths(string name) => _files.TryGetValue(name, out var paths) ? paths : [];

    internal static CourseLibraryRootIndex Read(string root, IReadOnlySet<string> courseRoots,
        IReadOnlySet<string> names, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var index = new CourseLibraryRootIndex();
        try
        {
            CourseLibraryFileSystem.CheckDirectory(root, create: false);
            if (!CourseLibraryFileSystem.Exists(root)) return index;
        }
        catch (Exception error) when (CourseLibraryFileSystem.IsPathError(error))
        {
            index.Complete = false;
            return index;
        }

        var remaining = new Stack<string>();
        remaining.Push(root);
        int visited = 0;
        while (remaining.TryPop(out string? directory))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                // Recheck before descending in case the directory changed after enumeration.
                var attributes = File.GetAttributes(directory);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                {
                    index.Complete = false;
                    continue;
                }
                foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", Entries))
                {
                    token.ThrowIfCancellationRequested();
                    if (++visited > MaxEntries)
                    {
                        index.Complete = false;
                        return index;
                    }
                    if (entry is DirectoryInfo)
                    {
                        // A nested, separately configured course owns its own subtree.
                        if (!courseRoots.Contains(entry.FullName)) remaining.Push(entry.FullName);
                    }
                    else if (names.Contains(entry.Name))
                    {
                        if (!index._files.TryGetValue(entry.Name, out var paths)) index._files.Add(entry.Name, paths = []);
                        paths.Add(entry.FullName);
                    }
                }
            }
            catch (Exception error) when (CourseLibraryFileSystem.IsPathError(error))
            {
                index.Complete = false;
            }
        }
        return index;
    }
}

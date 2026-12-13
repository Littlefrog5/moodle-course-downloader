using System.Security.Cryptography;
using MoodleCourseDownloader.Core;

internal static class ReviewPreviewTests
{
    private static readonly byte[] Original = "%PDF-1.4\nfixture original"u8.ToArray();
    private static readonly byte[] Edited = "%PDF-1.4\nfixture with edits"u8.ToArray();

    internal static IEnumerable<(string Name, Func<Task> Test)> Cases =>
    [
        ("preview reads user-edited bytes without touching the baseline", RecordedLocalEditAsync),
        ("preview requires an unambiguous filename from a configured location", ConfiguredFilenameAsync),
        ("preview bounds local reads and handles missing, unsupported and cancelled files", ReadLimitsAsync),
        ("preview indexes a temporary destination per account without a new baseline", TemporaryIndexAsync)
    ];

    private static async Task RecordedLocalEditAsync()
    {
        using var temp = new TestFiles();
        var file = Item(91);
        var library = new CourseLibraryState();
        string path = Path.Combine(temp.Path, "Lecture locally named.pdf");
        await File.WriteAllBytesAsync(path, Edited);
        var baseline = new CourseLibraryFileRecord(file.SelectionKey, temp.Path, path, new(StrongETag: "\"old\""),
            Convert.ToHexString(SHA256.HashData(Original)));
        Check(library.RecordFile(baseline), "Formal record fixture.");
        var snapshot = library.Capture();
        var result = await CourseLibraryPreview.ReadLocalAsync(snapshot, file, null);
        Check(result?.PreviewExtension == ".pdf" && result.PreviewBytes!.SequenceEqual(Edited), "Read the actual edited file.");
        Check((await File.ReadAllBytesAsync(path)).SequenceEqual(Edited) && ReferenceEquals(snapshot, library.Capture()) &&
            snapshot.Files.Single().Version == baseline.Version, "Preview must not modify the original or its baseline.");
    }

    private static async Task ConfiguredFilenameAsync()
    {
        using var temp = new TestFiles();
        var file = Item(91);
        var other = Item(92);
        var library = new CourseLibraryState();
        Check(library.AddCategory(426, "Independent reading", out var custom), "Custom category fixture.");
        Check(library.SetCategoryDirectory(426, custom.Id, temp.Path) && library.SetCategoryDirectory(426, "Lecture", temp.Path) &&
            library.SetOverrides(new Dictionary<string, string?> { [file.SelectionKey] = custom.Id }), "Custom target fixture.");
        string path = Path.Combine(temp.Path, file.FileName);
        await File.WriteAllBytesAsync(path, Original);
        var snapshot = library.Capture();
        var full = new BatchDownloadPreview([file], [], 0);
        Check((await CourseLibraryPreview.ReadLocalAsync(snapshot, file, full))?.PreviewBytes?.SequenceEqual(Original) == true,
            "A unique filename in an explicitly configured custom category should be readable.");
        Check(await CourseLibraryPreview.ReadLocalAsync(snapshot, file, full with { Files = [file, other] }) is null &&
            await CourseLibraryPreview.ReadLocalAsync(snapshot, file, full with { ProvisionalFiles = [other with { PendingMetadata = true }] }) is null &&
            await CourseLibraryPreview.ReadLocalAsync(snapshot, file, null) is null, "Do not guess a known or possible collision.");
        Check(library.RecordObservations([new(file.SelectionKey, temp.Path, path, new(StrongETag: "\"observed\""), null)]), "Observation fixture.");
        Check(await CourseLibraryPreview.ReadLocalAsync(library.Capture(), file, full with { Files = [file, other] }) is null,
            "An observation alone does not disambiguate two same-name course files.");
        Check(library.RecordTemporaryDownloads([new(other.SelectionKey, path)]), "Owner fixture.");
        Check(await CourseLibraryPreview.ReadLocalAsync(library.Capture(), file, full) is null, "A path recorded for another key cannot be borrowed.");
    }

    private static async Task ReadLimitsAsync()
    {
        using var temp = new TestFiles();
        var file = Item(91);
        string path = Path.Combine(temp.Path, file.FileName);
        var library = new CourseLibraryState();
        Check(library.RecordTemporaryDownloads([new(file.SelectionKey, path)]), "Index fixture.");
        var snapshot = library.Capture();
        Check(await CourseLibraryPreview.ReadLocalAsync(snapshot, file, null) is null, "Missing file is a miss.");
        await File.WriteAllTextAsync(path, "not a supported format");
        var unsupported = await CourseLibraryPreview.ReadLocalAsync(snapshot, file, null);
        Check(unsupported is { Status: ProbeStatus.Success, PreviewBytes: null, PreviewTooLarge: false }, "Verify bytes, not just extension.");
        await using (var output = new FileStream(path, FileMode.Create))
        {
            await output.WriteAsync(Original);
            output.SetLength(32 * 1024 * 1024 + 1);
        }
        Check(await CourseLibraryPreview.ReadLocalAsync(snapshot, file, null) is { PreviewTooLarge: true, PreviewBytes: null },
            "A large local preview is not loaded into memory.");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        try { await CourseLibraryPreview.ReadLocalAsync(snapshot, file, null, cancel.Token); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException("Cancelled preview ran.");
    }

    private static async Task TemporaryIndexAsync()
    {
        using var temp = new TestFiles();
        var accounts = new AccountStore(Path.Combine(temp.Path, "accounts.dpapi"));
        accounts.Add("fixture-preview-one", "test-only password 1");
        accounts.Add("fixture-preview-two", "test-only password 2");
        var first = accounts.Load().Accounts.Single(account => account.Username == "fixture-preview-one");
        var other = accounts.Load().Accounts.Single(account => account.Username == "fixture-preview-two");
        var store = new CourseLibraryStore(Path.Combine(temp.Path, "library"));
        string path = Path.Combine(temp.Path, "Lecture 91 (2).pdf");
        await File.WriteAllBytesAsync(path, Edited);
        var file = Item(91);
        var state = new CourseLibraryState(persist: snapshot => store.Save(first, snapshot));
        Check(state.RecordTemporaryDownloads([new(file.SelectionKey, path)]), "Record the actual numbered destination.");
        var reopened = store.Load(first)!;
        Check(reopened.Files.Count == 0 && reopened.TemporaryDownloads.Single().Path == path && store.Load(other) is null &&
            store.Load(first with { Revision = Guid.NewGuid() }) is null, "No new version baseline or another identity's path.");
        Check((await CourseLibraryPreview.ReadLocalAsync(reopened, file, null))?.PreviewBytes?.SequenceEqual(Edited) == true,
            "A restart can read the numbered file using the stable key.");
        Check(!state.RecordTemporaryDownloads([new(file.SelectionKey, "relative.pdf")]), "Reject unsafe paths.");
        Check(state.RecordTemporaryDownloads([new(Item(92).SelectionKey, path)]) && state.Capture().TemporaryDownloads.Count == 1 &&
            await CourseLibraryPreview.ReadLocalAsync(state.Capture(), file, null) is null,
            "Reusing a path for a newer formal save invalidates the old owner.");
    }

    private static BatchDownloadPreviewItem Item(long activity) => new((int)activity, "Example", "Week 1", null,
        "Lecture 91", "Lecture 91.pdf", CourseMaterialClassifier.Assess("Example",
            new(activity, "Lecture 91", "resource", MoodleClient.CoursePageUri(activity)),
            "Week 1", "Lecture 91.pdf", null))
        { CourseId = 426, ActivityId = activity, SelectionKey = $"426:{activity}" };

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }

    private sealed class TestFiles : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("moodle-preview-core-");
        internal string Path => _directory.FullName;

        public void Dispose()
        {
            var temp = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(System.IO.Path.GetTempPath()));
            if (!string.Equals(_directory.Parent?.FullName, temp, StringComparison.OrdinalIgnoreCase) ||
                !_directory.Name.StartsWith("moodle-preview-core-", StringComparison.Ordinal))
                throw new InvalidOperationException("Unexpected test directory.");
            _directory.Delete(recursive: true);
        }
    }
}

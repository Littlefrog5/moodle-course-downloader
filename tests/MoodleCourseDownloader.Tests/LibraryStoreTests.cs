using MoodleCourseDownloader.Core;

internal static class LibraryStoreTests
{
    internal static IEnumerable<(string Name, Func<Task> Test)> Cases =>
    [
        ("course library defaults and custom categories", BuiltinsAndCustomCategories),
        ("course library paths reject invalid names and escapes", DirectoryValidation),
        ("course library state persists overrides and keeps session changes after write failure", StateMutations),
        ("course library observations preserve saved file history", ObservationHistory),
        ("course library storage survives reopen and isolates account revisions", StoreIsolationAndReopen)
    ];

    private static Task BuiltinsAndCustomCategories()
    {
        CourseLibrarySnapshot empty = CourseLibrarySnapshot.Empty;
        CourseLibraryCourse course = empty.GetCourse(426);
        CheckEqual(426L, course.CourseId);
        CheckEqual(5, course.Categories.Count);
        foreach (CourseMaterialCategory value in Enum.GetValues<CourseMaterialCategory>())
        {
            string id = value.ToString();
            CheckEqual(id, empty.FindCategory(426, id)?.Name);
        }

        var state = new CourseLibraryState();
        Check(state.AddCategory(426, "Exam Review", out CourseLibraryCategory custom),
            "A valid custom category should be added.");
        Check(custom.Id.StartsWith("custom-", StringComparison.Ordinal), "A custom category must use its custom ID prefix.");
        CheckEqual(39, custom.Id.Length);
        Check(custom.Id[7..].All(character =>
                character is >= '0' and <= '9' or >= 'a' and <= 'f'),
            "The custom category ID should end in 32 lowercase hexadecimal characters.");
        Check(!state.AddCategory(426, "exam review", out _), "Category names must be unique without case sensitivity.");

        Check(state.SetRoot(426, TemporaryDirectory()), "A course root should be accepted.");
        string? resolved = state.Capture().ResolveDirectory(426, custom.Id);
        CheckEqual(Path.Combine(state.Capture().GetCourse(426).RootDirectory!, custom.Name), resolved);

        Check(state.SetCategoryDirectory(426, custom.Id, Path.Combine(Path.GetTempPath(), "explicit-library-dir")),
            "An explicit category directory should be accepted.");
        CheckEqual(
            CourseLibraryPaths.NormalizeDirectory(Path.Combine(Path.GetTempPath(), "explicit-library-dir")),
            state.Capture().ResolveDirectory(426, custom.Id));
        return Task.CompletedTask;
    }

    private static Task DirectoryValidation()
    {
        Check(CourseLibraryPaths.IsValidCategoryName("Lecture Notes"), "Ordinary names should be accepted.");
        foreach (string invalid in new[] { "", ".", "..", "CON", "con.pdf", "LPT1", "bad/name", "bad\\name", "bad?", "trailing.", "trailing " })
            Check(!CourseLibraryPaths.IsValidCategoryName(invalid), $"Invalid category name was accepted: {invalid}");
        Check(!CourseLibraryPaths.IsValidCategoryName(new string('x', 77)), "Names longer than 76 characters must be rejected.");

        string root = TemporaryDirectory();
        string direct = Path.Combine(root, "file.pdf");
        string nested = Path.Combine(root, "sub", "file.pdf");
        Check(CourseLibraryPaths.IsInDirectory(direct, root), "A direct child file should be inside the directory.");
        Check(!CourseLibraryPaths.IsInDirectory(nested, root), "A nested path is not a direct child file.");
        Check(!CourseLibraryPaths.IsInDirectory(Path.Combine(root, "..", "escape.pdf"), root),
            "A normalized path that escapes the directory must be rejected.");
        CheckThrows<ArgumentException>(() => CourseLibraryPaths.NormalizeDirectory(@"\\?\C:\device-path"));
        CheckThrows<ArgumentException>(() => CourseLibraryPaths.NormalizeDirectory("relative\\path"));
        return Task.CompletedTask;
    }

    private static Task StateMutations()
    {
        const long courseId = 426;
        var state = new CourseLibraryState();
        Check(state.AddCategory(courseId, "Reference", out CourseLibraryCategory custom), "The category should be added.");
        Check(state.SetOverrides(new Dictionary<string, string?> { ["426:activity-file"] = custom.Id }),
            "A valid override should be accepted.");
        CheckEqual(custom.Id, state.Capture().CategoryId("activity-file", courseId, CourseMaterialCategory.Others));
        Check(!state.SetOverrides(new Dictionary<string, string?> { ["427:activity-file"] = custom.Id }),
            "A custom category from another course must not be assigned.");
        Check(state.SetOverrides(new Dictionary<string, string?> { ["426:activity-file"] = null }),
            "An override can be revoked with null.");
        CheckEqual(nameof(CourseMaterialCategory.Others),
            state.Capture().CategoryId("activity-file", courseId, CourseMaterialCategory.Others));
        Check(!state.SetOverrides(new Dictionary<string, string?> { ["invalid-prefix"] = "Others" }),
            "Override keys must begin with a positive course ID.");

        var failedPersistence = new CourseLibraryState(persist: _ => false);
        string root = TemporaryDirectory();
        Check(!failedPersistence.SetRoot(courseId, root), "A persistence failure should be returned to the caller.");
        CheckEqual(CourseLibraryPaths.NormalizeDirectory(root),
            failedPersistence.Capture().GetCourse(courseId).RootDirectory);
        Check(!failedPersistence.Persistent, "A failed persistence callback should clear Persistent.");
        Check(new CourseLibraryState().SetRoot(courseId, root),
            "Without a persistence callback, an in-session mutation succeeds.");
        return Task.CompletedTask;
    }

    private static Task ObservationHistory()
    {
        string directory = TemporaryDirectory();
        string savedPath = Path.Combine(directory, "saved.pdf");
        string changedPath = Path.Combine(directory, "renamed.pdf");
        var state = new CourseLibraryState();
        var firstObservation = new CourseLibraryFileRecord(
            "activity-1:file-1",
            directory,
            savedPath,
            null,
            null);
        Check(state.RecordObservations([firstObservation]), "The first observation should be recorded as an unverified baseline.");
        CheckEqual<string?>(null, state.Capture().FindFile(firstObservation.Key, directory)?.Sha256);
        Check(!state.RecordObservations([firstObservation with { Sha256 = new string('a', 64) }]),
            "Observations cannot claim a downloaded SHA-256.");

        string sha = new string('a', 64);
        Check(state.RecordFile(firstObservation with { Sha256 = sha }), "A saved file with a SHA-256 should be recorded.");
        var laterObservation = firstObservation with
        {
            Path = changedPath,
            Version = new MoodleFileVersion(StrongETag: "\"v2\"")
        };
        Check(state.RecordObservations([laterObservation]), "A missing version can be supplemented from an observation.");
        CourseLibraryFileRecord preserved = state.Capture().FindFile(firstObservation.Key, directory)!;
        CheckEqual(sha, preserved.Sha256);
        CheckEqual(savedPath, preserved.Path);
        CheckEqual("\"v2\"", preserved.Version?.StrongETag);

        var conflicting = new CourseLibraryFileRecord("another-key", directory, savedPath, null, null);
        Check(!state.RecordObservations([conflicting]),
            "Two different keys must not declare the same path.");
        CheckEqual(1, state.Capture().Files.Count);
        Check(state.Capture().FindFile(firstObservation.Key, directory.ToUpperInvariant()) is not null,
            "Directory lookup should ignore case.");
        return Task.CompletedTask;
    }

    private static Task StoreIsolationAndReopen()
    {
        string directory = TemporaryDirectory();
        try
        {
            var firstAccount = new SavedMoodleAccount(Guid.NewGuid(), Guid.NewGuid(), "fixture-a");
            var otherAccount = new SavedMoodleAccount(Guid.NewGuid(), Guid.NewGuid(), "fixture-b");
            var newRevision = firstAccount with { Revision = Guid.NewGuid() };
            var store = new CourseLibraryStore(directory);
            var state = new CourseLibraryState();
            Check(state.AddCategory(426, "Local Archive", out _), "The fixture snapshot should be changed.");
            CourseLibrarySnapshot snapshot = state.Capture();
            Check(store.Save(firstAccount, snapshot), "The fixture account snapshot should save.");

            var reopened = new CourseLibraryStore(directory);
            CourseLibrarySnapshot? loaded = reopened.Load(firstAccount);
            Check(loaded is not null, "A new store instance should reopen the saved library.");
            CheckEqual("Local Archive", loaded!.FindCategory(426,
                loaded.GetCourse(426).Categories.Last().Id)?.Name);
            Check(reopened.Load(otherAccount) is null, "Another account must not load this library.");
            Check(reopened.Load(newRevision) is null, "A changed account revision must not load the old library.");

            string filePath = Directory.GetFiles(directory, "*.dpapi").Single();
            byte[] savedBytes = File.ReadAllBytes(filePath);
            using (var canceled = new CancellationTokenSource())
            {
                canceled.Cancel();
                Check(!store.Save(firstAccount, CourseLibrarySnapshot.Empty, canceled.Token),
                    "A canceled write should report failure.");
            }
            Check(savedBytes.SequenceEqual(File.ReadAllBytes(filePath)),
                "A failed write must preserve the prior account file.");

            File.WriteAllBytes(filePath, [0x43, 0x4f, 0x52, 0x52, 0x55, 0x50, 0x54]);
            Check(reopened.Load(firstAccount) is null, "Corrupt persisted bytes should be rejected.");
            return Task.CompletedTask;
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static string TemporaryDirectory()
    {
        return Path.Combine(Path.GetTempPath(), $"moodle-library-test-{Guid.NewGuid():N}");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void CheckEqual<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected <{expected}> but was <{actual}>.");
    }

    private static void CheckThrows<TException>(Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }
}

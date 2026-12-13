using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using MoodleCourseDownloader.Core;

internal static class ReviewMatchingTests
{
    private const long CourseId = 13601;
    private static readonly byte[] Original = "%PDF-1.6\noriginal fixture"u8.ToArray();
    private static readonly byte[] Annotated = "%PDF-1.6\nlocally annotated fixture"u8.ToArray();
    private static readonly MoodleCookie[] Cookies = [new("MoodleSession", "moodle-matching-fixture", "/", null, true)];

    internal static IEnumerable<(string Name, Func<Task> Test)> Cases =>
    [
        ("CST207 exact Part 1 and differently named Parts 2–3 and Tutorial 4 share inspection and preview", AuditedNamesAsync),
        ("matching ignores other directories, extensions, unrelated titles and unconfirmed semesters", RestrictedNamesAsync),
        ("ambiguous candidates and incomplete selected lists never claim, preview or auto-download a file", AmbiguousNamesAsync),
        ("an assigned category only decides where missing files are saved, not where existing files are found", RootMatchesAsync),
        ("course-root matches with multiple candidates, claims or incomplete lists never become transfers", RootAmbiguityAsync),
        ("a course-root search keeps other courses out and recognizes its own recorded numbered download", RootBoundariesAsync),
        ("content comparison preserves annotations and never creates a replace decision or baseline", ReadOnlyVerificationAsync),
        ("filename verification honors stream cap, failures, cancellation and changed local/remote signals", LimitsAndInvalidationAsync),
        ("idle verification defaults off and persists independently of the startup filter", PreferencesAsync)
    ];

    private static async Task AuditedNamesAsync()
    {
        using var disk = new TestLibrary();
        var files = new[] { Part(1), Part(2), Part(3), Tutorial() };
        string[] paths = [disk.Put("Lecture", files[0].FileName), disk.Put("Lecture", PartName(2, " ")),
            disk.Put("Lecture", PartName(3, " ")), disk.Put("Tutorial", "CST207 Tutorial 4.pdf")];
        var scope = Scope(files);
        var states = Inspect(disk, files, scope);
        Check(states[0].Status == CourseLibraryFileStatus.ExistingUnknown && states.Skip(1).All(state =>
            state is { Status: CourseLibraryFileStatus.NameVariant, NameVariantStamp: not null, Record: null } && state.Plan() is null),
            "Part 1 is exact; only the three false misses are name variants.");
        Check(states.Select(state => state.Path).SequenceEqual(paths), "Each row points to the exact on-disk spelling.");
        Check(!CourseLibraryInspector.Observations(states.Skip(1)).Any(), "Never persist inferred ownership.");
        foreach (var file in files)
            Check((await CourseLibraryPreview.ReadLocalInScopeAsync(disk.Snapshot, file, scope))?.PreviewBytes?.SequenceEqual(Original) == true,
                $"Preview follows the same candidate for {file.FileName}.");
    }

    private static async Task RestrictedNamesAsync()
    {
        using var disk = new TestLibrary();
        disk.Put("Tutorial", "CST207 Tutorial 4.pdf");
        disk.Put("Lecture/subfolder", PartName(2, " "));
        disk.Put("Tutorial", PartName(2, " "));
        disk.Put("Lecture", Path.ChangeExtension(PartName(2, " "), ".docx"));
        var tutorial = Tutorial();
        var files = new[] { Part(2), tutorial };
        foreach (string? term in new[] { null, "2026/04", "2025/09" })
        {
            var scope = Scope(files, term);
            Check(Inspect(disk, files, scope).All(state => state.Status == CourseLibraryFileStatus.Missing), "Do not strip a guessed or mismatched term, or look in other directories/extensions.");
            Check(await CourseLibraryPreview.ReadLocalInScopeAsync(disk.Snapshot, tutorial, scope) is null, "Wrong term cannot be previewed as local.");
        }
        var otherTitle = tutorial with { Activity = "CST207 Tutorial 14" };
        Check(Inspect(disk, [otherTitle], Scope([otherTitle])).Single().Status == CourseLibraryFileStatus.Missing, "Require the Moodle activity title too.");
        var punctuation = Part(2) with { FileName = PartName(2, "-") };
        disk.Put("Lecture", PartName(2, " "));
        Check(Inspect(disk, [punctuation], Scope([punctuation])).Single().Status == CourseLibraryFileStatus.Missing, "Do not normalize punctuation.");
    }

    private static async Task AmbiguousNamesAsync()
    {
        using var disk = new TestLibrary();
        var file = Part(3);
        string first = disk.Put("Lecture", PartName(3, " "));
        var complete = Scope([file]);
        var incomplete = complete with { CompleteCourses = new HashSet<long>() };
        string second = disk.Put("Lecture", PartName(3, "   "));
        async Task Ambiguous(CourseLibraryMatchScope scope)
        {
            var state = Inspect(disk, [file], scope).Single();
            Check(state.Status == CourseLibraryFileStatus.Ambiguous && state.Path is null && state.Plan() is null &&
                !state.CanKeepBoth && await CourseLibraryPreview.ReadLocalInScopeAsync(disk.Snapshot, file, scope) is null,
                "Do not claim, preview or transfer a possible match.");
        }
        await Ambiguous(complete);
        File.Delete(second); // Exactly the second file created by this fixture above.
        await Ambiguous(incomplete);
        var other = file with { Id = 99, ActivityId = 99, SelectionKey = $"{CourseId}:99", FileName = Path.GetFileName(first) };
        await Ambiguous(Scope([file, other]));
        var otherAlias = other with { FileName = PartName(3, "   ") };
        await Ambiguous(Scope([file, otherAlias]));
        Check(disk.Library.RecordTemporaryDownloads([new(other.SelectionKey, first)]), "Seed a different recorded owner.");
        await Ambiguous(complete);

        string exact = disk.Put("Lecture", file.FileName, Annotated);
        var resolved = Inspect(disk, [file], complete).Single();
        Check(resolved.Status == CourseLibraryFileStatus.ExistingUnknown && resolved.Path == exact &&
            (await CourseLibraryPreview.ReadLocalInScopeAsync(disk.Snapshot, file, complete))?.PreviewBytes?.SequenceEqual(Annotated) == true,
            "A unique exact file takes precedence over alternatives.");
    }

    private static async Task RootMatchesAsync()
    {
        using var disk = new TestLibrary();
        var exact = Part(1);
        var prefixed = Part(2);
        var topLevel = Tutorial();
        var missing = Part(3);
        var files = new[] { exact, prefixed, topLevel, missing };
        string[] paths = [disk.Put("Lecture", exact.FileName, Annotated),
            disk.Put("旧课件/上课材料", CourseDownloadName.WeekName(prefixed)!), disk.Put("", topLevel.FileName)];
        Check(disk.Library.SetOverrides(files.ToDictionary(file => file.SelectionKey, _ => (string?)"Others")), "Set proposed category.");
        var scope = Scope(files);
        var snapshot = disk.Snapshot;
        var states = Inspect(disk, files, scope);
        string target = Path.Combine(disk.Root, "Others");
        Check(states.Take(3).All(state => state.Status == CourseLibraryFileStatus.ExistingElsewhere),
            "Already present in the course root: " + string.Join(", ", states.Take(3).Select(state => state.Status)));
        Check(states.Take(3).Select(state => state.Path).SequenceEqual(paths) && states.Take(3).All(state =>
            state.CategoryId == "Others" && state.Directory == target && state.Plan() is null &&
            state.Plan("Replace", state.DecisionToken) is null && state.Plan("KeepBoth", state.DecisionToken) is null),
            "Report the actual copy without changing the configured destination or authorizing a write.");
        Check(states[3].Plan() is { Mode: CourseLibraryTransferMode.Missing, Directory: var destination } && destination == target,
            "A truly missing file still downloads to the selected category.");
        Check((await CourseLibraryPreview.ReadLocalInScopeAsync(snapshot, exact, scope))?.PreviewBytes?.SequenceEqual(Annotated) == true &&
            !Directory.Exists(target) && !CourseLibraryInspector.Observations(states).Any() && snapshot.Files.Count == 0,
            "Preview reads the actual locally edited copy without a write, new directory or version baseline.");
    }

    private static async Task RootAmbiguityAsync()
    {
        using var disk = new TestLibrary();
        var row = Part(1);
        var peer = Part(2) with { FileName = row.FileName };
        Check(disk.Library.SetOverrides(new Dictionary<string, string?> { [row.SelectionKey] = "Others", [peer.SelectionKey] = "Lab" }),
            "Separate category assignments cannot prove ownership of one file.");
        disk.Put("old/Lecture", row.FileName);
        var partial = Scope([row]) with { CompleteCourses = new HashSet<long>() };
        foreach (var scope in new[] { partial, Scope([row, peer]) })
        {
            var state = Inspect(disk, [row], scope).Single();
            Check(state is { Status: CourseLibraryFileStatus.Ambiguous, Path: null } && state.Plan() is null &&
                await CourseLibraryPreview.ReadLocalInScopeAsync(disk.Snapshot, row, scope) is null,
                "A partial list or an unselected same-name Moodle row blocks the inferred path.");
        }
        disk.Put("Tutorial", row.FileName);
        var duplicate = Inspect(disk, [row], Scope([row])).Single();
        Check(duplicate is { Status: CourseLibraryFileStatus.Ambiguous, Path: null } && !duplicate.CanKeepBoth && duplicate.Plan() is null,
            "Two physical copies are not a missing file and do not authorize a transfer.");

        var variantPeer = Tutorial();
        var exact = Item(88888, "Handout", "CST207 Tutorial 4.pdf");
        Check(disk.Library.SetOverrides(new Dictionary<string, string?> { [exact.SelectionKey] = "Others" }), "Set proposed category on the exact row.");
        disk.Put("Tutorial", exact.FileName);
        Check(Inspect(disk, [exact], Scope([exact, variantPeer])).Single().Status == CourseLibraryFileStatus.Ambiguous,
            "Root fallback cannot also claim the known filename variant of an unselected row in its own category.");
    }

    private static Task RootBoundariesAsync()
    {
        using var disk = new TestLibrary();
        using var unrelated = new TestLibrary();
        var file = Part(1);
        var numbered = Part(2);
        Check(disk.Library.SetOverrides(new Dictionary<string, string?> { [file.SelectionKey] = "Others", [numbered.SelectionKey] = "Others" }),
            "Set alternate destination.");
        unrelated.Put("Lecture", file.FileName);
        disk.Put("AnotherCourse/Lecture", file.FileName);
        Check(disk.Library.SetRoot(CourseId + 1, Path.Combine(disk.Root, "AnotherCourse")), "A separately configured course owns this subtree.");
        string owned = disk.Put("Lecture", "a previously numbered download (2).pdf");
        Check(disk.Library.RecordFile(new(numbered.SelectionKey, Path.GetDirectoryName(owned)!, owned, null,
            Convert.ToHexString(SHA256.HashData(Original)))), "Record an actual download path, not an observation.");
        var states = Inspect(disk, [file, numbered], Scope([file, numbered]));
        Check(states[0].Status == CourseLibraryFileStatus.Missing, "Do not match a neighboring or nested course's files.");
        Check(states[1].Status == CourseLibraryFileStatus.ExistingElsewhere && states[1].Path == owned && states[1].Plan() is null,
            "Preserve a known download identity across categories even when no original filename is present.");
        return Task.CompletedTask;
    }

    private static async Task ReadOnlyVerificationAsync()
    {
        using var disk = new TestLibrary();
        var tutorial = Tutorial();
        string path = disk.Put("Tutorial", "CST207 Tutorial 4.pdf", Annotated);
        var prior = disk.Snapshot;
        var state = Inspect(disk, [tutorial], Scope([tutorial])).Single();
        var wire = new BodyFixture(tutorial.FileName) { Payload = Original };
        var different = await CourseLibraryContentCheck.CompareAsync(wire.Client, tutorial, state, Cookies);
        var checkedState = state with { ContentCheck = different };
        Check(different.Status == CourseLibraryContentStatus.Different && checkedState.Plan() is null &&
            checkedState.Plan("Replace", checkedState.DecisionToken) is null &&
            checkedState.Plan("KeepBoth", checkedState.DecisionToken)?.Mode == CourseLibraryTransferMode.KeepBoth,
            "Only an explicit copy of different bytes is possible.");
        Check(File.ReadAllBytes(path).SequenceEqual(Annotated) && ReferenceEquals(prior, disk.Snapshot) && prior.Files.Count == 0,
            "A local annotation remains unchanged and is not mistaken for a proven Moodle update.");
        wire.Payload = Annotated;
        var same = await CourseLibraryContentCheck.CompareAsync(wire.Client, tutorial, state, Cookies);
        checkedState = state with { ContentCheck = same };
        Check(same.Status == CourseLibraryContentStatus.Same && checkedState.Plan("KeepBoth", checkedState.DecisionToken) is null &&
            wire.Requests == 2 && !CourseLibraryInspector.Observations([checkedState]).Any(), "Identical content only means skip.");
    }

    private static async Task LimitsAndInvalidationAsync()
    {
        using var disk = new TestLibrary();
        var file = Part(2);
        string path = disk.Put("Lecture", PartName(2, " "));
        var state = Inspect(disk, [file], Scope([file])).Single();
        var wire = new BodyFixture(file.FileName);
        var stream = new GeneratedBody(CourseLibraryContentCheck.MaxBytes + 2000L);
        wire.Stream = () => new StreamContent(stream);
        async Task<CourseLibraryContentStatus> Compare(CourseLibraryFileState current) =>
            (await CourseLibraryContentCheck.CompareAsync(wire.Client, file, current, Cookies)).Status;
        Check(await Compare(state) == CourseLibraryContentStatus.TooLarge && stream.BytesRead == CourseLibraryContentCheck.MaxBytes,
            "Stop reading an undeclared-size stream at 32 MiB.");
        var declared = new GeneratedBody(CourseLibraryContentCheck.MaxBytes + 1L);
        wire.Stream = () => new StreamContent(declared) { Headers = { ContentLength = CourseLibraryContentCheck.MaxBytes + 1L } };
        Check(await Compare(state) == CourseLibraryContentStatus.TooLarge && declared.BytesRead == 0, "Never read a declared oversize body.");
        wire.Stream = null;
        wire.Failed = true;
        Check(await Compare(state) == CourseLibraryContentStatus.Unavailable, "A server error is not missing locally.");
        wire.Failed = false;
        Check(await Compare(state with { RemoteVersion = new(StrongETag: "\"old\"") }) == CourseLibraryContentStatus.Changed,
            "Reject the bytes of a different observed resource revision.");
        using var cancel = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        wire.Hold = async token => { started.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); };
        var pending = CourseLibraryContentCheck.CompareAsync(wire.Client, file, state, Cookies, cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(4));
        cancel.Cancel();
        try { await pending.WaitAsync(TimeSpan.FromSeconds(4)); throw new InvalidOperationException("Expected cancellation."); }
        catch (OperationCanceledException) { }
        wire.Hold = _ => File.WriteAllBytesAsync(path, Annotated);
        Check(await Compare(state) == CourseLibraryContentStatus.Changed && !CourseLibraryContentCheck.LocalStampIsCurrent(state) &&
            File.ReadAllBytes(path).SequenceEqual(Annotated), "Discard a result if the local candidate changed during the read.");
    }

    private static Task PreferencesAsync()
    {
        using var disk = new TestLibrary();
        var store = new CoursePreferencesStore(Path.Combine(disk.Root, "preferences.json"));
        Check(!store.Load().CheckLikelyExistingFiles, "Missing preference is opt-out.");
        foreach (var mode in Enum.GetValues<StartupCourseFilterMode>())
        {
            store.Save(new(mode, "2026/09") { CheckLikelyExistingFiles = true });
            var saved = store.Load();
            Check(saved.Mode == mode && saved.CheckLikelyExistingFiles &&
                saved.Semester == (mode == StartupCourseFilterMode.FixedSemester ? "2026/09" : null), "Keep both preferences.");
        }
        return Task.CompletedTask;
    }

    private static CourseLibraryMatchScope Scope(BatchDownloadPreviewItem[] files, string? term = "2026/09") =>
        new(files, new HashSet<long> { CourseId }, term is null ? new Dictionary<long, string>() : new Dictionary<long, string> { [CourseId] = term });
    private static CourseLibraryFileState[] Inspect(TestLibrary disk, BatchDownloadPreviewItem[] files, CourseLibraryMatchScope scope) =>
        CourseLibraryInspector.Inspect(disk.Snapshot, files, new Dictionary<string, MoodleFileVersion>(), scope: scope).ToArray();
    private static string PartName(int number, string gap) => $"Lecture 4{gap}5 - Divide and Conquer Part {number}.pdf";
    private static BatchDownloadPreviewItem Part(int number) => Item(751065 + number, $"Lecture 4 5 - Divide and Conquer Part {number}", PartName(number, "  "));
    private static BatchDownloadPreviewItem Tutorial() => Item(752435, "CST207 Tutorial 4", "CST207 Tutorial 4 202609.pdf");
    private static BatchDownloadPreviewItem Item(int id, string activity, string file)
    {
        const string course = "CST207 Design and Analysis of Algorithms 2026/09";
        var assessment = CourseMaterialClassifier.Assess(course, new(id, activity, "resource", MoodleClient.CoursePageUri(id)), "Week 4", file, null);
        return new(id, course, "Week 4", null, activity, file, assessment)
            { SelectionKey = $"{CourseId}:{id}", CourseId = CourseId, ActivityId = id, ActivityRevision = 1 };
    }

    private static void Check(bool success, string message) { if (!success) throw new InvalidOperationException(message); }

    private sealed class TestLibrary : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("moodle-matching-core-");
        internal string Root => _root.FullName;
        internal CourseLibraryState Library { get; } = new();
        internal CourseLibrarySnapshot Snapshot
        {
            get { if (Library.Capture().GetCourse(CourseId).RootDirectory is null) Check(Library.SetRoot(CourseId, Root), "Seed directory."); return Library.Capture(); }
        }
        internal string Put(string category, string name, byte[]? content = null)
        {
            string path = Path.Combine(Directory.CreateDirectory(Path.Combine(Root, category)).FullName, name);
            File.WriteAllBytes(path, content ?? Original);
            return path;
        }
        public void Dispose()
        {
            if (!string.Equals(_root.Parent?.FullName, Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase) ||
                !_root.Name.StartsWith("moodle-matching-core-", StringComparison.Ordinal)) throw new InvalidOperationException("Unexpected test directory.");
            _root.Delete(recursive: true);
        }
    }

    private sealed class BodyFixture(string fileName)
    {
        internal int Requests;
        internal byte[] Payload = Original;
        internal bool Failed;
        internal Func<StreamContent>? Stream;
        internal Func<CancellationToken, Task>? Hold;
        internal MoodleClient Client => new(_ => new Handler(this));

        private sealed class Handler(BodyFixture fixture) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                Check(request.Method == HttpMethod.Get && request.RequestUri?.AbsolutePath == "/mod/resource/view.php" &&
                    request.Content is null, "Use only the authorized file read; never send local bytes.");
                Interlocked.Increment(ref fixture.Requests);
                if (fixture.Hold is { } hold) await hold(token);
                if (fixture.Failed) return new(HttpStatusCode.ServiceUnavailable);
                HttpContent content = fixture.Stream?.Invoke() is { } stream ? stream : new ByteArrayContent(fixture.Payload);
                content.Headers.ContentType = new("application/pdf");
                content.Headers.ContentDisposition = new("attachment") { FileNameStar = fixtureName };
                return new(HttpStatusCode.OK) { Content = content, Headers = { ETag = new EntityTagHeaderValue("\"current\"") } };
            }
            private string fixtureName => fixture.FileName;
        }
        private string FileName { get; } = fileName;
    }

    private sealed class GeneratedBody(long length) : Stream
    {
        internal long BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => ReadInto(buffer.AsSpan(offset, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ReadInto(buffer.Span));
        }
        private int ReadInto(Span<byte> buffer)
        {
            int count = (int)Math.Min(buffer.Length, length - BytesRead);
            buffer[..count].Clear();
            BytesRead += count;
            return count;
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

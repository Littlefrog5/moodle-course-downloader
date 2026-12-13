using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using MoodleCourseDownloader.Core;

internal static class LibraryTests
{
    private const long CourseId = 426;
    private const string SessionValue = "moodle-library-fixture-70f23a";
    private static readonly MoodleCookie Cookie = new("MoodleSession", SessionValue, "/", null, true);

    internal static IEnumerable<(string Name, Func<Task> Test)> Cases =>
    [
        ("frozen index ownership and single-commit mixed inspection", IndexedInspection),
        ("an unconfigured library downloads to the selected destination", UnconfiguredPathFallsBackToDestination),
        ("a persisted baseline is current on the next inspection without a body request", PersistentBaselineSkipsSecondBody),
        ("ETag and local edits gate Replace and KeepBoth decisions", RemoteAndLocalChangesGateDecisions),
        ("a recorded same-name owner leaves a numbered missing target", DuplicateNamesKeepIdentityTargetsDistinct),
        ("an unowned existing duplicate name is ambiguous", UnownedDuplicateNameIsAmbiguous),
        ("an existing long original filename is recognized without truncation", ExistingLongFilenameIsRecognizedWithoutTruncation),
        ("an unknown existing handout is preserved by KeepBoth", UnknownHandoutIsPreservedByKeepBoth),
        ("a local edit during replacement is preserved", EditDuringReplaceIsPreserved),
        ("cancellation and remote failure preserve the original baseline", CancellationAndRemoteFailurePreserveBaseline),
        ("replacement backs up old bytes and records the new baseline", SuccessfulReplaceBacksUpAndRecordsNewBaseline),
        ("a remote version change during replacement is deferred", RemoteChangeDuringReplaceIsDeferred),
        ("an approved strong ETag disappearing defers replacement", ApprovedStrongETagCannotDisappear),
        ("changed weak metadata with identical content leaves the original untouched", WeakMetadataChangeWithIdenticalBytes),
        ("a file appearing after missing-only confirmation is skipped", MissingTargetAppearingIsPreserved),
        ("a failed shared registration is recovered after reopening", SharedRegistrationRecovery),
        ("recovery rejects a modified downloaded target", () => SharedRecoveryRejectsModifiedTarget(false)),
        ("recovery rejects identical bytes under a different file identity", () => SharedRecoveryRejectsModifiedTarget(true)),
        ("blocked recovery journal prevents final placement", () => SharedMissingTransfer(true)),
        ("a missing tracked file can be downloaded again", () => SharedMissingTransfer(false)),
        ("recovered replacement retains its verified backup", SharedReplacementRecoveryRetainsBackup),
        ("an unavailable configured directory has no transfer plan", UnavailableDirectoryHasNoPlan)
    ];

    private static async Task UnconfiguredPathFallsBackToDestination()
    {
        using var temp = new LibraryTestDirectory();
        RemoteFile remote = Versioned("lesson-101.pdf", Bytes("downloaded lecture"), "\"v1\"");
        var wire = new LibraryHttpFixture(new Dictionary<long, RemoteFile> { [101] = remote });
        string destination = Path.Combine(temp.Path, "downloads");
        CourseBatchDownload batch = NewBatch(wire.CreateClient(), destination, Item(101));
        BatchDownloadPreview preview = await batch.PrepareAsync([Cookie]);

        CourseLibraryFileState state = Inspect(CourseLibrarySnapshot.Empty, preview, VersionsFor(preview, wire)).Single();
        CheckEqual(CourseLibraryFileStatus.Unconfigured, state.Status);
        Check(state.Plan() is null, "An unconfigured library must not invent a library target.");

        batch.Confirm(Selections(preview), destination);
        BatchDownloadSummary result = await batch.RunAsync([Cookie]);
        string saved = Path.Combine(destination, "Java", CourseMaterialCategory.Others.ToString(), remote.FileName);
        CheckEqual(1, result.SavedCount);
        Check(File.ReadAllBytes(saved).SequenceEqual(remote.Bytes), "The ordinary destination did not receive the original bytes.");
        CheckEqual(1, wire.BodyRequests);
        CheckNoPartials(temp.Path);
    }

    private static async Task PersistentBaselineSkipsSecondBody()
    {
        using var temp = new LibraryTestDirectory();
        string libraryRoot = Path.Combine(temp.Path, "library");
        RemoteFile remote = Versioned("stable.pdf", Bytes("version-one"), "\"stable-v1\"");
        var wire = new LibraryHttpFixture(new Dictionary<long, RemoteFile> { [111] = remote });
        CourseLibrarySnapshot persisted = CourseLibrarySnapshot.Empty;
        var state = new CourseLibraryState(persist: snapshot =>
        {
            persisted = snapshot;
            return true;
        });
        Check(state.SetRoot(CourseId, libraryRoot), "The test library root should persist.");

        CourseBatchDownload firstBatch = NewBatch(wire.CreateClient(), Path.Combine(temp.Path, "out-1"), Item(111));
        BatchDownloadPreview firstPreview = await firstBatch.PrepareAsync([Cookie]);
        CourseLibraryFileState missing = Inspect(state.Capture(), firstPreview, VersionsFor(firstPreview, wire)).Single();
        CheckEqual(CourseLibraryFileStatus.Missing, missing.Status);
        CourseLibraryTransferPlan firstPlan = missing.Plan() ?? throw new InvalidOperationException("Missing file had no transfer plan.");
        firstBatch.ConfirmLibrary(Selections(firstPreview), Path.Combine(temp.Path, "out-1"),
            new Dictionary<int, CourseLibraryTransferPlan> { [firstPreview.Files.Single().Id] = firstPlan }, state.RecordFile);

        BatchDownloadSummary firstResult = await firstBatch.RunAsync([Cookie]);
        CheckEqual(1, firstResult.SavedCount);
        Check(state.Persistent, "The state should remain persistent after recording the downloaded baseline.");
        CourseLibraryFileRecord savedRecord = persisted.FindFile(firstPreview.Files.Single().SelectionKey,
            LibraryDirectory(libraryRoot)) ?? throw new InvalidOperationException("The saved baseline was not persisted.");
        CheckEqual(Hash(remote.Bytes), savedRecord.Sha256);
        CheckEqual(remote.ObservedVersion.StrongETag, savedRecord.Version?.StrongETag);
        CheckEqual(1, wire.BodyRequests);

        var reopened = new CourseLibraryState(persisted, persist: _ => true);
        CourseBatchDownload secondBatch = NewBatch(wire.CreateClient(), Path.Combine(temp.Path, "out-2"), Item(111));
        BatchDownloadPreview secondPreview = await secondBatch.PrepareAsync([Cookie]);
        CourseLibraryFileState current = Inspect(reopened.Capture(), secondPreview, VersionsFor(secondPreview, wire)).Single();
        CheckEqual(CourseLibraryFileStatus.Current, current.Status);
        Check(current.Plan() is null, "A current file must not produce a transfer plan.");
        CheckEqual(1, wire.BodyRequests);
        CheckNoPartials(temp.Path);
    }

    private static async Task RemoteAndLocalChangesGateDecisions()
    {
        using var temp = new LibraryTestDirectory();
        string libraryRoot = Path.Combine(temp.Path, "library");
        string directory = LibraryDirectory(libraryRoot);
        var state = NewState(libraryRoot);

        RemoteFile[] remotes =
        [
            Versioned("etag-change.pdf", Bytes("new00000"), "\"v2\""),
            Versioned("local-edit.pdf", Bytes("body0000"), "\"v1\""),
            Versioned("both-change.pdf", Bytes("body0000"), "\"v2\""),
            new("weak-id.pdf", Bytes("body0000"), "W/\"weak-v1\"", null, null, null),
            new("no-id.pdf", Bytes("body0000"), null, null, null, null)
        ];
        long[] ids = [201, 202, 203, 204, 205];
        var resources = ids.Zip(remotes).ToDictionary(pair => pair.First, pair => pair.Second);
        var wire = new LibraryHttpFixture(resources);
        byte[] baseline = Bytes("base0000");
        byte[] localEdit = Bytes("edit0000");
        Seed(state, directory, 201, remotes[0].FileName, baseline, Versioned("old", baseline, "\"v1\"").ObservedVersion);
        Seed(state, directory, 202, remotes[1].FileName, baseline, Versioned("old", baseline, "\"v1\"").ObservedVersion, localEdit);
        Seed(state, directory, 203, remotes[2].FileName, baseline, Versioned("old", baseline, "\"v1\"").ObservedVersion, localEdit);
        var unknownVersion = new MoodleFileVersion();
        Seed(state, directory, 204, remotes[3].FileName, baseline, unknownVersion);
        Seed(state, directory, 205, remotes[4].FileName, baseline, unknownVersion);

        CourseBatchDownload batch = NewBatch(wire.CreateClient(), Path.Combine(temp.Path, "out"), ids.Select(Item).ToArray());
        BatchDownloadPreview preview = await batch.PrepareAsync([Cookie]);
        CourseLibraryFileState[] states = Inspect(state.Capture(), preview, VersionsFor(preview, wire)).ToArray();
        var byKey = states.ToDictionary(item => item.Key, StringComparer.Ordinal);

        CourseLibraryFileState etagChanged = byKey[$"{CourseId}:201"];
        CheckEqual(CourseLibraryFileStatus.UpdateAvailable, etagChanged.Status);
        CourseLibraryTransferPlan replace = etagChanged.Plan("Replace", etagChanged.DecisionToken)
            ?? throw new InvalidOperationException("A verified remote update should allow an explicit Replace.");
        CheckEqual(Hash(baseline), replace.BaselineSha256);
        CheckEqual("\"v2\"", replace.ExpectedVersion?.StrongETag);
        Check(etagChanged.Plan("Replace", "stale-decision") is null, "Replace accepted a stale decision token.");

        CourseLibraryFileState localOnly = byKey[$"{CourseId}:202"];
        CheckEqual(CourseLibraryFileStatus.LocalModified, localOnly.Status);
        Check(localOnly.Plan("Replace", localOnly.DecisionToken) is null, "A local edit alone must not be replaceable.");
        Check(localOnly.Plan("KeepBoth", localOnly.DecisionToken) is null, "A local-only edit must not create an implicit KeepBoth decision.");

        CourseLibraryFileState bothChanged = byKey[$"{CourseId}:203"];
        CheckEqual(CourseLibraryFileStatus.Conflict, bothChanged.Status);
        Check(bothChanged.Plan("Replace", bothChanged.DecisionToken) is null, "A two-sided conflict must never permit Replace.");
        Check(bothChanged.Plan("KeepBoth", "stale-decision") is null, "KeepBoth accepted a stale decision token.");
        Check(bothChanged.Plan("KeepBoth", bothChanged.DecisionToken) is not null, "A two-sided conflict should permit explicit KeepBoth.");

        CheckEqual(CourseLibraryFileStatus.VersionUnknown, byKey[$"{CourseId}:204"].Status);
        CheckEqual(CourseLibraryFileStatus.VersionUnknown, byKey[$"{CourseId}:205"].Status);
        Check(byKey[$"{CourseId}:204"].Plan("Replace", byKey[$"{CourseId}:204"].DecisionToken) is null,
            "A weak ETag must not authorize replacement.");
        Check(byKey[$"{CourseId}:205"].Plan("Replace", byKey[$"{CourseId}:205"].DecisionToken) is null,
            "Missing remote identifiers must not authorize replacement.");
        CheckEqual(0, wire.BodyRequests);
    }

    private static async Task DuplicateNamesKeepIdentityTargetsDistinct()
    {
        using var temp = new LibraryTestDirectory();
        string libraryRoot = Path.Combine(temp.Path, "library");
        string directory = LibraryDirectory(libraryRoot);
        var state = NewState(libraryRoot);
        var resources = new Dictionary<long, RemoteFile>
        {
            [211] = Versioned("Lecture.pdf", Bytes("lecture-a"), "\"a1\""),
            [212] = Versioned("Lecture.pdf", Bytes("lecture-b"), "\"b1\"")
        };
        CourseLibraryFileRecord owner = Seed(state, directory, 211, resources[211].FileName,
            resources[211].Bytes, resources[211].ObservedVersion);
        var wire = new LibraryHttpFixture(resources);
        CourseBatchDownload batch = NewBatch(wire.CreateClient(), Path.Combine(temp.Path, "out"), Item(211), Item(212));
        BatchDownloadPreview preview = await batch.PrepareAsync([Cookie]);
        CourseLibraryFileState[] states = Inspect(state.Capture(), preview, VersionsFor(preview, wire)).ToArray();
        var byKey = states.ToDictionary(item => item.Key, StringComparer.Ordinal);
        CourseLibraryFileState owned = byKey[$"{CourseId}:211"];
        CourseLibraryFileState distinct = byKey[$"{CourseId}:212"];

        CheckEqual(2, states.Select(item => item.Key).Distinct(StringComparer.Ordinal).Count());
        CheckEqual(CourseLibraryFileStatus.Current, owned.Status);
        CheckEqual(owner.Path, owned.Path);
        CheckEqual(CourseLibraryFileStatus.Missing, distinct.Status);
        CheckEqual(Path.Combine(directory, "Lecture (2).pdf"), distinct.Path);
        Check(!File.Exists(distinct.Path!), "The second identity's numbered target should start missing.");

        BatchDownloadPreviewItem download = preview.Files.Single(file => file.SelectionKey == distinct.Key);
        CourseLibraryTransferPlan plan = distinct.Plan()
            ?? throw new InvalidOperationException("The other identity should have a safe numbered missing target.");
        batch.ConfirmLibrary([new(download.Id, CourseMaterialCategory.Others)], Path.Combine(temp.Path, "out"),
            new Dictionary<int, CourseLibraryTransferPlan> { [download.Id] = plan }, state.RecordFile);
        BatchDownloadSummary result = await batch.RunAsync([Cookie]);
        CheckEqual(1, result.SavedCount);

        CourseLibraryFileRecord first = state.Capture().FindFile(preview.Files[0].SelectionKey, directory)
            ?? throw new InvalidOperationException("First identity was not recorded.");
        CourseLibraryFileRecord second = state.Capture().FindFile(preview.Files[1].SelectionKey, directory)
            ?? throw new InvalidOperationException("Second identity was not recorded.");
        Check(!string.Equals(first.Path, second.Path, StringComparison.OrdinalIgnoreCase), "The two identities share a recorded path.");
        Check(File.ReadAllBytes(first.Path).SequenceEqual(resources[211].Bytes), "First identity received the wrong bytes.");
        Check(File.ReadAllBytes(second.Path).SequenceEqual(resources[212].Bytes), "Second identity received the wrong bytes.");
        CheckNoPartials(temp.Path);
    }

    private static async Task UnownedDuplicateNameIsAmbiguous()
    {
        using var temp = new LibraryTestDirectory();
        string libraryRoot = Path.Combine(temp.Path, "library");
        string directory = LibraryDirectory(libraryRoot);
        Directory.CreateDirectory(directory);
        string handout = Path.Combine(directory, "Shared Lecture.pdf");
        byte[] handoutBytes = Bytes("manual shared lecture");
        await File.WriteAllBytesAsync(handout, handoutBytes);
        var resources = new Dictionary<long, RemoteFile>
        {
            [213] = Versioned("Shared Lecture.pdf", Bytes("lecture-c"), "\"c1\""),
            [214] = Versioned("Shared Lecture.pdf", Bytes("lecture-d"), "\"d1\"")
        };
        var state = NewState(libraryRoot);
        var wire = new LibraryHttpFixture(resources);
        CourseBatchDownload batch = NewBatch(wire.CreateClient(), Path.Combine(temp.Path, "out"), Item(213), Item(214));
        BatchDownloadPreview preview = await batch.PrepareAsync([Cookie]);
        CourseLibraryFileState[] states = Inspect(state.Capture(), preview, VersionsFor(preview, wire)).ToArray();

        CheckEqual(2, states.Length);
        Check(states.All(item => item.Status == CourseLibraryFileStatus.Ambiguous),
            "An existing same-name file without an owner must be ambiguous for each identity.");
        Check(states.All(item => string.Equals(item.Path, handout, StringComparison.OrdinalIgnoreCase)),
            "The ambiguity should point at the existing unowned file.");
        CourseLibraryFileState selected = states.Single(item => item.Key == $"{CourseId}:213");
        Check(selected.Plan("Replace", selected.DecisionToken) is null, "An ambiguous file must not be replaceable.");
        CourseLibraryTransferPlan keepBoth = selected.Plan("KeepBoth", selected.DecisionToken)
            ?? throw new InvalidOperationException("An ambiguous file should allow an explicit KeepBoth decision.");
        CheckEqual(CourseLibraryTransferMode.KeepBoth, keepBoth.Mode);

        BatchDownloadPreviewItem download = preview.Files.Single(file => file.SelectionKey == selected.Key);
        batch.ConfirmLibrary([new(download.Id, CourseMaterialCategory.Others)], Path.Combine(temp.Path, "out"),
            new Dictionary<int, CourseLibraryTransferPlan> { [download.Id] = keepBoth }, state.RecordFile);
        BatchDownloadSummary result = await batch.RunAsync([Cookie]);

        CheckEqual(1, result.SavedCount);
        Check(File.ReadAllBytes(handout).SequenceEqual(handoutBytes), "KeepBoth overwrote the unowned handout.");
        CourseLibraryFileRecord saved = state.Capture().FindFile(selected.Key, directory)
            ?? throw new InvalidOperationException("The KeepBoth copy was not recorded.");
        Check(!string.Equals(handout, saved.Path, StringComparison.OrdinalIgnoreCase), "KeepBoth reused the handout path.");
        Check(File.ReadAllBytes(saved.Path).SequenceEqual(resources[213].Bytes), "KeepBoth saved the wrong remote bytes.");
        CheckNoPartials(temp.Path);
    }

    private static async Task ExistingLongFilenameIsRecognizedWithoutTruncation()
    {
        using var temp = new LibraryTestDirectory();
        string libraryRoot = Path.Combine(temp.Path, "library");
        string directory = LibraryDirectory(libraryRoot);
        Directory.CreateDirectory(directory);
        string fileName = new string('l', 176) + ".pdf";
        CheckEqual(180, fileName.Length);
        string existingPath = Path.Combine(directory, fileName);
        byte[] localBytes = Bytes("manually maintained long handout");
        await File.WriteAllBytesAsync(existingPath, localBytes);
        RemoteFile remote = Versioned(fileName, Bytes("remote long handout"), "\"long-v1\"");
        var wire = new LibraryHttpFixture(new Dictionary<long, RemoteFile> { [271] = remote });
        var state = NewState(libraryRoot);
        CourseBatchDownload batch = NewBatch(wire.CreateClient(), Path.Combine(temp.Path, "out"), Item(271));
        BatchDownloadPreview preview = await batch.PrepareAsync([Cookie]);

        CourseLibraryFileState inspected = Inspect(state.Capture(), preview, VersionsFor(preview, wire)).Single();
        CheckEqual(CourseLibraryFileStatus.ExistingUnknown, inspected.Status);
        CheckEqual(existingPath, inspected.Path);
        Check(inspected.Plan() is null, "An existing long handout without a baseline must be skipped automatically.");
        Check(!File.Exists(Path.Combine(directory, new string('l', 156) + ".pdf")),
            "Inspection must not redirect the existing long name to a truncated target.");
        CheckEqual(0, wire.BodyRequests);
        Check(File.ReadAllBytes(existingPath).SequenceEqual(localBytes), "Inspection changed the existing long filename file.");
    }

    private static async Task UnknownHandoutIsPreservedByKeepBoth()
    {
        using var temp = new LibraryTestDirectory();
        string libraryRoot = Path.Combine(temp.Path, "library");
        string directory = LibraryDirectory(libraryRoot);
        Directory.CreateDirectory(directory);
        string handout = Path.Combine(directory, "handout.pdf");
        byte[] handoutBytes = Bytes("manual handout");
        await File.WriteAllBytesAsync(handout, handoutBytes);
        var state = NewState(libraryRoot);
        RemoteFile remote = Versioned("handout.pdf", Bytes("moodle version"), "\"v7\"");
        var wire = new LibraryHttpFixture(new Dictionary<long, RemoteFile> { [221] = remote });
        CourseBatchDownload batch = NewBatch(wire.CreateClient(), Path.Combine(temp.Path, "out"), Item(221));
        BatchDownloadPreview preview = await batch.PrepareAsync([Cookie]);
        CourseLibraryFileState inspected = Inspect(state.Capture(), preview, VersionsFor(preview, wire)).Single();

        CheckEqual(CourseLibraryFileStatus.ExistingUnknown, inspected.Status);
        Check(inspected.Plan("Replace", inspected.DecisionToken) is null, "An untracked handout must not be replaceable.");
        Check(inspected.Plan("KeepBoth", "stale-decision") is null, "KeepBoth accepted a stale decision token.");
        CourseLibraryTransferPlan keepBoth = inspected.Plan("KeepBoth", inspected.DecisionToken)
            ?? throw new InvalidOperationException("An existing unknown file should allow explicit KeepBoth.");
        batch.ConfirmLibrary(Selections(preview), Path.Combine(temp.Path, "out"),
            new Dictionary<int, CourseLibraryTransferPlan> { [preview.Files.Single().Id] = keepBoth }, state.RecordFile);

        BatchDownloadSummary result = await batch.RunAsync([Cookie]);
        CheckEqual(1, result.SavedCount);
        Check(File.ReadAllBytes(handout).SequenceEqual(handoutBytes), "The existing manual handout was overwritten.");
        CourseLibraryFileRecord recorded = state.Capture().FindFile(preview.Files.Single().SelectionKey, directory)
            ?? throw new InvalidOperationException("The separately saved Moodle copy was not recorded.");
        Check(!string.Equals(handout, recorded.Path, StringComparison.OrdinalIgnoreCase), "KeepBoth reused the handout path.");
        Check(File.ReadAllBytes(recorded.Path).SequenceEqual(remote.Bytes), "The KeepBoth copy has the wrong bytes.");
        CheckNoPartials(temp.Path);
    }

    private static async Task EditDuringReplaceIsPreserved()
    {
        using var temp = new LibraryTestDirectory();
        string libraryRoot = Path.Combine(temp.Path, "library");
        string directory = LibraryDirectory(libraryRoot);
        var state = NewState(libraryRoot);
        byte[] baseline = Bytes("old00000");
        byte[] editedDuringDownload = Bytes("edit0000");
        RemoteFile remote = Versioned("race.pdf", Bytes("new00000"), "\"v2\"");
        CourseLibraryFileRecord saved = Seed(state, directory, 231, remote.FileName, baseline,
            Versioned("old", baseline, "\"v1\"").ObservedVersion);
        var wire = new LibraryHttpFixture(new Dictionary<long, RemoteFile> { [231] = remote },
            bodyContent: (_, file) => new EditDuringDownloadContent(saved.Path, editedDuringDownload, file.Bytes));
        CourseBatchDownload batch = NewBatch(wire.CreateClient(), Path.Combine(temp.Path, "out"), Item(231));
        BatchDownloadPreview preview = await batch.PrepareAsync([Cookie]);
        CourseLibraryFileState inspected = Inspect(state.Capture(), preview, VersionsFor(preview, wire)).Single();
        CourseLibraryTransferPlan replace = inspected.Plan("Replace", inspected.DecisionToken)
            ?? throw new InvalidOperationException("The verified update should allow replacement before the race.");
        batch.ConfirmLibrary(Selections(preview), Path.Combine(temp.Path, "out"),
            new Dictionary<int, CourseLibraryTransferPlan> { [preview.Files.Single().Id] = replace }, state.RecordFile);

        BatchDownloadSummary result = await batch.RunAsync([Cookie]);
        CheckEqual(BatchDownloadError.LocalConflict, result.Failures.Single().Error);
        CheckEqual(1, result.LibrarySkippedCount);
        Check(File.ReadAllBytes(saved.Path).SequenceEqual(editedDuringDownload), "The edit made during transfer was lost.");
        CheckEqual(saved.Sha256, state.Capture().FindFile(saved.Key, directory)?.Sha256);
        CheckNoPartials(temp.Path);
    }

    private static async Task CancellationAndRemoteFailurePreserveBaseline()
    {
        await CancelledReplaceKeepsBaseline();
        await FailedReplaceKeepsBaseline();
    }

    private static async Task CancelledReplaceKeepsBaseline()
    {
        using var temp = new LibraryTestDirectory();
        string libraryRoot = Path.Combine(temp.Path, "library");
        string directory = LibraryDirectory(libraryRoot);
        var state = NewState(libraryRoot);
        byte[] baseline = Bytes("old00000");
        RemoteFile remote = Versioned("cancel.pdf", Bytes("new00000"), "\"v2\"");
        CourseLibraryFileRecord saved = Seed(state, directory, 241, remote.FileName, baseline,
            Versioned("old", baseline, "\"v1\"").ObservedVersion);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wire = new LibraryHttpFixture(new Dictionary<long, RemoteFile> { [241] = remote },
            bodyContent: (_, _) => new BlockingDownloadContent(started));
        CourseBatchDownload batch = NewBatch(wire.CreateClient(), Path.Combine(temp.Path, "out"), Item(241));
        BatchDownloadPreview preview = await batch.PrepareAsync([Cookie]);
        CourseLibraryFileState inspected = Inspect(state.Capture(), preview, VersionsFor(preview, wire)).Single();
        CourseLibraryTransferPlan replace = inspected.Plan("Replace", inspected.DecisionToken)
            ?? throw new InvalidOperationException("The verified update should allow replacement before cancellation.");
        batch.ConfirmLibrary(Selections(preview), Path.Combine(temp.Path, "out"),
            new Dictionary<int, CourseLibraryTransferPlan> { [preview.Files.Single().Id] = replace }, state.RecordFile);

        using var cancellation = new CancellationTokenSource();
        Task<BatchDownloadSummary> running = batch.RunAsync([Cookie], cancellationToken: cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        BatchDownloadSummary result = await running;
        Check(result.Cancelled, "The transfer should report cancellation.");
        Check(File.ReadAllBytes(saved.Path).SequenceEqual(baseline), "Cancellation changed the original file.");
        CheckEqual(saved.Sha256, state.Capture().FindFile(saved.Key, directory)?.Sha256);
        CheckNoPartials(temp.Path);
    }

    private static async Task FailedReplaceKeepsBaseline()
    {
        using var temp = new LibraryTestDirectory();
        string libraryRoot = Path.Combine(temp.Path, "library");
        string directory = LibraryDirectory(libraryRoot);
        var state = NewState(libraryRoot);
        byte[] baseline = Bytes("old00000");
        RemoteFile remote = Versioned("failure.pdf", Bytes("new00000"), "\"v2\"");
        CourseLibraryFileRecord saved = Seed(state, directory, 242, remote.FileName, baseline,
            Versioned("old", baseline, "\"v1\"").ObservedVersion);
        var wire = new LibraryHttpFixture(new Dictionary<long, RemoteFile> { [242] = remote },
            bodyStatus: (_, _) => HttpStatusCode.InternalServerError);
        CourseBatchDownload batch = NewBatch(wire.CreateClient(), Path.Combine(temp.Path, "out"), Item(242));
        BatchDownloadPreview preview = await batch.PrepareAsync([Cookie]);
        CourseLibraryFileState inspected = Inspect(state.Capture(), preview, VersionsFor(preview, wire)).Single();
        CourseLibraryTransferPlan replace = inspected.Plan("Replace", inspected.DecisionToken)
            ?? throw new InvalidOperationException("The verified update should allow replacement before the server failure.");
        batch.ConfirmLibrary(Selections(preview), Path.Combine(temp.Path, "out"),
            new Dictionary<int, CourseLibraryTransferPlan> { [preview.Files.Single().Id] = replace }, state.RecordFile);

        BatchDownloadSummary result = await batch.RunAsync([Cookie]);
        CheckEqual(1, result.Failures.Count);
        Check(File.ReadAllBytes(saved.Path).SequenceEqual(baseline), "A failed remote transfer changed the original file.");
        CheckEqual(saved.Sha256, state.Capture().FindFile(saved.Key, directory)?.Sha256);
        CheckNoPartials(temp.Path);
    }

    private static async Task SuccessfulReplaceBacksUpAndRecordsNewBaseline()
    {
        using var temp = new LibraryTestDirectory();
        string libraryRoot = Path.Combine(temp.Path, "library");
        string directory = LibraryDirectory(libraryRoot);
        var state = NewState(libraryRoot);
        byte[] baseline = Bytes("old00000");
        RemoteFile remote = Versioned("update.pdf", Bytes("new00000"), "\"v2\"");
        CourseLibraryFileRecord saved = Seed(state, directory, 251, remote.FileName, baseline,
            Versioned("old", baseline, "\"v1\"").ObservedVersion);
        var wire = new LibraryHttpFixture(new Dictionary<long, RemoteFile> { [251] = remote });
        CourseBatchDownload batch = NewBatch(wire.CreateClient(), Path.Combine(temp.Path, "out"), Item(251));
        BatchDownloadPreview preview = await batch.PrepareAsync([Cookie]);
        CourseLibraryFileState inspected = Inspect(state.Capture(), preview, VersionsFor(preview, wire)).Single();
        CheckEqual(CourseLibraryFileStatus.UpdateAvailable, inspected.Status);
        CourseLibraryTransferPlan replace = inspected.Plan("Replace", inspected.DecisionToken)
            ?? throw new InvalidOperationException("The verified update should allow replacement.");
        batch.ConfirmLibrary(Selections(preview), Path.Combine(temp.Path, "out"),
            new Dictionary<int, CourseLibraryTransferPlan> { [preview.Files.Single().Id] = replace }, state.RecordFile);

        BatchDownloadSummary result = await batch.RunAsync([Cookie]);
        CheckEqual(1, result.LibraryUpdatedCount);
        string backup = result.LibraryBackups.Single();
        Check(File.ReadAllBytes(saved.Path).SequenceEqual(remote.Bytes), "The target does not contain the new Moodle version.");
        Check(File.ReadAllBytes(backup).SequenceEqual(baseline), "The backup does not preserve the previous bytes.");
        CourseLibraryFileRecord updated = state.Capture().FindFile(saved.Key, directory)
            ?? throw new InvalidOperationException("The new baseline was not recorded.");
        CheckEqual(Hash(remote.Bytes), updated.Sha256);
        CheckEqual("\"v2\"", updated.Version?.StrongETag);
        CheckEqual(saved.Path, updated.Path);
        CheckNoPartials(temp.Path);
    }

    private static async Task RemoteChangeDuringReplaceIsDeferred()
    {
        using var temp = new LibraryTestDirectory();
        string libraryRoot = Path.Combine(temp.Path, "library");
        string directory = LibraryDirectory(libraryRoot);
        var state = NewState(libraryRoot);
        byte[] baseline = Bytes("old00000");
        RemoteFile remoteAtDownload = Versioned("changed-again.pdf", Bytes("new00000"), "\"v3\"");
        CourseLibraryFileRecord saved = Seed(state, directory, 261, remoteAtDownload.FileName, baseline,
            Versioned("old", baseline, "\"v1\"").ObservedVersion);
        var wire = new LibraryHttpFixture(new Dictionary<long, RemoteFile> { [261] = remoteAtDownload });
        CourseBatchDownload batch = NewBatch(wire.CreateClient(), Path.Combine(temp.Path, "out"), Item(261));
        BatchDownloadPreview preview = await batch.PrepareAsync([Cookie]);
        MoodleFileVersion inspectedVersion = Versioned("inspection", remoteAtDownload.Bytes, "\"v2\"").ObservedVersion;
        CourseLibraryFileState inspected = Inspect(state.Capture(), preview,
            new Dictionary<string, MoodleFileVersion> { [preview.Files.Single().SelectionKey] = inspectedVersion }).Single();
        CourseLibraryTransferPlan replace = inspected.Plan("Replace", inspected.DecisionToken)
            ?? throw new InvalidOperationException("The inspected update should allow replacement before the remote changes again.");
        batch.ConfirmLibrary(Selections(preview), Path.Combine(temp.Path, "out"),
            new Dictionary<int, CourseLibraryTransferPlan> { [preview.Files.Single().Id] = replace }, state.RecordFile);

        BatchDownloadSummary result = await batch.RunAsync([Cookie]);
        CheckEqual(BatchDownloadError.RemoteChanged, result.Failures.Single().Error);
        Check(File.ReadAllBytes(saved.Path).SequenceEqual(baseline), "A newer remote version replaced the confirmed baseline.");
        CheckEqual(saved.Sha256, state.Capture().FindFile(saved.Key, directory)?.Sha256);
        Check(result.LibraryBackups.Count == 0, "A remote-change deferral should not create a replacement backup.");
        CheckNoPartials(temp.Path);
    }

    private static async Task ApprovedStrongETagCannotDisappear()
    {
        using var temp = new LibraryTestDirectory();
        string root = Path.Combine(temp.Path, "library");
        string directory = LibraryDirectory(root);
        var state = NewState(root);
        byte[] baseline = Bytes("old bytes"), updated = Bytes("new bytes");
        RemoteFile remote = new("lost-etag.pdf", updated, null, null, updated.LongLength, 2);
        var saved = Seed(state, directory, 271, remote.FileName, baseline,
            Versioned("old", baseline, "\"v1\"").ObservedVersion);
        var wire = new LibraryHttpFixture(new Dictionary<long, RemoteFile> { [271] = remote });
        var batch = NewBatch(wire.CreateClient(), directory, Item(271));
        var preview = await batch.PrepareAsync([Cookie]);
        string key = preview.Files.Single().SelectionKey;
        var inspected = Inspect(state.Capture(), preview, new Dictionary<string, MoodleFileVersion>
        {
            [key] = Versioned("confirmed", updated, "\"v2\"", 2).ObservedVersion
        }).Single();
        var replace = inspected.Plan("Replace", inspected.DecisionToken)!;
        batch.ConfirmLibrary(Selections(preview), directory, new Dictionary<int, CourseLibraryTransferPlan>
        {
            [preview.Files.Single().Id] = replace
        }, state.RecordFile);
        var result = await batch.RunAsync([Cookie]);
        CheckEqual(BatchDownloadError.RemoteChanged, result.Failures.Single().Error);
        Check(File.ReadAllBytes(saved.Path).SequenceEqual(baseline) && result.LibraryBackups.Count == 0,
            "A response missing the approved strong ETag must not replace or move the original.");
        CheckNoPartials(temp.Path);
    }

    private static async Task WeakMetadataChangeWithIdenticalBytes()
    {
        using var temp = new LibraryTestDirectory();
        string root = Path.Combine(temp.Path, "library");
        string directory = LibraryDirectory(root);
        var state = NewState(root);
        byte[] bytes = Bytes("same original bytes");
        DateTimeOffset earlier = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var remote = new RemoteFile("same.pdf", bytes, null, earlier.AddDays(1), bytes.LongLength, 2);
        var saved = Seed(state, directory, 272, remote.FileName, bytes,
            new MoodleFileVersion(LastModified: earlier, ContentLength: bytes.LongLength, ResourceRevision: 1));
        DateTime lastWrite = File.GetLastWriteTimeUtc(saved.Path);
        var wire = new LibraryHttpFixture(new Dictionary<long, RemoteFile> { [272] = remote });
        var batch = NewBatch(wire.CreateClient(), directory, Item(272));
        var preview = await batch.PrepareAsync([Cookie]);
        var inspected = Inspect(state.Capture(), preview, VersionsFor(preview, wire)).Single();
        CheckEqual(CourseLibraryFileStatus.UpdateAvailable, inspected.Status);
        CheckEqual(MoodleVersionComparison.PossibleChange, CourseLibraryInspector.Compare(saved.Version, inspected.RemoteVersion));
        var replace = inspected.Plan("Replace", inspected.DecisionToken)!;
        batch.ConfirmLibrary(Selections(preview), directory, new Dictionary<int, CourseLibraryTransferPlan>
        {
            [preview.Files.Single().Id] = replace
        }, state.RecordFile);
        var result = await batch.RunAsync([Cookie]);
        CheckEqual(1, result.LibraryUnchangedCount);
        CheckEqual(0, result.LibraryUpdatedCount);
        CheckEqual(0, result.LibrarySkippedCount);
        Check(result.Failures.Count == 0 && result.LibraryBackups.Count == 0 && !Directory.Exists(Path.Combine(directory, ".moodle-versions")),
            "Identical bytes should not create a backup or be reported as a conflict.");
        Check(File.GetLastWriteTimeUtc(saved.Path) == lastWrite && File.ReadAllBytes(saved.Path).SequenceEqual(bytes),
            "The original file must stay untouched when only weak metadata changes.");
        CheckEqual(remote.ObservedVersion, state.Capture().FindFile(saved.Key, directory)?.Version);
        CheckNoPartials(temp.Path);
    }

    private static async Task MissingTargetAppearingIsPreserved()
    {
        using var temp = new LibraryTestDirectory();
        string root = Path.Combine(temp.Path, "library"), directory = LibraryDirectory(root);
        var state = NewState(root);
        var remote = Versioned("appeared.pdf", Bytes("remote"), "\"v1\"");
        var wire = new LibraryHttpFixture(new Dictionary<long, RemoteFile> { [273] = remote });
        var batch = NewBatch(wire.CreateClient(), directory, Item(273));
        var preview = await batch.PrepareAsync([Cookie]);
        var inspected = Inspect(state.Capture(), preview, VersionsFor(preview, wire)).Single();
        CheckEqual(CourseLibraryFileStatus.Missing, inspected.Status);
        var plan = inspected.Plan()!;
        batch.ConfirmLibrary(Selections(preview), directory, new Dictionary<int, CourseLibraryTransferPlan>
        {
            [preview.Files.Single().Id] = plan
        }, state.RecordFile);
        Directory.CreateDirectory(directory);
        byte[] existing = Bytes("new local document");
        File.WriteAllBytes(plan.Path, existing);
        var result = await batch.RunAsync([Cookie]);
        CheckEqual(1, result.LibrarySkippedCount);
        CheckEqual(0, wire.BodyRequests);
        Check(File.ReadAllBytes(plan.Path).SequenceEqual(existing) && state.Capture().FindFile(plan.Key, directory) is null,
            "A newly appeared local file must remain untouched and must not acquire a trusted download hash.");
        CheckNoPartials(temp.Path);
    }

    private static async Task SharedRegistrationRecovery()
    {
        using var temp = new LibraryTestDirectory();
        SharedLibraryFixture shared = CreateSharedLibrary(temp.Path);
        var remote = Versioned("recovered.pdf", Bytes("downloaded content"), "\"recovery-v1\"");
        var wire = new LibraryHttpFixture(new Dictionary<long, RemoteFile> { [275] = remote });
        var batch = NewBatch(wire.CreateClient(), Path.Combine(temp.Path, "downloads"), Item(275));
        BatchDownloadPreview preview = await batch.PrepareAsync([Cookie]);
        CourseLibraryFileState inspected = Inspect(shared.Library.Capture(), preview, VersionsFor(preview, wire)).Single();
        CourseLibraryTransferPlan plan = inspected.Plan() ?? throw new InvalidOperationException("Missing file had no transfer plan.");
        batch.ConfirmLibrary(Selections(preview), Path.Combine(temp.Path, "downloads"),
            new Dictionary<int, CourseLibraryTransferPlan> { [preview.Files.Single().Id] = plan },
            shared.Library, shared.Library.Capture());

        BatchDownloadSummary result;
        using (new FileStream(shared.SnapshotPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            result = await batch.RunAsync([Cookie]);

        CheckEqual(BatchDownloadError.LibraryRecordFailed, result.Failures.Single().Error);
        Check(File.Exists(plan.Path) && File.ReadAllBytes(plan.Path).SequenceEqual(remote.Bytes),
            "The downloaded file should remain after its manifest write fails.");
        Check(File.Exists(shared.PendingPath), "The protected recovery intent should remain after a failed manifest write.");

        var store = new CourseLibraryStore(shared.StoreDirectory);
        CourseLibraryState Reopen() => store.OpenShared(shared.Account, shared.Library.Capture(), shared.Accounts);
        shared.Library.RecordObservations([new(plan.Key, plan.Directory, plan.Path, remote.ObservedVersion, null)]);
        Check(store.Load(shared.Account)?.FindFile(plan.Key, plan.Directory) is null,
            "An intervening name-only scan must not take ownership of the pending file.");
        shared.Accounts.SetDefault(null);
        Check(Reopen().Capture().FindFile(plan.Key, plan.Directory) is null && File.Exists(shared.PendingPath),
            "A non-default account must not consume its recovery intent.");
        shared.Accounts.SetDefault(shared.Account);
        using (new FileStream(plan.Path, FileMode.Open, FileAccess.Read, FileShare.None))
            Check(Reopen().Capture().FindFile(plan.Key, plan.Directory) is null && File.Exists(shared.PendingPath),
                "A sharing violation should leave the intent for a later retry.");
        var reopened = Reopen();
        CourseLibraryFileRecord? recovered = reopened.Capture().FindFile(plan.Key, plan.Directory);
        CheckEqual(Hash(remote.Bytes), recovered?.Sha256);
        CheckEqual(plan.Path, recovered?.Path);
        Check(!File.Exists(shared.PendingPath), "A successfully recovered intent should be cleared.");
        CheckEqual(1, store.OpenShared(shared.Account, store.Load(shared.Account), shared.Accounts).Capture().Files.Count);
        Check(File.ReadAllBytes(plan.Path).SequenceEqual(remote.Bytes), "Recovery must preserve the downloaded bytes.");
    }

    private static async Task SharedMissingTransfer(bool blockJournal)
    {
        using var temp = new LibraryTestDirectory();
        var shared = CreateSharedLibrary(temp.Path);
        var remote = Versioned("missing.pdf", Bytes("fresh download"), "\"v2\"");
        var wire = new LibraryHttpFixture(new Dictionary<long, RemoteFile> { [278] = remote });
        var batch = NewBatch(wire.CreateClient(), Path.Combine(temp.Path, "downloads"), Item(278));
        var preview = await batch.PrepareAsync([Cookie]);
        if (blockJournal)
            Directory.CreateDirectory(shared.PendingPath);
        else
        {
            var previous = Seed(shared.Library, LibraryDirectory(temp.Path), 278, remote.FileName,
                Bytes("old"), new MoodleFileVersion(StrongETag: "\"v1\""));
            File.Delete(previous.Path);
        }
        var snapshot = shared.Library.Capture();
        var plan = Inspect(snapshot, preview, VersionsFor(preview, wire)).Single().Plan()
            ?? throw new InvalidOperationException("Expected a missing transfer plan.");
        batch.ConfirmLibrary(Selections(preview), plan.Directory,
            new Dictionary<int, CourseLibraryTransferPlan> { [preview.Files.Single().Id] = plan }, shared.Library, snapshot);
        var result = await batch.RunAsync([Cookie]);
        if (blockJournal)
        {
            CheckEqual(BatchDownloadError.SaveFailed, result.Failures.Single().Error);
            Check(!File.Exists(plan.Path) && Directory.Exists(shared.PendingPath), "Blocked journal must prevent placement.");
        }
        else
        {
            CheckEqual(1, result.SavedCount);
            CheckEqual(Hash(remote.Bytes), shared.Library.Capture().Files.Single().Sha256);
            Check(File.ReadAllBytes(plan.Path).SequenceEqual(remote.Bytes) && !File.Exists(shared.PendingPath),
                "The missing tracked path must be restored and re-registered.");
        }
        CheckNoPartials(temp.Path);
    }

    private static async Task SharedRecoveryRejectsModifiedTarget(bool differentIdentity)
    {
        using var temp = new LibraryTestDirectory();
        SharedLibraryFixture shared = CreateSharedLibrary(temp.Path);
        var remote = Versioned("changed-after-save.pdf", Bytes("downloaded content"), "\"recovery-v1\"");
        var wire = new LibraryHttpFixture(new Dictionary<long, RemoteFile> { [276] = remote });
        var batch = NewBatch(wire.CreateClient(), Path.Combine(temp.Path, "downloads"), Item(276));
        BatchDownloadPreview preview = await batch.PrepareAsync([Cookie]);
        CourseLibraryTransferPlan plan = Inspect(shared.Library.Capture(), preview, VersionsFor(preview, wire))
            .Single().Plan() ?? throw new InvalidOperationException("Missing file had no transfer plan.");
        batch.ConfirmLibrary(Selections(preview), Path.Combine(temp.Path, "downloads"),
            new Dictionary<int, CourseLibraryTransferPlan> { [preview.Files.Single().Id] = plan },
            shared.Library, shared.Library.Capture());

        BatchDownloadSummary result;
        using (new FileStream(shared.SnapshotPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            result = await batch.RunAsync([Cookie]);
        CheckEqual(BatchDownloadError.LibraryRecordFailed, result.Failures.Single().Error);

        if (differentIdentity) File.Move(plan.Path, plan.Path + ".original");
        byte[] userEdit = differentIdentity ? remote.Bytes : Bytes("user edited this after the download");
        File.WriteAllBytes(plan.Path, userEdit);
        var reopened = new CourseLibraryStore(shared.StoreDirectory)
            .OpenShared(shared.Account, shared.Library.Capture(), shared.Accounts);

        Check(reopened.Capture().FindFile(plan.Key, plan.Directory) is null,
            "Recovery must not register a target whose content changed after download.");
        Check(File.ReadAllBytes(plan.Path).SequenceEqual(userEdit), "Recovery must leave the user's edited file untouched.");
        Check(!File.Exists(shared.PendingPath), "A conflicted intent should be discarded after verification fails.");
    }

    private static async Task SharedReplacementRecoveryRetainsBackup()
    {
        using var temp = new LibraryTestDirectory();
        SharedLibraryFixture shared = CreateSharedLibrary(temp.Path);
        const long activityId = 277;
        var remote = Versioned("replacement-recovery.pdf", Bytes("new downloaded content"), "\"replacement-v2\"", revision: 2);
        string directory = LibraryDirectory(shared.RootDirectory);
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, remote.FileName);
        byte[] oldBytes = Bytes("previous tracked content");
        File.WriteAllBytes(path, oldBytes);
        var prior = new CourseLibraryFileRecord($"{CourseId}:{activityId}", directory, path,
            new MoodleFileVersion(StrongETag: "\"replacement-v1\"", ContentLength: oldBytes.LongLength,
                ResourceRevision: 1), Hash(oldBytes));
        Check(shared.Library.RecordFile(prior), "The previous library record should persist.");

        var wire = new LibraryHttpFixture(new Dictionary<long, RemoteFile> { [activityId] = remote });
        var batch = NewBatch(wire.CreateClient(), Path.Combine(temp.Path, "downloads"), Item(activityId));
        BatchDownloadPreview preview = await batch.PrepareAsync([Cookie]);
        CourseLibraryFileState inspected = Inspect(shared.Library.Capture(), preview, VersionsFor(preview, wire)).Single();
        CourseLibraryTransferPlan plan = inspected.Plan("Replace", inspected.DecisionToken)
            ?? throw new InvalidOperationException("The tracked file did not offer an approved replacement.");
        batch.ConfirmLibrary(Selections(preview), Path.Combine(temp.Path, "downloads"),
            new Dictionary<int, CourseLibraryTransferPlan> { [preview.Files.Single().Id] = plan },
            shared.Library, shared.Library.Capture());

        BatchDownloadSummary result;
        using (new FileStream(shared.SnapshotPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            result = await batch.RunAsync([Cookie]);
        CheckEqual(BatchDownloadError.LibraryRecordFailed, result.Failures.Single().Error);
        string backupPath = result.LibraryBackups.Single();
        Check(File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(remote.Bytes),
            "The replacement bytes should be installed before the manifest failure.");
        Check(File.Exists(backupPath) && File.ReadAllBytes(backupPath).SequenceEqual(oldBytes),
            "The displaced file must remain intact in its backup after the manifest failure.");

        var reopened = new CourseLibraryStore(shared.StoreDirectory)
            .OpenShared(shared.Account, shared.Library.Capture(), shared.Accounts);
        CourseLibraryFileRecord? recovered = reopened.Capture().FindFile(plan.Key, plan.Directory);
        CheckEqual(Hash(remote.Bytes), recovered?.Sha256);
        Check(File.Exists(backupPath) && File.ReadAllBytes(backupPath).SequenceEqual(oldBytes),
            "Recovery must retain the verified backup without moving or deleting it.");
    }

    private static SharedLibraryFixture CreateSharedLibrary(string root)
    {
        string storeDirectory = Path.Combine(root, "library-store");
        var accounts = new AccountStore(Path.Combine(root, "accounts.dpapi"));
        SavedMoodleAccount account = accounts.Add("library-recovery@example.test", "fixture-recovery-pass");
        var store = new CourseLibraryStore(storeDirectory);
        CourseLibraryState library = store.OpenShared(account, null, accounts);
        Check(library.SetRoot(CourseId, root), "The shared library root should persist.");
        string snapshotPath = Path.Combine(storeDirectory, $"library-{account.Id:N}-{account.Revision:N}.dpapi");
        return new(root, storeDirectory, snapshotPath, snapshotPath + ".pending", accounts, account, library);
    }

    private sealed record SharedLibraryFixture(string RootDirectory, string StoreDirectory,
        string SnapshotPath, string PendingPath, AccountStore Accounts, SavedMoodleAccount Account,
        CourseLibraryState Library);

    private static async Task UnavailableDirectoryHasNoPlan()
    {
        using var temp = new LibraryTestDirectory();
        string obstacle = Path.Combine(temp.Path, "unavailable");
        byte[] existing = Bytes("local file instead of a directory");
        File.WriteAllBytes(obstacle, existing);
        var state = new CourseLibraryState();
        Check(state.SetCategoryDirectory(CourseId, "Others", obstacle), "The configured path should be kept for inspection.");
        var remote = Versioned("lecture.pdf", Bytes("remote"), "\"v1\"");
        var wire = new LibraryHttpFixture(new Dictionary<long, RemoteFile> { [274] = remote });
        var preview = await NewBatch(wire.CreateClient(), Path.Combine(temp.Path, "unused"), Item(274)).PrepareAsync([Cookie]);
        var inspected = Inspect(state.Capture(), preview, VersionsFor(preview, wire)).Single();
        CheckEqual(CourseLibraryFileStatus.Unavailable, inspected.Status);
        Check(inspected.Plan() is null && inspected.Directory == obstacle && wire.BodyRequests == 0 &&
            File.ReadAllBytes(obstacle).SequenceEqual(existing), "An unavailable configured path must not fall back or touch local files.");
    }

    private static CourseLibraryState NewState(string root)
    {
        var state = new CourseLibraryState();
        Check(state.SetRoot(CourseId, root), "The test library root should be accepted.");
        return state;
    }

    private static CourseLibraryFileRecord Seed(CourseLibraryState state, string directory, long id,
        string fileName, byte[] baseline, MoodleFileVersion version, byte[]? current = null)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, fileName);
        File.WriteAllBytes(path, current ?? baseline);
        var record = new CourseLibraryFileRecord($"{CourseId}:{id}", directory, path, version, Hash(baseline));
        Check(state.RecordFile(record), $"Could not seed baseline for {id}.");
        return record;
    }

    private static IReadOnlyList<CourseLibraryFileState> Inspect(CourseLibrarySnapshot snapshot,
        BatchDownloadPreview preview, IReadOnlyDictionary<string, MoodleFileVersion> versions) =>
        CourseLibraryInspector.Inspect(snapshot, preview.Files, versions,
            selectedCategories: preview.Files.ToDictionary(file => file.SelectionKey,
                _ => CourseMaterialCategory.Others.ToString(), StringComparer.Ordinal),
            scope: new(preview.Files, new HashSet<long> { CourseId }, new Dictionary<long, string>()));

    private static Dictionary<string, MoodleFileVersion> VersionsFor(BatchDownloadPreview preview, LibraryHttpFixture wire) =>
        preview.Files.ToDictionary(file => file.SelectionKey,
            file => wire.GetResource(file.ActivityId).ObservedVersion, StringComparer.Ordinal);

    private static CourseBatchDownload NewBatch(MoodleClient client, string destination, params MoodleCourseItem[] items) =>
        new(client, [new(CourseId, "Java", [new("Week 1", items)])], destination);

    private static MoodleCourseItem Item(long id) =>
        new(id, $"File {id}", "resource", new Uri($"https://l.xmu.edu.my/mod/resource/view.php?id={id}"));

    private static BatchDownloadSelection[] Selections(BatchDownloadPreview preview) =>
        preview.Files.Select(file => new BatchDownloadSelection(file.Id, CourseMaterialCategory.Others)).ToArray();

    private static string LibraryDirectory(string root) =>
        CourseLibraryPaths.NormalizeDirectory(Path.Combine(root, CourseMaterialCategory.Others.ToString()));

    private static RemoteFile Versioned(string fileName, byte[] bytes, string etag, long revision = 1) =>
        new(fileName, bytes, etag, null, bytes.LongLength, revision);

    private static byte[] Bytes(string value) => System.Text.Encoding.UTF8.GetBytes(value);

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static Task IndexedInspection()
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "moodle-index-fixture"));
        var records = Enumerable.Range(0, 100).Select(i => new CourseLibraryFileRecord($"426:{i}", root,
            Path.Combine(root, $"{i}.pdf"), null, null)).ToArray();
        int writes = 0;
        var library = new CourseLibraryState(CourseLibrarySnapshot.Empty with { Files = records }, _ => { writes++; return true; });
        var baseline = library.Capture();
        CheckEqual(records[99], baseline.FindFile("426:99", root.ToUpperInvariant()));
        var clone = baseline with { Files = [records[1]] };
        Check(clone.FindFile("426:99", root) is null, "A clone must not use its parent's index");
        var zip = records[99] with { Sha256 = Hash(Bytes("member")), Version = new(StrongETag: "\"z\"") };
        var observation = records[1] with { Version = new(StrongETag: "\"v\"") };
        Check(library.RecordInspection([observation], [zip], baseline, default), "mixed commit failed");
        var updated = library.Capture();
        CheckEqual(zip, updated.FindFile(zip.Key, root));
        CheckEqual(observation, updated.FindFile(observation.Key, root));
        CheckEqual(records[99], baseline.FindFile(zip.Key, root));
        Check(library.RecordInspection([observation], [zip], updated, default), "idempotent commit failed");
        Check(!library.RecordInspection([], [zip], baseline, default), "stale baseline accepted");
        Check(!library.RecordInspection([], [zip, zip with { Sha256 = Hash(Bytes("other")) }], updated, default), "conflicting digests accepted");
        Check(!library.RecordInspection([observation with { Key = "426:105", Path = zip.Path }], [zip], updated, default), "conflicting paths accepted");
        try { library.RecordInspection([], [zip], updated, new(true)); throw new Exception("cancellation ignored"); }
        catch (OperationCanceledException) { }
        CheckEqual(1, writes);
        Check(ReferenceEquals(updated, library.Capture()), "failed batch mutated library");
        return Task.CompletedTask;
    }

    private static void CheckNoPartials(string root) =>
        Check(!Directory.EnumerateFiles(root, ".moodle-*.part", SearchOption.AllDirectories).Any(),
            "A batch left a partial transfer file.");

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

    private sealed record RemoteFile(string FileName, byte[] Bytes, string? ETag,
        DateTimeOffset? LastModified, long? ContentLength, long? ResourceRevision)
    {
        internal MoodleFileVersion ObservedVersion => new(
            ETag is not null && !ETag.StartsWith("W/", StringComparison.OrdinalIgnoreCase) ? ETag : null,
            LastModified, ContentLength, ResourceRevision);
    }

    private sealed class LibraryHttpFixture(
        IReadOnlyDictionary<long, RemoteFile> resources,
        Func<long, RemoteFile, HttpContent>? bodyContent = null,
        Func<long, RemoteFile, HttpStatusCode>? bodyStatus = null)
    {
        private int _bodyRequests;
        internal int BodyRequests => Volatile.Read(ref _bodyRequests);

        internal RemoteFile GetResource(long id) => resources[id];

        internal MoodleClient CreateClient() => new(jar => new LibraryHttpHandler((request, token) => SendAsync(jar, request, token)));

        private Task<HttpResponseMessage> SendAsync(CookieContainer jar, HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Uri uri = request.RequestUri!;
            if (!jar.GetCookies(uri).Cast<Cookie>().Any(cookie => cookie.Name == "MoodleSession" && cookie.Value == SessionValue))
                throw new InvalidOperationException("The simulated Moodle request did not carry the fixture session.");

            if (uri.AbsolutePath == "/mod/resource/view.php")
            {
                long id = QueryId(uri);
                RemoteFile file = resources[id];
                string revision = file.ResourceRevision?.ToString(CultureInfo.InvariantCulture) ?? "-2";
                string name = Uri.EscapeDataString(file.FileName);
                var redirect = new HttpResponseMessage(HttpStatusCode.SeeOther)
                {
                    Headers = { Location = new Uri($"/pluginfile.php/301/mod_resource/content/{revision}/{id}/{name}", UriKind.Relative) }
                };
                return Task.FromResult(redirect);
            }

            if (uri.AbsolutePath.StartsWith("/pluginfile.php/", StringComparison.Ordinal))
            {
                string[] parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 7 || !long.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out long id) ||
                    !resources.TryGetValue(id, out RemoteFile? file))
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                if (request.Method == HttpMethod.Head)
                    return Task.FromResult(Response(HttpStatusCode.OK, new HeadOnlyContent(), file));
                if (request.Method == HttpMethod.Get)
                {
                    Interlocked.Increment(ref _bodyRequests);
                    HttpContent content = bodyContent?.Invoke(id, file) ?? new ByteArrayContent(file.Bytes);
                    HttpStatusCode status = bodyStatus?.Invoke(id, file) ?? HttpStatusCode.OK;
                    return Task.FromResult(Response(status, content, file));
                }
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static long QueryId(Uri uri)
        {
            int start = uri.Query.IndexOf("id=", StringComparison.Ordinal);
            if (start < 0)
                throw new InvalidOperationException("The Moodle resource request has no ID.");
            start += 3;
            int end = uri.Query.IndexOf('&', start);
            if (end < 0)
                end = uri.Query.Length;
            return long.Parse(uri.Query.AsSpan(start, end - start), CultureInfo.InvariantCulture);
        }

        private static HttpResponseMessage Response(HttpStatusCode status, HttpContent content, RemoteFile file)
        {
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = file.FileName };
            if (file.ContentLength is { } length)
                content.Headers.ContentLength = length;
            if (file.LastModified is { } modified)
                content.Headers.LastModified = modified;
            var response = new HttpResponseMessage(status) { Content = content };
            if (file.ETag is { } etag)
                response.Headers.ETag = EntityTagHeaderValue.Parse(etag);
            return response;
        }
    }

    private sealed class LibraryHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private sealed class HeadOnlyContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.FromException(new InvalidOperationException("The test read a HEAD response body."));

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class EditDuringDownloadContent(string path, byte[] editedBytes, byte[] responseBytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await File.WriteAllBytesAsync(path, editedBytes, cancellationToken).ConfigureAwait(false);
            await stream.WriteAsync(responseBytes.AsMemory(), cancellationToken).ConfigureAwait(false);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = responseBytes.LongLength;
            return true;
        }
    }

    private sealed class BlockingDownloadContent(TaskCompletionSource started) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await stream.WriteAsync("partial"u8.ToArray(), cancellationToken).ConfigureAwait(false);
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class LibraryTestDirectory : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("moodle-library-regression-");
        internal string Path => _directory.FullName;
        public void Dispose() => _directory.Delete(recursive: true);
    }
}

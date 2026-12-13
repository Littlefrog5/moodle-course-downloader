using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using MoodleCourseDownloader.Core;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Test)> ZipActivityCases =>
    [
        ("ZIP preparation is metadata-only; members have stable independent keys and previews", ZipRowsAndKeys),
        ("ZIP expansion uses explicitly selected or verified recorded local sources first", ZipLocalSources),
        ("confirmed Moodle ZIP reads fetch the archive once and keep its parent independently selectable", ZipRemoteSourceAndSelection),
        ("failed ZIP refresh preserves the previous expanded rows, IDs and preview snapshot", ZipFailedRefreshPreservesSnapshot),
        ("ZIP cancellation and malformed, nested or tool archives never publish partial members", ZipCancellationAndUnsupportedArchives),
        ("ZIP encryption and compressed, per-member and aggregate size limits are enforced", ZipSecurityBounds),
        ("ZIP week naming preserves SHA-256 deduplication, KeepBoth and guarded Replace", ZipLibraryIncrementalUpdates),
        ("activity dismissals persist per account and course while cached titles and signatures update", ActivityDismissalAndCacheRestore)
    ];

    private static async Task ZipRowsAndKeys()
    {
        using var output = new BatchTestFolder();
        const long courseId = 9101;
        const long activityId = 91011;
        byte[] firstPdf = ZipTestPdf("first lecture");
        byte[] secondPdf = ZipTestPdf("second lecture");
        byte[] zipBytes = BuildZipFixture(
            ("Week 1/Lecture 1.pdf", firstPdf),
            ("Week 2/Lecture 1.pdf", secondPdf));
        var sources = new Dictionary<long, ZipTestFixture>
        {
            [activityId] = new("Weekly materials.zip", zipBytes)
        };
        var requests = new ConcurrentQueue<ZipTestRequest>();
        var batch = NewZipTestBatch(Path.Combine(output.Path, "first-run"), courseId, "Fixture course", sources, requests);

        BatchDownloadPreview metadata = await batch.PrepareAsync([Cookie]);
        Equal(1, metadata.Files.Count);
        BatchDownloadPreviewItem parentBefore = metadata.Files.Single();
        Equal(CourseZipState.Available, parentBefore.ZipState);
        Expect(requests.All(request => request.Method == HttpMethod.Head),
            "ZIP preparation must read metadata only and must not fetch the archive body.");

        string localZip = Path.Combine(output.Path, "Weekly materials.zip");
        await File.WriteAllBytesAsync(localZip, zipBytes);
        CourseZipExpansionResult expanded = await batch.ExpandZipFromLocalAsync(parentBefore.Id, localZip);
        Equal(CourseZipExpansionStatus.Expanded, expanded.Status);
        BatchDownloadPreviewItem parent = expanded.Preview.Files.Single(file => file.ZipMember is null);
        Equal(CourseZipState.Expanded, parent.ZipState);
        BatchDownloadPreviewItem[] members = expanded.Preview.Files.Where(file => file.ZipMember is not null)
            .OrderBy(file => file.ZipMember!.Path, StringComparer.Ordinal).ToArray();
        Equal(2, members.Length);
        Equal("Lecture 1.pdf", members[0].FileName);
        Equal("Lecture 1.pdf", members[1].FileName);
        Expect(members[0].SelectionKey != members[1].SelectionKey,
            "Same basenames in different ZIP folders must have independent selection keys.");
        Expect(members.All(member => member.SelectionKey != parent.SelectionKey),
            "A member must not reuse its parent ZIP selection key.");

        var repeatedRequests = new ConcurrentQueue<ZipTestRequest>();
        var repeated = NewZipTestBatch(Path.Combine(output.Path, "second-run"), courseId, "Fixture course", sources, repeatedRequests);
        BatchDownloadPreview repeatedMetadata = await repeated.PrepareAsync([Cookie]);
        CourseZipExpansionResult repeatedExpansion = await repeated.ExpandZipFromLocalAsync(
            repeatedMetadata.Files.Single().Id, localZip);
        var repeatedKeys = repeatedExpansion.Preview.Files.Where(file => file.ZipMember is not null)
            .ToDictionary(file => file.ZipMember!.Path, file => file.SelectionKey, StringComparer.Ordinal);
        foreach (BatchDownloadPreviewItem member in members)
            Equal(member.SelectionKey, repeatedKeys[member.ZipMember!.Path]);

        BatchDownloadPreviewItem selectedMember = members[0];
        MoodleCourseFileResult? memberPreview = await batch.PreviewZipMemberAsync(selectedMember);
        Expect(memberPreview is { Status: ProbeStatus.Success, PreviewExtension: ".pdf" } &&
            memberPreview.PreviewBytes!.SequenceEqual(firstPdf),
            "The preview should expose the selected member's original bytes.");

        batch.Confirm([new(selectedMember.Id, selectedMember.Assessment.Classification.Category)]);
        BatchDownloadSummary saved = await batch.RunAsync([Cookie]);
        Equal(1, saved.SavedCount);
        Equal(0, saved.Failures.Count);

        string courseDirectory = Path.Combine(saved.OutputDirectory, "Fixture course");
        string memberDirectory = Path.Combine(courseDirectory, selectedMember.Assessment.Classification.Category.ToString());
        string savedMember = Path.Combine(memberDirectory, selectedMember.FileName);
        Expect((await File.ReadAllBytesAsync(savedMember)).SequenceEqual(firstPdf),
            "The selected member should save its exact bytes.");
        Equal(1, Directory.EnumerateFiles(memberDirectory, "*.pdf", SearchOption.AllDirectories).Count());
        Expect(!requests.Concat(repeatedRequests).Any(request => request.Method == HttpMethod.Get),
            "Manual local expansion and member saving must not fetch the ZIP or its members from Moodle.");
    }

    private static async Task ZipLocalSources()
    {
        using var output = new BatchTestFolder();
        const long courseId = 9201;
        const long activityId = 92011;
        byte[] zipBytes = BuildZipFixture(("Week 1/Lecture 1.pdf", ZipTestPdf("local source")));
        var sources = new Dictionary<long, ZipTestFixture> { [activityId] = new("Week 1.zip", zipBytes) };
        var requests = new ConcurrentQueue<ZipTestRequest>();

        var manualBatch = NewZipTestBatch(Path.Combine(output.Path, "manual-output"), courseId, "Fixture course", sources, requests);
        BatchDownloadPreview manualRows = await manualBatch.PrepareAsync([Cookie]);
        string manualPath = Path.Combine(output.Path, "Week 1.zip");
        await File.WriteAllBytesAsync(manualPath, zipBytes);
        CourseZipExpansionResult needsSource = await manualBatch.ExpandZipFromLibraryAsync(
            manualRows.Files.Single().Id, CourseLibrarySnapshot.Empty);
        Equal(CourseZipExpansionStatus.NeedsSource, needsSource.Status);
        Equal(1, needsSource.Preview.Files.Count);
        CourseZipExpansionResult manual = await manualBatch.ExpandZipFromLocalAsync(manualRows.Files.Single().Id, manualPath);
        Equal(CourseZipExpansionStatus.Expanded, manual.Status);
        Equal(1, manual.Preview.Files.Count(file => file.ZipMember is not null));

        string libraryRoot = Path.Combine(output.Path, "library");
        Directory.CreateDirectory(libraryRoot);
        var libraryState = new CourseLibraryState();
        Expect(libraryState.SetRoot(courseId, libraryRoot), "The isolated library root should be accepted.");
        var recordedBatch = NewZipTestBatch(Path.Combine(output.Path, "recorded-output"), courseId, "Fixture course", sources, requests);
        BatchDownloadPreview recordedRows = await recordedBatch.PrepareAsync([Cookie]);
        BatchDownloadPreviewItem parent = recordedRows.Files.Single();
        string category = parent.Assessment.Classification.Category.ToString();
        string recordedDirectory = libraryState.Capture().ResolveDirectory(courseId, category)!;
        Directory.CreateDirectory(recordedDirectory);
        string recordedPath = Path.Combine(recordedDirectory, parent.FileName);
        await File.WriteAllBytesAsync(recordedPath, zipBytes);
        Expect(libraryState.RecordFile(new(parent.SelectionKey, recordedDirectory, recordedPath, null, ZipTestHash(zipBytes))),
            "The verified original ZIP should be recorded in the isolated library.");

        CourseZipExpansionResult recorded = await recordedBatch.ExpandZipFromLibraryAsync(parent.Id, libraryState.Capture());
        Equal(CourseZipExpansionStatus.Expanded, recorded.Status);
        Expect(recorded.Message.Contains("已核对下载记录及 SHA-256", StringComparison.Ordinal),
            "The SHA-256 verified formal library copy should be preferred.");

        var temporaryBatch = NewZipTestBatch(Path.Combine(output.Path, "temporary-output"), courseId, "Fixture course", sources, requests);
        BatchDownloadPreview temporaryRows = await temporaryBatch.PrepareAsync([Cookie]);
        CourseLibrarySnapshot temporaryLibrary = CourseLibrarySnapshot.Empty with
        {
            TemporaryDownloads = [new(temporaryRows.Files.Single().SelectionKey, manualPath)]
        };
        CourseZipExpansionResult temporary = await temporaryBatch.ExpandZipFromLibraryAsync(
            temporaryRows.Files.Single().Id, temporaryLibrary);
        Equal(CourseZipExpansionStatus.Expanded, temporary.Status);
        Expect(temporary.Message.Contains("此前下载位置", StringComparison.Ordinal),
            "A path recorded from a prior confirmed download should be reused.");
        Expect(requests.All(request => request.Method == HttpMethod.Head),
            "Neither source discovery nor any local expansion may fetch archive/member bodies.");
    }

    private static async Task ZipRemoteSourceAndSelection()
    {
        using var output = new BatchTestFolder();
        const long courseId = 9301;
        const long activityId = 93011;
        byte[] firstPdf = ZipTestPdf("remote lecture");
        byte[] ignoredPdf = ZipTestPdf("independently unselected");
        byte[] zipBytes = BuildZipFixture(
            ("Lecture 1.pdf", firstPdf),
            ("Lecture 2.pdf", ignoredPdf));
        var sources = new Dictionary<long, ZipTestFixture> { [activityId] = new("Week 3.zip", zipBytes) };
        var requests = new ConcurrentQueue<ZipTestRequest>();
        var batch = NewZipTestBatch(Path.Combine(output.Path, "remote-output"), courseId, "Fixture course", sources, requests);
        BatchDownloadPreview prepared = await batch.PrepareAsync([Cookie]);
        BatchDownloadPreviewItem parentBefore = prepared.Files.Single();
        Expect(requests.All(request => request.Method == HttpMethod.Head),
            "Preparing the review must not download the ZIP body.");

        CourseZipExpansionResult expanded = await batch.ExpandZipFromMoodleAsync(parentBefore.Id, [Cookie]);
        Equal(CourseZipExpansionStatus.Expanded, expanded.Status);
        BatchDownloadPreviewItem parent = expanded.Preview.Files.Single(file => file.ZipMember is null);
        BatchDownloadPreviewItem firstMember = expanded.Preview.Files.Single(file => file.ZipMember?.FileName == "Lecture 1.pdf");
        Equal(1, requests.Count(request => request.Method == HttpMethod.Get));

        batch.Confirm(
        [
            new(parent.Id, parent.Assessment.Classification.Category),
            new(firstMember.Id, firstMember.Assessment.Classification.Category)
        ]);
        BatchDownloadSummary saved = await batch.RunAsync([Cookie]);
        Equal(2, saved.SavedCount);
        Equal(0, saved.Failures.Count);
        Equal(1, requests.Count(request => request.Method == HttpMethod.Get));
        Expect(requests.Where(request => request.Method == HttpMethod.Get).All(request => request.Id == activityId),
            "Only the parent Moodle ZIP may be fetched; members must be read from the verified snapshot.");

        string courseDirectory = Path.Combine(saved.OutputDirectory, "Fixture course");
        string savedZip = Path.Combine(courseDirectory, parent.Assessment.Classification.Category.ToString(), parent.FileName);
        Expect((await File.ReadAllBytesAsync(savedZip)).SequenceEqual(zipBytes),
            "The original parent ZIP remains an independently selectable byte-for-byte download.");
        string savedPdf = Path.Combine(courseDirectory, firstMember.Assessment.Classification.Category.ToString(), firstMember.FileName);
        Expect((await File.ReadAllBytesAsync(savedPdf)).SequenceEqual(firstPdf),
            "The selected member should be saved from the reviewed archive snapshot.");
        Expect(!Directory.EnumerateFiles(courseDirectory, "*.pdf", SearchOption.AllDirectories)
            .Any(path => File.ReadAllBytes(path).SequenceEqual(ignoredPdf)),
            "An unselected member must remain unselected when its parent ZIP is downloaded.");
    }

    private static async Task ZipFailedRefreshPreservesSnapshot()
    {
        using var output = new BatchTestFolder();
        const long courseId = 9401;
        const long activityId = 94011;
        byte[] pdf = ZipTestPdf("known good preview");
        byte[] goodZip = BuildZipFixture(("Lecture 1.pdf", pdf));
        var sources = new Dictionary<long, ZipTestFixture> { [activityId] = new("Week 4.zip", goodZip) };
        var batch = NewZipTestBatch(Path.Combine(output.Path, "retry-output"), courseId, "Fixture course", sources);
        BatchDownloadPreview prepared = await batch.PrepareAsync([Cookie]);
        BatchDownloadPreviewItem originalParent = prepared.Files.Single();
        string localPath = Path.Combine(output.Path, "Week 4.zip");
        await File.WriteAllBytesAsync(localPath, goodZip);

        CourseZipExpansionResult first = await batch.ExpandZipFromLocalAsync(originalParent.Id, localPath);
        Equal(CourseZipExpansionStatus.Expanded, first.Status);
        BatchDownloadPreviewItem[] previousMembers = first.Preview.Files.Where(file => file.ZipMember is not null).ToArray();
        Equal(1, previousMembers.Length);

        await File.WriteAllBytesAsync(localPath, "not a ZIP"u8.ToArray());
        CourseZipExpansionResult retry = await batch.ExpandZipFromLocalAsync(originalParent.Id, localPath);
        Equal(CourseZipExpansionStatus.Unavailable, retry.Status);
        BatchDownloadPreviewItem retainedParent = retry.Preview.Files.Single(file => file.ZipMember is null);
        Equal(CourseZipState.Expanded, retainedParent.ZipState);
        Expect(retainedParent.ZipMessage is { } message &&
            message.Contains("保留上次的 1 份快照", StringComparison.Ordinal) &&
            message.Contains("本次未更新", StringComparison.Ordinal),
            "The parent row should explain that the failed retry left the previous expansion intact.");
        BatchDownloadPreviewItem retainedMember = retry.Preview.Files.Single(file => file.ZipMember is not null);
        Equal(previousMembers[0].Id, retainedMember.Id);
        Equal(previousMembers[0].SelectionKey, retainedMember.SelectionKey);
        Equal(previousMembers[0].ZipMember, retainedMember.ZipMember);
        MoodleCourseFileResult? retainedPreview = await batch.PreviewZipMemberAsync(retainedMember);
        Expect(retainedPreview is { Status: ProbeStatus.Success } &&
            retainedPreview.PreviewBytes!.SequenceEqual(pdf),
            "A failed refresh must keep the previous member snapshot usable.");
    }

    private static async Task ZipCancellationAndUnsupportedArchives()
    {
        using var output = new BatchTestFolder();
        const long courseId = 9501;
        byte[] goodZip = BuildZipFixture(("Lecture 1.pdf", ZipTestPdf("safe")));
        byte[] nestedZip = BuildZipFixture(("tools/embedded.zip", [0x50, 0x4b, 0x03, 0x04]));
        byte[] nonCoursewareZip = BuildZipFixture(("setup.exe", [1, 2, 3]));
        byte[] toolPackage = BuildZipFixture(("Lecture 1.pdf", ZipTestPdf("must stay in tool package")));
        byte[] brokenZip = [0x50, 0x4b, 0x03, 0x04, 0x00];
        var sources = new Dictionary<long, ZipTestFixture>
        {
            [95011] = new("Week 1.zip", goodZip),
            [95012] = new("Week 2.zip", nestedZip),
            [95013] = new("Week 3.zip", nonCoursewareZip),
            [95014] = new("WIN7 64-bit for MASM.zip", toolPackage),
            [95015] = new("Week 5.zip", brokenZip)
        };
        var requests = new ConcurrentQueue<ZipTestRequest>();
        var batch = NewZipTestBatch(Path.Combine(output.Path, "unsupported-output"), courseId, "Fixture course", sources, requests);
        BatchDownloadPreview prepared = await batch.PrepareAsync([Cookie]);

        foreach (long id in new long[] { 95012, 95013, 95014, 95015 })
        {
            BatchDownloadPreviewItem parent = prepared.Files.Single(file => file.ActivityId == id);
            Equal(id == 95014, parent.ZipOriginalOnly);
            string localPath = Path.Combine(output.Path, parent.FileName);
            await File.WriteAllBytesAsync(localPath, sources[id].Bytes);
            CourseZipExpansionResult rejected = await batch.ExpandZipFromLocalAsync(parent.Id, localPath);
            Equal(CourseZipExpansionStatus.Unavailable, rejected.Status);
            Equal(0, rejected.Preview.Files.Count(file => file.ZipMember is not null && file.ActivityId == id));
            Equal(CourseZipState.Unavailable,
                rejected.Preview.Files.Single(file => file.ActivityId == id && file.ZipMember is null).ZipState);
        }
        Expect(!requests.Any(request => request.Method == HttpMethod.Get),
            "Rejected local archives must not cause remote reads.");
        Expect(File.ReadAllBytes(Path.Combine(output.Path, "Week 2.zip")).SequenceEqual(nestedZip) &&
            File.ReadAllBytes(Path.Combine(output.Path, "WIN7 64-bit for MASM.zip")).SequenceEqual(toolPackage),
            "Rejected nested/tool ZIP inputs should remain unchanged.");

        var cancelledRequests = new ConcurrentQueue<ZipTestRequest>();
        var cancelledBatch = NewZipTestBatch(Path.Combine(output.Path, "cancelled-output"), courseId + 1,
            "Fixture course", new Dictionary<long, ZipTestFixture> { [95111] = new("Week 1.zip", goodZip) }, cancelledRequests);
        BatchDownloadPreview cancelPreview = await cancelledBatch.PrepareAsync([Cookie]);
        string cancelPath = Path.Combine(output.Path, "cancelled.zip");
        await File.WriteAllBytesAsync(cancelPath, goodZip);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            await cancelledBatch.ExpandZipFromLocalAsync(cancelPreview.Files.Single().Id, cancelPath,
                token: cancellation.Token);
            throw new InvalidOperationException("A pre-cancelled expansion returned a result.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        BatchDownloadPreview afterCancel = await cancelledBatch.PrepareAsync([Cookie]);
        Equal(1, afterCancel.Files.Count);
        Equal(CourseZipState.Available, afterCancel.Files.Single().ZipState);
        Equal(0, afterCancel.Files.Count(file => file.ZipMember is not null));
    }

    private static async Task ZipSecurityBounds()
    {
        using var output = new BatchTestFolder();
        const long courseId = 9601;
        byte[] single = BuildZipFixture(("Lecture.pdf", ZipTestPdf("small")));
        byte[] encrypted = PatchZipEncryptionFlags(single);
        byte[] oversizedMember = PatchZipUncompressedSizes(single, [CourseZipArchive.MaxMemberBytes + 1L]);
        byte[] aggregate = BuildZipFixture(
            ("a.pdf", ZipTestPdf("a")),
            ("b.pdf", ZipTestPdf("b")),
            ("c.pdf", ZipTestPdf("c")));
        long eachAggregateMember = CourseZipArchive.MaxExpandedBytes / 3L + 1;
        byte[] oversizedAggregate = PatchZipUncompressedSizes(aggregate,
            [eachAggregateMember, eachAggregateMember, eachAggregateMember]);
        var fixtures = new Dictionary<long, ZipTestFixture>
        {
            [96011] = new("encrypted.zip", encrypted),
            [96012] = new("member-limit.zip", oversizedMember),
            [96013] = new("aggregate-limit.zip", oversizedAggregate),
            [96014] = new("archive-limit.zip", [])
        };
        var batch = NewZipTestBatch(Path.Combine(output.Path, "limits-output"), courseId, "Fixture course", fixtures);
        BatchDownloadPreview prepared = await batch.PrepareAsync([Cookie]);

        foreach (long id in new long[] { 96011, 96012, 96013 })
        {
            BatchDownloadPreviewItem parent = prepared.Files.Single(file => file.ActivityId == id);
            string path = Path.Combine(output.Path, parent.FileName);
            await File.WriteAllBytesAsync(path, fixtures[id].Bytes);
            CourseZipExpansionResult rejected = await batch.ExpandZipFromLocalAsync(parent.Id, path);
            Equal(CourseZipExpansionStatus.Unavailable, rejected.Status);
            Equal(0, rejected.Preview.Files.Count(file => file.ActivityId == id && file.ZipMember is not null));
            Expect(rejected.Message.Contains("加密", StringComparison.Ordinal) ||
                rejected.Message.Contains("大小超出安全限制", StringComparison.Ordinal),
                "Encryption and declared expansion sizes should be rejected before extraction.");
        }

        BatchDownloadPreviewItem largeParent = prepared.Files.Single(file => file.ActivityId == 96014);
        string largePath = Path.Combine(output.Path, largeParent.FileName);
        using (var sparse = new FileStream(largePath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            sparse.SetLength((long)CourseZipArchive.MaxArchiveBytes + 1);
        CourseZipExpansionResult tooLarge = await batch.ExpandZipFromLocalAsync(largeParent.Id, largePath);
        Equal(CourseZipExpansionStatus.Unavailable, tooLarge.Status);
        Equal(0, tooLarge.Preview.Files.Count(file => file.ActivityId == largeParent.ActivityId && file.ZipMember is not null));
        Expect(tooLarge.Message.Contains("64 MiB", StringComparison.Ordinal),
            "An oversized archive should be rejected from its length without reading its body.");
    }

    private static async Task ZipLibraryIncrementalUpdates()
    {
        using var output = new BatchTestFolder();
        const long courseId = 9701;
        const long activityId = 97011;
        string courseName = "CST301 Principles of Computer Composition";
        byte[] firstV1 = ZipTestPdf("lecture one v1");
        byte[] secondV1 = ZipTestPdf("lecture two v1");
        string libraryRoot = Path.Combine(output.Path, "library");
        Directory.CreateDirectory(libraryRoot);
        var library = new CourseLibraryState();
        Expect(library.SetRoot(courseId, libraryRoot), "The isolated library root should be accepted.");

        var v1Sources = new Dictionary<long, ZipTestFixture>
        {
            [activityId] = new("Week 1.zip", BuildZipFixture(("Lecture 1.pdf", firstV1), ("Lecture 2.pdf", secondV1)))
        };
        var v1Batch = NewZipTestBatch(Path.Combine(output.Path, "v1-output"), courseId, courseName, v1Sources);
        BatchDownloadPreview v1Prepared = await v1Batch.PrepareAsync([Cookie]);
        string sourceV1 = Path.Combine(output.Path, "Week 1 v1.zip");
        await File.WriteAllBytesAsync(sourceV1, v1Sources[activityId].Bytes);
        CourseZipExpansionResult v1Expanded = await v1Batch.ExpandZipFromLocalAsync(v1Prepared.Files.Single().Id, sourceV1);
        BatchDownloadPreviewItem[] v1Members = v1Expanded.Preview.Files.Where(file => file.ZipMember is not null).ToArray();
        Equal(2, v1Members.Length);
        var byName = v1Members.ToDictionary(file => file.FileName, StringComparer.Ordinal);
        BatchDownloadPreviewItem first = byName["Lecture 1.pdf"];
        BatchDownloadPreviewItem second = byName["Lecture 2.pdf"];
        string lectureDirectory = library.Capture().ResolveDirectory(courseId, CourseMaterialCategory.Lecture.ToString())!;
        Directory.CreateDirectory(lectureDirectory);

        string identicalPath = Path.Combine(lectureDirectory, first.FileName);
        string conflictingPath = Path.Combine(lectureDirectory, second.FileName);
        await File.WriteAllBytesAsync(identicalPath, firstV1);
        byte[] preExistingUserBytes = ZipTestPdf("untracked user copy");
        await File.WriteAllBytesAsync(conflictingPath, preExistingUserBytes);
        Expect(library.SetDownloadWeekPrefix(courseId, true), "Enable week naming with pre-existing original names.");
        var scope = new CourseLibraryMatchScope(v1Expanded.Preview.Files, new HashSet<long> { courseId },
            new Dictionary<long, string>());
        CourseLibraryFileState[] initial = CourseLibraryInspector.Inspect(library.Capture(), v1Members,
            new Dictionary<string, MoodleFileVersion>(),
            scope: scope).ToArray();
        CourseLibraryFileState exactDuplicate = initial.Single(state => state.Key == first.SelectionKey);
        Equal(CourseLibraryFileStatus.Current, exactDuplicate.Status);
        CourseLibraryFileRecord shaBaseline = CourseLibraryInspector.VerifiedZipMatches([exactDuplicate]).Single();
        Equal(ZipTestHash(firstV1), shaBaseline.Sha256);
        Expect(library.RecordFile(shaBaseline), "An exact SHA-256 verified ZIP member should establish its baseline.");

        CourseLibraryFileState localConflict = initial.Single(state => state.Key == second.SelectionKey);
        Equal(CourseLibraryFileStatus.ExistingUnknown, localConflict.Status);
        Expect(localConflict.CanKeepBoth, "A different untracked local file should only allow an explicit KeepBoth.");
        CourseLibraryTransferPlan keepBoth = localConflict.Plan("KeepBoth", localConflict.DecisionToken)
            ?? throw new InvalidOperationException("A confirmed KeepBoth plan was not offered.");
        v1Batch.ConfirmLibrary([new(second.Id, second.Assessment.Classification.Category) { PrefixDownloadWeek = true }],
            Path.Combine(output.Path, "v1-library-output"),
            new Dictionary<int, CourseLibraryTransferPlan> { [second.Id] = keepBoth }, library.RecordFile);
        BatchDownloadSummary kept = await v1Batch.RunAsync([Cookie]);
        Equal(1, kept.SavedCount);
        Expect((await File.ReadAllBytesAsync(conflictingPath)).SequenceEqual(preExistingUserBytes),
            "KeepBoth must not overwrite an untracked same-name file.");
        string secondTrackedPath = library.Capture().FindFile(second.SelectionKey, lectureDirectory)!.Path;
        Equal("Week1-Lecture 2 (Moodle新版).pdf", Path.GetFileName(secondTrackedPath));
        Expect(!string.Equals(secondTrackedPath, conflictingPath, StringComparison.OrdinalIgnoreCase) &&
            (await File.ReadAllBytesAsync(secondTrackedPath)).SequenceEqual(secondV1),
            "KeepBoth should save the ZIP member to a separate path and record that path.");

        CourseLibraryFileState[] deduped = CourseLibraryInspector.Inspect(library.Capture(), v1Members,
            new Dictionary<string, MoodleFileVersion>()).ToArray();
        Expect(deduped.All(state => state.Status == CourseLibraryFileStatus.Current && state.Plan() is null),
            "Matching ZIP member SHA-256 baselines should suppress duplicate downloads.");

        byte[] firstV2 = ZipTestPdf("lecture one v2");
        byte[] secondV2 = ZipTestPdf("lecture two v2");
        var v2Sources = new Dictionary<long, ZipTestFixture>
        {
            [activityId] = new("Week 1.zip", BuildZipFixture(("Lecture 1.pdf", firstV2), ("Lecture 2.pdf", secondV2)))
        };
        var v2Batch = NewZipTestBatch(Path.Combine(output.Path, "v2-output"), courseId, courseName, v2Sources);
        BatchDownloadPreview v2Prepared = await v2Batch.PrepareAsync([Cookie]);
        string sourceV2 = Path.Combine(output.Path, "Week 1 v2.zip");
        await File.WriteAllBytesAsync(sourceV2, v2Sources[activityId].Bytes);
        CourseZipExpansionResult v2Expanded = await v2Batch.ExpandZipFromLocalAsync(v2Prepared.Files.Single().Id, sourceV2);
        BatchDownloadPreviewItem[] v2Members = v2Expanded.Preview.Files.Where(file => file.ZipMember is not null).ToArray();
        Expect(v1Members.ToDictionary(file => file.ZipMember!.Path, file => file.SelectionKey)
                .All(pair => v2Members.Single(file => file.ZipMember!.Path == pair.Key).SelectionKey == pair.Value),
            "Updating ZIP contents must retain member keys when archive paths stay the same.");
        CourseLibraryFileState[] updates = CourseLibraryInspector.Inspect(library.Capture(), v2Members,
            new Dictionary<string, MoodleFileVersion>()).ToArray();
        Expect(updates.All(state => state.Status == CourseLibraryFileStatus.UpdateAvailable),
            "Changed ZIP member SHA-256 validators should appear as incremental updates.");
        var replacePlans = updates.ToDictionary(state => v2Members.Single(file => file.SelectionKey == state.Key).Id,
            state => state.Plan("Replace", state.DecisionToken)
                ?? throw new InvalidOperationException("A verified ZIP member update should allow guarded Replace."));
        v2Batch.ConfirmLibrary(v2Members.Select(file =>
                new BatchDownloadSelection(file.Id, file.Assessment.Classification.Category) { PrefixDownloadWeek = true }).ToArray(),
            Path.Combine(output.Path, "v2-library-output"), replacePlans, library.RecordFile);
        BatchDownloadSummary replaced = await v2Batch.RunAsync([Cookie]);
        Equal(2, replaced.SavedCount);
        Equal(2, replaced.LibraryUpdatedCount);
        Equal(2, replaced.LibraryBackups.Count);
        Expect((await File.ReadAllBytesAsync(identicalPath)).SequenceEqual(firstV2),
            "Replace should install the approved new member bytes.");
        Expect((await File.ReadAllBytesAsync(secondTrackedPath)).SequenceEqual(secondV2),
            "Replace should update the independently tracked KeepBoth copy.");
        Expect(replaced.LibraryBackups.Select(path => ZipTestHash(File.ReadAllBytes(path))).Order()
                .SequenceEqual(new[] { ZipTestHash(firstV1), ZipTestHash(secondV1) }.Order()) &&
            library.Capture().FindFile(first.SelectionKey, lectureDirectory)?.Path == identicalPath &&
            library.Capture().FindFile(second.SelectionKey, lectureDirectory)?.Path == secondTrackedPath,
            "Replace should preserve both tracked paths and keep exactly the prior verified bytes in backups.");

        byte[] localEdit = ZipTestPdf("user edit after v2");
        await File.WriteAllBytesAsync(identicalPath, localEdit);
        byte[] firstV3 = ZipTestPdf("lecture one v3");
        var v3Sources = new Dictionary<long, ZipTestFixture>
        {
            [activityId] = new("Week 1.zip", BuildZipFixture(("Lecture 1.pdf", firstV3), ("Lecture 2.pdf", secondV2)))
        };
        var v3Batch = NewZipTestBatch(Path.Combine(output.Path, "v3-output"), courseId, courseName, v3Sources);
        BatchDownloadPreview v3Prepared = await v3Batch.PrepareAsync([Cookie]);
        string sourceV3 = Path.Combine(output.Path, "Week 1 v3.zip");
        await File.WriteAllBytesAsync(sourceV3, v3Sources[activityId].Bytes);
        CourseZipExpansionResult v3Expanded = await v3Batch.ExpandZipFromLocalAsync(v3Prepared.Files.Single().Id, sourceV3);
        BatchDownloadPreviewItem v3First = v3Expanded.Preview.Files.Single(file => file.ZipMember?.FileName == "Lecture 1.pdf");
        CourseLibraryFileState conflict = CourseLibraryInspector.Inspect(library.Capture(), [v3First],
            new Dictionary<string, MoodleFileVersion>()).Single();
        Equal(CourseLibraryFileStatus.Conflict, conflict.Status);
        CourseLibraryTransferPlan safeKeepBoth = conflict.Plan("KeepBoth", conflict.DecisionToken)
            ?? throw new InvalidOperationException("A local edit and ZIP update should only allow KeepBoth.");
        v3Batch.ConfirmLibrary([new(v3First.Id, v3First.Assessment.Classification.Category) { PrefixDownloadWeek = true }],
            Path.Combine(output.Path, "v3-library-output"),
            new Dictionary<int, CourseLibraryTransferPlan> { [v3First.Id] = safeKeepBoth }, library.RecordFile);
        BatchDownloadSummary v3Saved = await v3Batch.RunAsync([Cookie]);
        Equal(1, v3Saved.SavedCount);
        Expect((await File.ReadAllBytesAsync(identicalPath)).SequenceEqual(localEdit),
            "KeepBoth must preserve a user edit to a tracked ZIP member.");
        string v3SeparatePath = library.Capture().FindFile(v3First.SelectionKey, lectureDirectory)!.Path;
        Equal("Week1-Lecture 1 (Moodle新版).pdf", Path.GetFileName(v3SeparatePath));
        Expect(!string.Equals(v3SeparatePath, identicalPath, StringComparison.OrdinalIgnoreCase) &&
            (await File.ReadAllBytesAsync(v3SeparatePath)).SequenceEqual(firstV3),
            "KeepBoth should save the new ZIP member beside the locally edited file.");
    }

    private static async Task ActivityDismissalAndCacheRestore()
    {
        using var output = new BatchTestFolder();
        const long courseId = 9801;
        const string courseName = "CST207 Design and Analysis of Algorithms";
        var account = new SavedMoodleAccount(Guid.NewGuid(), Guid.NewGuid(), "fixture-account");
        var otherAccount = account with { Id = Guid.NewGuid(), Username = "fixture-other" };
        var revisedAccount = account with { Revision = Guid.NewGuid() };
        IReadOnlyList<MoodleCourseSection> sections = NoticeFixtureSections();

        CourseActivityNotice first = CourseActivityNotice.FromDirectory(courseId, courseName, sections,
            CourseLibrarySnapshot.Empty) ?? throw new InvalidOperationException("The fixture should contain activities.");
        Equal(2, first.Items.Count);
        Equal("forum|assign", string.Join('|', first.Items.Select(item => item.Module)));
        Equal("Announcements|Assignment 1", string.Join('|', first.Items.Select(item => item.Name)));
        CourseActivityNotice reordered = CourseActivityNotice.FromDirectory(courseId, courseName,
            [new("General", sections[0].Items.Reverse().ToArray())], CourseLibrarySnapshot.Empty)!;
        Equal(first.Signature, reordered.Signature);

        var libraryStore = new CourseLibraryStore(Path.Combine(output.Path, "library-store"));
        var state = new CourseLibraryState(persist: snapshot => libraryStore.Save(account, snapshot));
        Expect(state.DismissActivityNotice(courseId, first.Signature), "The account-scoped dismissal should persist.");
        var dismissedSnapshot = libraryStore.Load(account)
            ?? throw new InvalidOperationException("The DPAPI library snapshot did not restore.");
        Expect(dismissedSnapshot.ActivityNoticeDismissals.TryGetValue(courseId, out string? savedSignature) &&
            savedSignature == first.Signature, "The dismissed activity signature should be stored by course.");
        string protectedPath = Path.Combine(output.Path, "library-store",
            $"library-{account.Id:N}-{account.Revision:N}.dpapi");
        Expect(File.ReadAllBytes(protectedPath).AsSpan().IndexOf(Encoding.UTF8.GetBytes(first.Signature)) < 0,
            "The activity signature should remain inside the DPAPI-protected snapshot.");
        Expect(libraryStore.Load(otherAccount) is null && libraryStore.Load(revisedAccount) is null,
            "Dismissal state must not leak across account identities or account revisions.");

        CourseActivityNotice reopened = CourseActivityNotice.FromDirectory(courseId, courseName, sections,
            dismissedSnapshot) ?? throw new InvalidOperationException("The restored notice should be available.");
        Expect(reopened.Dismissed, "The same account and unchanged course activity list should stay dismissed.");
        CourseActivityNotice otherCourse = CourseActivityNotice.FromDirectory(courseId + 1, courseName, sections,
            dismissedSnapshot)!;
        Expect(!otherCourse.Dismissed, "A dismissal for one course must not dismiss another course.");

        IReadOnlyList<MoodleCourseSection> updatedSections = NoticeFixtureSections(assignmentName: "Assignment 2");
        CourseActivityNotice updated = CourseActivityNotice.FromDirectory(courseId, courseName, updatedSections,
            dismissedSnapshot)!;
        Expect(updated.Signature != first.Signature && !updated.Dismissed,
            "A changed activity list should receive a new signature and reopen the notice.");

        var catalogStore = new CourseCatalogStore(Path.Combine(output.Path, "catalog-store"));
        var catalog = new CourseCatalogSnapshot(
            [new(courseId, courseName)],
            [new(courseId, sections, [], [])],
            new Dictionary<string, CourseMaterialCategory>());
        Expect(catalogStore.Save(account, catalog), "The account-scoped activity title cache should save.");
        CourseCatalogSnapshot restoredCatalog = catalogStore.Load(account)
            ?? throw new InvalidOperationException("The DPAPI activity title cache did not restore.");
        var offlineClient = Client((_, _, _) => throw new InvalidOperationException("Restoring cached activity titles attempted network access."));
        var offlineCache = new CourseReviewCache(offlineClient, []);
        offlineCache.Restore(restoredCatalog);
        IReadOnlyList<MoodleCourseSection> cachedSections = offlineCache.FindDirectory(courseId)
            ?? throw new InvalidOperationException("The activity directory was not available offline.");
        CourseActivityNotice offlineNotice = CourseActivityNotice.FromDirectory(courseId, courseName,
            cachedSections, dismissedSnapshot)!;
        Equal(first.Signature, offlineNotice.Signature);
        Equal("Announcements|Assignment 1", string.Join('|', offlineNotice.Items.Select(item => item.Name)));
        Expect(offlineNotice.Dismissed, "The offline cached title list should preserve the matching dismissal.");
        CourseActivityNotice offlineUpdated = CourseActivityNotice.FromDirectory(courseId, courseName,
            NoticeFixtureSections(assignmentName: "Assignment 2"), dismissedSnapshot)!;
        Expect(!offlineUpdated.Dismissed, "An updated cached activity list should reopen a prior dismissal.");
    }

    private static async Task<int> VerifyCst301Zips(string courseRootArgument)
    {
        string suppliedRoot = Path.GetFullPath(courseRootArgument);
        bool suppliedMoodleFolder = string.Equals(Path.GetFileName(suppliedRoot), "Moodle课件", StringComparison.OrdinalIgnoreCase);
        string archiveRoot = suppliedMoodleFolder ? suppliedRoot : Path.Combine(suppliedRoot, "Moodle课件");
        string courseRoot = suppliedMoodleFolder
            ? Directory.GetParent(suppliedRoot)?.FullName ?? throw new DirectoryNotFoundException("Moodle课件 has no parent course directory.")
            : suppliedRoot;
        string lectureSource = Path.Combine(courseRoot, "Lecture");
        string tutorialSource = Path.Combine(courseRoot, "Tutorial");
        int[] weeks = [1, 3, 4, 5, 6, 8, 9];
        var archivePaths = weeks.Select(week => Path.Combine(archiveRoot, $"Week {week}", $"Week {week}.zip")).ToArray();
        foreach (string archivePath in archivePaths)
            if (!File.Exists(archivePath))
                throw new FileNotFoundException("A required CST301 weekly ZIP was not found.", archivePath);
        if (!Directory.Exists(lectureSource) || !Directory.Exists(tutorialSource))
            throw new DirectoryNotFoundException("The course root must contain existing Lecture and Tutorial directories.");

        string[] originalPaths = archivePaths
            .Concat(Directory.EnumerateFiles(lectureSource, "*", SearchOption.AllDirectories))
            .Concat(Directory.EnumerateFiles(tutorialSource, "*", SearchOption.AllDirectories))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        Dictionary<string, string> sourceBefore = originalPaths.ToDictionary(path => path,
            path => ZipTestHash(File.ReadAllBytes(path)), StringComparer.OrdinalIgnoreCase);
        var fixtures = weeks.Select((week, index) => new
        {
            Id = 98101L + week,
            Week = week,
            Path = archivePaths[index]
        }).ToDictionary(item => item.Id,
            item => new ZipTestFixture(Path.GetFileName(item.Path), []));
        var sourceIds = weeks.Select(week => (Week: week, Id: 98101L + week)).ToDictionary(item => item.Week, item => item.Id);

        using var isolated = new BatchTestFolder();
        var requests = new ConcurrentQueue<ZipTestRequest>();
        const string courseName = "CST301 Principles of Computer Composition";
        var batch = NewZipTestBatch(Path.Combine(isolated.Path, "expanded"), 98101,
            courseName, fixtures, requests);
        BatchDownloadPreview prepared = await batch.PrepareAsync([Cookie]);
        Equal(weeks.Length, prepared.Files.Count);
        Expect(requests.All(request => request.Method == HttpMethod.Head),
            "CST301 verification preparation must stay metadata-only.");

        foreach (int week in weeks)
        {
            long id = sourceIds[week];
            BatchDownloadPreviewItem parent = prepared.Files.Single(file => file.ActivityId == id);
            CourseZipExpansionResult expanded = await batch.ExpandZipFromLocalAsync(parent.Id, archivePaths[Array.IndexOf(weeks, week)]);
            Equal(CourseZipExpansionStatus.Expanded, expanded.Status);
        }

        BatchDownloadPreview latest = await batch.PrepareAsync([Cookie]);
        BatchDownloadPreviewItem[] members = latest.Files.Where(file => file.ZipMember is not null).ToArray();
        Console.WriteLine($"CST301 stage 1/5: expanded archives={weeks.Length}/{weeks.Length}, members={members.Length}");
        Equal(28, members.Length);
        int lectureMemberCount = members.Count(file => file.Assessment.Classification.Category == CourseMaterialCategory.Lecture);
        int tutorialMemberCount = members.Count(file => file.Assessment.Classification.Category == CourseMaterialCategory.Tutorial);
        Console.WriteLine($"CST301 stage 2/5: classified Lecture={lectureMemberCount}, Tutorial={tutorialMemberCount}");
        Equal(15, lectureMemberCount);
        Equal(13, tutorialMemberCount);

        batch.Confirm(members.Select(file =>
            new BatchDownloadSelection(file.Id, file.Assessment.Classification.Category)).ToArray());
        BatchDownloadSummary result = await batch.RunAsync([]);
        Equal(28, result.SavedCount);
        Equal(0, result.Failures.Count);
        Expect(requests.All(request => request.Method == HttpMethod.Head),
            "The isolated local CST301 extraction should not send archive or member GETs.");

        string extractedLecture = Path.Combine(result.OutputDirectory, courseName, CourseMaterialCategory.Lecture.ToString());
        string extractedTutorial = Path.Combine(result.OutputDirectory, courseName, CourseMaterialCategory.Tutorial.ToString());
        string[] lectureFiles = Directory.EnumerateFiles(extractedLecture, "*.pdf", SearchOption.AllDirectories).ToArray();
        string[] tutorialFiles = Directory.EnumerateFiles(extractedTutorial, "*.pdf", SearchOption.AllDirectories).ToArray();
        Console.WriteLine($"CST301 stage 3/5: output Lecture={lectureFiles.Length}, Tutorial={tutorialFiles.Length}");
        Equal(15, lectureFiles.Length);
        Equal(13, tutorialFiles.Length);
        string[] sourceLecturePaths = Directory.EnumerateFiles(lectureSource, "*.pdf", SearchOption.AllDirectories).ToArray();
        string[] sourceTutorialPaths = Directory.EnumerateFiles(tutorialSource, "*.pdf", SearchOption.AllDirectories).ToArray();
        string[] extractedLectureHashes = lectureFiles.Select(path => ZipTestHash(File.ReadAllBytes(path))).ToArray();
        string[] extractedTutorialHashes = tutorialFiles.Select(path => ZipTestHash(File.ReadAllBytes(path))).ToArray();
        Dictionary<string, int> sourceLectureHashes = ZipTestHashCounts(sourceLecturePaths);
        Dictionary<string, int> sourceTutorialHashes = ZipTestHashCounts(sourceTutorialPaths);
        int lectureMatches = CountZipHashSubsetMatches(extractedLectureHashes, sourceLectureHashes);
        int tutorialMatches = CountZipHashSubsetMatches(extractedTutorialHashes, sourceTutorialHashes);
        Console.WriteLine($"CST301 stage 4/5: SHA-256 subset Lecture={lectureMatches}/{extractedLectureHashes.Length} (source {sourceLecturePaths.Length}), Tutorial={tutorialMatches}/{extractedTutorialHashes.Length} (source {sourceTutorialPaths.Length})");
        Equal(15, lectureMatches);
        Equal(13, tutorialMatches);
        Expect(lectureMatches == extractedLectureHashes.Length,
            "Every extracted Lecture PDF must match an existing Lecture SHA-256 entry, respecting duplicate counts.");
        Expect(tutorialMatches == extractedTutorialHashes.Length,
            "Every extracted Tutorial PDF must match an existing Tutorial SHA-256 entry, respecting duplicate counts.");

        string[] originalPathsAfter = archivePaths
            .Concat(Directory.EnumerateFiles(lectureSource, "*", SearchOption.AllDirectories))
            .Concat(Directory.EnumerateFiles(tutorialSource, "*", SearchOption.AllDirectories))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        Dictionary<string, string> sourceAfter = originalPathsAfter.ToDictionary(path => path,
            path => ZipTestHash(File.ReadAllBytes(path)), StringComparer.OrdinalIgnoreCase);
        Expect(sourceBefore.Count == sourceAfter.Count && sourceBefore.All(pair =>
                sourceAfter.TryGetValue(pair.Key, out string? hash) && hash == pair.Value),
            "CST301 source ZIPs and existing category files must remain byte-for-byte unchanged.");
        Console.WriteLine("CST301 stage 5/5: source ZIPs and existing category files unchanged");
        Console.WriteLine($"CST301 ZIP verification: {weeks.Length} archives, {members.Length} PDFs; Lecture {lectureMatches}/15 SHA-256 subset matches, Tutorial {tutorialMatches}/13; source files unchanged; Moodle GETs 0.");
        return 0;
    }

    private static Dictionary<string, int> ZipTestHashCounts(IEnumerable<string> paths) =>
        paths.Select(path => ZipTestHash(File.ReadAllBytes(path)))
            .GroupBy(hash => hash, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

    private static int CountZipHashSubsetMatches(IEnumerable<string> extractedHashes,
        IReadOnlyDictionary<string, int> sourceHashes)
    {
        var remaining = sourceHashes.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        int matches = 0;
        foreach (string hash in extractedHashes)
        {
            if (!remaining.TryGetValue(hash, out int count) || count == 0) continue;
            remaining[hash] = count - 1;
            matches++;
        }
        return matches;
    }

    private static CourseActivityNoticeItem NoticeFixtureItem(long id, string name, string module, long revision) =>
        new(id, name, module, "General", revision);

    private static IReadOnlyList<MoodleCourseSection> NoticeFixtureSections(string assignmentName = "Assignment 1")
    {
        MoodleCourseItem Item(long id, string name, string module, long revision) =>
            new(id, name, module, new Uri(MoodleClient.Origin, $"/mod/{module}/view.php?id={id}"))
            { ContentRevision = revision };
        return
        [
            new("General",
            [
                Item(98011, "Announcements", "forum", 5),
                Item(98012, assignmentName, "assign", 7)
            ])
        ];
    }

    private static CourseBatchDownload NewZipTestBatch(string destination, long courseId, string courseName,
        IReadOnlyDictionary<long, ZipTestFixture> sources, ConcurrentQueue<ZipTestRequest>? requests = null)
    {
        MoodleCourseItem[] items = sources.Select(pair => BatchItem(pair.Key) with
        {
            Name = Path.GetFileNameWithoutExtension(pair.Value.FileName)
        }).ToArray();
        MoodleClient client = Client((_, request, _) =>
        {
            long id = FileRequestId(request);
            if (!sources.TryGetValue(id, out ZipTestFixture? fixture))
                throw new InvalidOperationException($"Unexpected fixture resource {id}.");
            requests?.Enqueue(new(request.Method, id));
            byte[] responseBytes = request.Method == HttpMethod.Head ? [] : fixture.Bytes;
            return Task.FromResult(BatchAttachment(fixture.FileName, responseBytes));
        });
        return new CourseBatchDownload(client,
            [new(courseId, courseName, [new("Week materials", items)])], destination);
    }

    private static byte[] BuildZipFixture(params (string Path, byte[] Bytes)[] files)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string path, byte[] bytes) in files)
            {
                ZipArchiveEntry entry = archive.CreateEntry(path, CompressionLevel.Fastest);
                entry.LastWriteTime = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using Stream stream = entry.Open();
                stream.Write(bytes);
            }
        }
        return output.ToArray();
    }

    private static byte[] ZipTestPdf(string label) =>
        Encoding.UTF8.GetBytes($"%PDF-1.4\n{label}\n%%EOF");

    private static string ZipTestHash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static byte[] PatchZipEncryptionFlags(byte[] source)
    {
        byte[] bytes = source.ToArray();
        for (int offset = 0; offset <= bytes.Length - 30; offset++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4)) != 0x04034b50)
                continue;
            ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset + 6, 2));
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset + 6, 2), (ushort)(flags | 1));
        }
        foreach (int offset in ZipCentralDirectoryOffsets(bytes))
        {
            ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset + 8, 2));
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset + 8, 2), (ushort)(flags | 1));
        }
        return bytes;
    }

    private static byte[] PatchZipUncompressedSizes(byte[] source, IReadOnlyList<long> sizes)
    {
        byte[] bytes = source.ToArray();
        int[] entries = ZipCentralDirectoryOffsets(bytes).ToArray();
        Equal(sizes.Count, entries.Length);
        for (int index = 0; index < entries.Length; index++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(entries[index] + 24, 4), checked((uint)sizes[index]));
        return bytes;
    }

    private static IEnumerable<int> ZipCentralDirectoryOffsets(byte[] bytes)
    {
        for (int offset = 0; offset <= bytes.Length - 46;)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4)) != 0x02014b50)
            {
                offset++;
                continue;
            }
            yield return offset;
            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset + 28, 2));
            int extraLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset + 30, 2));
            int commentLength = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset + 32, 2));
            offset += 46 + nameLength + extraLength + commentLength;
        }
    }

    private sealed record ZipTestFixture(string FileName, byte[] Bytes);
    private sealed record ZipTestRequest(HttpMethod Method, long Id);
}

using System.Security.Cryptography;
using System.Text;
using MoodleCourseDownloader.Core;

internal static partial class Program
{
    private static BatchDownloadPreviewItem DeepSampleFile() => new(1, "Fixture", "Week 1", "Handouts", "Resources", "资料 A.pdf",
        new(new(CourseMaterialCategory.Others, CourseMaterialReviewReason.InsufficientEvidence), CourseMaterialEvidence.None))
    {
        CourseId = 101, ActivityId = 11, ActivityRevision = 1, SelectionKey = "101:11"
    };

    private static Task DeepCandidates()
    {
        var library = CourseLibrarySnapshot.Empty;
        var file = DeepSampleFile();
        var conflict = file with { Assessment = new(new(CourseMaterialCategory.Others, CourseMaterialReviewReason.ConflictingEvidence), CourseMaterialEvidence.FileName) };
        var clear = file with { Assessment = new(new(CourseMaterialCategory.Others), CourseMaterialEvidence.ActivityTitle) };
        var member = file with { ZipMember = new("Fixture.zip", "Part A/资料 A.pdf", "资料 A.pdf", 8, new string('A', 64)) };
        var folderItem = file with { FolderMember = new(new("https://example.invalid/member"), file.FileName, ["Part A"]) };
        Equal(true, DeepOrganizeSources.IsAutomatic(file, library));
        Equal(true, DeepOrganizeSources.IsAutomatic(conflict, library));
        Equal(true, DeepOrganizeSources.IsAutomatic(folderItem, library));
        Equal(true, DeepOrganizeSources.IsAutomatic(member, library));
        Equal(false, DeepOrganizeSources.IsAutomatic(clear, library));
        Equal(false, DeepOrganizeSources.IsAutomatic(file with { PendingMetadata = true }, library));
        Equal(false, DeepOrganizeSources.IsAutomatic(file with { ZipState = CourseZipState.Unavailable }, library));
        Equal(false, DeepOrganizeSources.IsAutomatic(file, library with { Overrides = new Dictionary<string, string> { [file.SelectionKey] = "Others" } }));
        var stamp = DeepOrganizeSources.Capture(member, member.ZipMember!.Version, null, default);
        Equal("Part A/资料 A.pdf", stamp.ZipMemberPath);
        Equal(false, DeepOrganizeSources.Matches(stamp, member with { ActivityRevision = 2 }, member.ZipMember.Version));
        Equal(false, DeepOrganizeSources.Matches(stamp, member with { CourseId = 102 }, member.ZipMember.Version));
        Equal(false, DeepOrganizeSources.Matches(stamp, member with { ZipMember = member.ZipMember with { Sha256 = new string('B', 64) } }, member.ZipMember.Version));
        return Task.CompletedTask;
    }

    private static async Task DeepAttachments()
    {
        using var temp = new DeepTestDirectory();
        var file = DeepSampleFile();
        var course = CourseBatchDownload.ForReview(new MoodleClient(), []);
        byte[] bytes = "%PDF-1.7\nFixture"u8.ToArray();
        string original = Path.Combine(temp.Path, file.FileName);
        string jobDir = Path.Combine(temp.Path, "job");
        File.WriteAllBytes(original, bytes);
        var current = new MoodleFileVersion("\"good\"", ContentLength: bytes.Length, ActivityRevision: 1);
        var records = new[] { new CourseLibraryFileRecord(file.SelectionKey, temp.Path, original, current, Convert.ToHexString(SHA256.HashData(bytes))) };
        var library = CourseLibrarySnapshot.Empty with { Files = records };
        Equal(null, (await DeepOrganizeSources.CopyVerifiedAsync(file, CourseLibrarySnapshot.Empty, current, course, jobDir, "item-a", 100)).RelativePath);
        Equal(null, (await DeepOrganizeSources.CopyVerifiedAsync(file, library, current with { StrongETag = "\"changed\"" }, course, jobDir, "item-a", 100)).RelativePath);
        Equal(null, (await DeepOrganizeSources.CopyVerifiedAsync(file, library, current, course, jobDir, "item-a", 1)).RelativePath);
        var received = await DeepOrganizeSources.CopyVerifiedAsync(file, library, current, course, jobDir, "item-a", 100);
        Equal("attachments/item-a.pdf", received.RelativePath);
        Equal(true, File.ReadAllBytes(Path.Combine(jobDir, received.RelativePath!)).SequenceEqual(bytes));
        Equal(true, await DeepOrganizeSources.VerifyAttachmentSourceAsync(file, received.Stamp!, course));
        File.WriteAllBytes(original, "%PDF-1.7\nChanged"u8.ToArray());
        Equal(false, await DeepOrganizeSources.VerifyAttachmentSourceAsync(file, received.Stamp!, course));
        Equal(null, (await DeepOrganizeSources.CopyVerifiedAsync(file, library, current, course, jobDir, "item-b", 100)).RelativePath);
    }

    private static Task DeepReadingGuide()
    {
        using var temp = new DeepTestDirectory();
        var registry = new DeepOrganizeRegistry(temp.Path);
        var seed = DeepTestManifest();
        var manifest = seed with { ReviewMode = "content", Items = [seed.Items[0] with
            { FileName = "sample.docx", Attachment = "attachments/item-a.docx" }] };
        var job = DeepTestJob(new(Guid.NewGuid(), Guid.NewGuid(), false), manifest);
        var dir = registry.JobDirectory(manifest.TaskId);
        Directory.CreateDirectory(Path.Combine(dir, "attachments"));
        string file = Path.Combine(dir, manifest.Items[0].Attachment!);
        using (var zip = System.IO.Compression.ZipFile.Open(file, System.IO.Compression.ZipArchiveMode.Create))
        using (var doc = new StreamWriter(zip.CreateEntry("word/document.xml").Open()))
            doc.Write("""<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p/><w:p><w:r><w:t>Read </w:t></w:r><w:r><w:t>this</w:t></w:r></w:p><w:p><w:r><w:t>Second paragraph</w:t></w:r></w:p></w:body></w:document>""");
        byte[] bytes = File.ReadAllBytes(file);
        job.Sources["item-a"] = job.Sources["item-a"] with { Attachment = new(null,
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), bytes.Length) };
        Equal(DeepOrganizeCreateStatus.Created, registry.TryCreateStaged(job));
        string guide = Path.Combine(dir, "reading-guide.json");
        Equal(true, File.ReadAllText(guide).Contains("Read this", StringComparison.Ordinal));
        File.WriteAllText(guide, "{}");
        string Audit(string text) => DeepOrganizeReading.Audit(job with { Result = new(1, manifest.TaskId, 1,
            [new("item-a", "recommend", "lesson", text, "Lecture")]) }, dir).EvidenceChecks!["item-a"];
        Equal("matched", Audit("Paragraph 1: 'Read this'. Paragraph 2: “Second paragraph”"));
        Equal("mismatch", Audit("Paragraph 1: 'Read this'. 'Missing'"));
        Equal("mismatch", Audit("Paragraph 2: 'Read this'"));
        Equal("unverified", Audit("Paragraph 1: 'Read this'. More unparsed words"));
        Equal("unverified", Audit("Unknown citation"));
        File.WriteAllText(file, "changed");
        Equal("unverified", Audit("Paragraph 1: 'Read this'"));
        var en = DeepOrganizePrompt.Render(manifest, dir, UiStrings.English);
        Equal(true, en.Contains("reading-guide.json") && en.Contains("Never backfill") && !en.Contains("Optionally report"));
        Equal(false, DeepOrganizePrompt.Render(seed, dir, UiStrings.English).Contains("reading-guide.json"));
        return Task.CompletedTask;
    }

    private static Task DeepPromptLanguage()
    {
        var manifest = DeepTestManifest();
        string directory = @"C:\fixture\job";
        var zh = DeepOrganizePrompt.Render(manifest, directory, UiStrings.Chinese);
        var en = DeepOrganizePrompt.Render(manifest, directory, UiStrings.English);
        Equal(true, zh.Contains("证据", StringComparison.Ordinal) && en.Contains("evidence", StringComparison.Ordinal));
        foreach (string fragment in new[] { "task.json", "status.json", "result.json", directory, "资料 A.pdf", "Lecture", manifest.TaskId.ToString("D"), "item-a" })
            Equal(true, zh.Contains(fragment, StringComparison.Ordinal) && en.Contains(fragment, StringComparison.Ordinal));
        return Task.CompletedTask;
    }
}

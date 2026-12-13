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

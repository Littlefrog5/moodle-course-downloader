using MoodleCourseDownloader.Core;

internal static partial class Program
{
    private static IEnumerable<(string Name, Func<Task> Test)> PreviewApplicationCases =>
    [
        ("desktop Office preview checks real OPC packages, remains opt-in and keeps the 32 MiB cap", DesktopOfficePreviews),
        ("desktop Office preview rejects invalid, spoofed and macro-enabled packages", RejectInvalidOfficePreviews),
        ("preview application defaults and stored choices are independent of filter preferences", PreviewApplicationPreferences)
    ];

    private static Task<MoodleCourseFileResult> OfficeResponse(string name, byte[] bytes,
        bool allowOffice = true, long? length = null) => Client((_, request, _) =>
    {
        if (request.RequestUri!.AbsolutePath.StartsWith("/mod/"))
            return Task.FromResult(FileRedirect($"/pluginfile.php/301/mod_resource/content/1/{name}"));
        var response = FilePayload(bytes);
        if (length is not null) response.Content.Headers.ContentLength = length;
        return Task.FromResult(response);
    }).PreviewCourseFileAsync(211, [Cookie], allowOffice: allowOffice);

    private static async Task DesktopOfficePreviews()
    {
        foreach (string extension in new[] { ".pptx", ".docx", ".xlsx" })
        {
            byte[] bytes = OfficePreviewFixture.Build(extension);
            string name = "course" + extension;
            var actual = await OfficeResponse(name, bytes);
            Equal(ProbeStatus.Success, actual.Status);
            Equal(extension, actual.PreviewExtension);
            Expect(actual.PreviewBytes!.SequenceEqual(bytes), "The validated package bytes must remain intact.");
            Expect((await OfficeResponse(name, bytes, allowOffice: false)).PreviewBytes is null, "Legacy preview remains Office-free.");
        }
        var oversized = await OfficeResponse("sample.pptx", OfficePreviewFixture.Build(".pptx"), length: 32 * 1024 * 1024 + 1);
        Expect(oversized.PreviewTooLarge && oversized.PreviewBytes is null, "Office preview must keep the original limit.");
    }

    private static async Task RejectInvalidOfficePreviews()
    {
        foreach (var (name, bytes) in new (string, byte[])[]
        {
            ("renamed.xlsx", OfficePreviewFixture.Build(".docx")),
            ("notreally.pptx", OfficePreviewFixture.Build(".pptx", document: "<div/>")),
            ("corrupt.pptx", OfficePreviewFixture.Build(".pptx", document: "<broken")),
            ("zip.pptx", BuildZipFixture(("fake.txt", "not an Office document"u8.ToArray()))),
            ("corrupt.docx", "PK\u0003\u0004truncated archive"u8.ToArray()),
            ("macro.pptx", OfficePreviewFixture.Build(".pptx", "application/vnd.ms-powerpoint.presentation.macroEnabled.main+xml")),
            ("macro.xlsx", OfficePreviewFixture.Build(".xlsx", extraPart: "xl/vbaProject.bin")),
            ("unsafe.docm", OfficePreviewFixture.Build(".docx")),
            ("external.docx", OfficePreviewFixture.Build(".docx", external: true))
        })
        {
            var rejected = await OfficeResponse(name, bytes);
            Expect(rejected.PreviewExtension is null && rejected.PreviewBytes is null, $"Unexpected preview: {name}");
        }
    }

    private static Task PreviewApplicationPreferences()
    {
        using var output = new BatchTestFolder();
        string path = Path.Combine(output.Path, "preferences.json");
        var store = new CoursePreferencesStore(path);
        File.WriteAllText(path, """{"Mode":2,"Semester":"2026/09","CheckLikelyExistingFiles":true}""");
        var old = store.Load();
        Equal(CoursePreviewMode.BuiltIn, old.GetPreviewApplication(CoursePreviewKind.Pdf).Mode);
        Equal(CoursePreviewMode.BuiltIn, old.GetPreviewApplication(CoursePreviewKind.Image).Mode);
        Equal(CoursePreviewMode.SystemDefault, old.GetPreviewApplication(CoursePreviewKind.PowerPoint).Mode);
        const string application = @"C:\Program Files\Fixtures\Viewer.exe";
        store.Save(old with { PreviewApplications = new()
        {
            [CoursePreviewKind.Pdf] = new(CoursePreviewMode.SystemDefault),
            [CoursePreviewKind.Word] = new(CoursePreviewMode.Custom, application),
            [CoursePreviewKind.Excel] = new(CoursePreviewMode.BuiltIn)
        } });
        var reopened = new CoursePreferencesStore(path).Load();
        Equal("2026/09", reopened.Semester);
        Expect(reopened.CheckLikelyExistingFiles, "The idle-check preference must be preserved.");
        Equal(CoursePreviewMode.SystemDefault, reopened.GetPreviewApplication(CoursePreviewKind.Pdf).Mode);
        Equal(new CoursePreviewApplication(CoursePreviewMode.Custom, application), reopened.GetPreviewApplication(CoursePreviewKind.Word));
        Equal(CoursePreviewMode.SystemDefault, reopened.GetPreviewApplication(CoursePreviewKind.Excel).Mode);
        Expect(CoursePreviewApplication.IsExecutablePath(application), "A qualified Windows executable can be selected.");
        foreach (string invalid in new[] { "viewer.exe", @"\\host\share\viewer.exe", @"\\?\C:\viewer.exe", @"C:\viewer.exe:other.exe", @"C:\viewer.cmd", "\"C:\\viewer.exe\" arg.exe", @"C:viewer.exe" })
            Expect(!CoursePreviewApplication.IsExecutablePath(invalid), "Must not accept an ambiguous or nonlocal command path.");
        return Task.CompletedTask;
    }
}
